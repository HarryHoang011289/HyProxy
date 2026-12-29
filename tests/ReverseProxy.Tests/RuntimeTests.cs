using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;
using ReverseProxy.Traffic;
using Yarp.ReverseProxy.Forwarder;

namespace ReverseProxy.Tests;

public sealed class RuntimeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Host = "intranet.example.com";

    [Theory]
    [InlineData("GET", false, true)]
    [InlineData("GET", true, false)]
    [InlineData("HEAD", false, true)]
    [InlineData("POST", false, false)]
    [InlineData("POST", true, false)]
    [InlineData("DELETE", false, false)]
    public void Only_safe_requests_can_be_retried_after_an_uncertain_outcome(string method, bool hasBody, bool canRepeat)
    {
        var uncertain = new Error(ForwarderError.Request, new HttpRequestException(HttpRequestError.ResponseEnded));
        var refused = new Error(ForwarderError.Request, new HttpRequestException(HttpRequestError.ConnectionError));
        Assert.Equal(canRepeat, ServerRetry.IsSafeToRepeat(uncertain, method, hasBody));
        Assert.True(ServerRetry.IsSafeToRepeat(refused, method, hasBody));
        Assert.False(ServerRetry.IsSafeToRepeat(null, method, hasBody));
        Assert.False(ServerRetry.IsSafeToRepeat(new Error(ForwarderError.ResponseBodyCanceled, refused.Exception), method, hasBody));
    }

    private sealed record Error(ForwarderError ErrorCode, Exception Exception) : IForwarderErrorFeature
    {
        ForwarderError IForwarderErrorFeature.Error => ErrorCode;
    }

    [Fact]
    public async Task Request_limits_are_per_client_and_site_and_reset_at_the_next_minute()
    {
        var clock = new ManualTime("2026-03-01T10:25:15Z");
        await using var backend = await TestBackend.StartAsync();
        var site = TestProxy.Site("intranet", backend.Address) with { RequestsPerMinute = 1 };
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(site,
            TestProxy.Site("shop", backend.Address) with { RequestsPerMinute = 1 }) with { AllowedClients = ["127.0.0.0/8"] }, clock);
        using var visitor = proxy.Client();
        using var other = proxy.Client("127.0.0.2");

        await visitor.GetStringAsync(proxy.Url(Host), Token);
        using var limited = await visitor.GetAsync(proxy.Url(Host, "/elsewhere"), Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(45), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(TrafficResult.Blocked, (await proxy.LoggedAsync(record => record.Status == 429)).Result);
        await other.GetStringAsync(proxy.Url(Host), Token);
        await visitor.GetStringAsync(proxy.Url("shop.example.com"), Token);
        clock.Now = clock.Now.AddSeconds(45);
        await visitor.GetStringAsync(proxy.Url(Host), Token);
        proxy.Change(config => config with { Sites = [site with { RequestsPerMinute = 0 }] });
        await visitor.GetStringAsync(proxy.Url(Host), Token);
        Assert.Equal(5, backend.Requests.Count);
    }

    [Fact]
    public async Task Headers_and_log_preferences_stay_on_one_snapshot_while_a_request_is_running()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await TestBackend.StartAsync(handler: async context =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(context.RequestAborted);
            context.Response.Headers["X-Response"] = "from backend";
            await context.Response.WriteAsync("done");
        });
        SiteConfig Site(string value) => TestProxy.Site("intranet", backend.Address) with
        {
            RequestHeaders = new Dictionary<string, string> { ["X-Request"] = value },
            ResponseHeaders = new Dictionary<string, string> { ["X-Response"] = value },
        };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(Site("first")));
        using var visitor = proxy.Client();
        visitor.DefaultRequestHeaders.Add("X-Request", "from visitor");
        var pending = visitor.GetAsync(proxy.Url(Host, "/one?private=hidden"), Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            proxy.Change(config => config with { Sites = [Site("next")], Log = new LogSettings { QueryStrings = true } });
        }
        finally
        {
            finish.TrySetResult();
        }

        using var first = await pending;
        using var second = await visitor.GetAsync(proxy.Url(Host, "/two?public=value"), Token);
        Assert.Equal("first", Assert.Single(first.Headers.GetValues("X-Response")));
        Assert.Equal("next", Assert.Single(second.Headers.GetValues("X-Response")));
        Assert.Equal(["first", "next"], backend.Requests.Select(request => request.Headers["X-Request"]));
        Assert.Equal("/one", (await proxy.LoggedAsync(record => record.Path.StartsWith("/one"))).Path);
        Assert.Equal("/two", (await proxy.LoggedAsync(record => record.Path.StartsWith("/two"))).Path);
        await proxy.StopAsync();
        var csv = string.Join("\n", Directory.GetFiles(proxy.Server.Paths.TrafficLogs, "traffic-*.csv").Select(File.ReadAllText));
        Assert.Contains(",/one,200,", csv);
        Assert.Contains(",/two?public,200,", csv);
    }

    [Fact]
    public async Task Disabled_destinations_do_not_appear_in_preview_or_receive_traffic()
    {
        await using var backend = await TestBackend.StartAsync();
        var site = TestProxy.Site("intranet", backend.Address) with
        {
            Servers = [new() { Address = backend.Address, Enabled = false }],
        };
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(site));
        using var client = proxy.Client();
        var url = new Uri(proxy.Url(Host));
        var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, url);
        Assert.False(preview.Allowed);
        Assert.Contains("switched off", preview.Message);
        using var response = await client.GetAsync(url, Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task Canceled_startup_and_repeated_cleanup_do_not_leave_a_log_writer_running()
    {
        using var folder = new TestFolder();
        await using var server = new ProxyServer(folder.Paths, new EventBuffer(TimeProvider.System),
            NullLoggerFactory.Instance, TimeProvider.System, StoreLocation.CurrentUser);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.StartAsync(new CancellationToken(canceled: true)));
        await server.StopAsync(Token);
        await server.DisposeAsync();
        server.TrafficLog.Add(new TrafficRecord { Time = DateTimeOffset.UtcNow, Client = "127.0.0.1", Result = TrafficResult.Refused });
        Assert.Equal(1, server.TrafficLog.Discarded);
        Assert.Null(server.Http.Open);
        Assert.Null(server.AdminPage.Open);
    }
}
