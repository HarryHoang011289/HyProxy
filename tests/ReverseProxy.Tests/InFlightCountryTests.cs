using System.Net;
using Microsoft.AspNetCore.Http;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public sealed class InFlightCountryTests
{
    [Theory]
    [InlineData(TrafficDenial.GlobalCountry)]
    [InlineData(TrafficDenial.SiteCountry)]
    public async Task Country_changes_protect_new_requests_without_interrupting_a_forward_in_progress(TrafficDenial scope)
    {
        const string host = "intranet.example.com";
        const string marker = "X-Policy-Snapshot";
        const string body = "private backend response";
        var token = TestContext.Current.CancellationToken;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await TestBackend.StartAsync(handler: async context =>
        {
            if (context.Request.Path == "/held")
            {
                arrived.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            }
            await context.Response.WriteAsync(body, context.RequestAborted);
        });
        var site = TestProxy.Site("intranet", backend.Address) with
        {
            TrustedCountryGroups = ["Oceania"],
            ResponseHeaders = new Dictionary<string, string> { [marker] = "original" },
        };
        var config = TestProxy.LoopbackConfig(site) with
        {
            CountryGroups = [new() { Name = "Oceania", Countries = ["AU", "NZ"] }],
            TrustedCountryGroups = ["Oceania"],
        };
        await using var proxy = await TestProxy.StartAsync(config);
        var store = proxy.Server.Store;
        var original = store.Current.Version;
        using var visitor = proxy.Client();

        // Loopback is on the IP list but has no country, so either enabled check must deny it.
        async Task ExpectBlockedAsync(HttpClient client, string path)
        {
            var url = new Uri(proxy.Url(host, path));
            var preview = store.Current.Active.PreviewAccess(IPAddress.Loopback, url);
            Assert.False(preview.Allowed);
            using var denied = await client.GetAsync(url, token);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.False(denied.Headers.Contains(marker));
            Assert.DoesNotContain(body, await denied.Content.ReadAsStringAsync(token));
            var record = await proxy.LoggedAsync(item => item.Path == path);
            Assert.Equal(TrafficResult.Blocked, record.Result);
            Assert.Equal(scope, record.DenialReason);
            Assert.Equal(preview.Message, record.Detail);
            Assert.Equal(scope == TrafficDenial.SiteCountry ? site.Name : "", record.Site);
            Assert.Empty(record.Server);
            Assert.Equal("/held", Assert.Single(backend.Requests).Target);
        }

        var pending = visitor.GetAsync(proxy.Url(host, "/held"), token);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            var restricted = site with
            {
                RequireTrustedCountry = scope == TrafficDenial.SiteCountry,
                ResponseHeaders = new Dictionary<string, string> { [marker] = "restricted" },
            };
            proxy.Change(current => current with
            {
                RequireTrustedCountry = scope == TrafficDenial.GlobalCountry,
                Sites = [restricted],
            });
            using var concurrent = proxy.Client();
            await ExpectBlockedAsync(concurrent, "/during");
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, proxy.Server.Monitor.InProgress);
        }
        finally
        {
            release.TrySetResult();
        }

        // Response transforms run after publication and must still use the original request's snapshot.
        using var completed = await pending;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(body, await completed.Content.ReadAsStringAsync(token));
        Assert.Equal("original", Assert.Single(completed.Headers.GetValues(marker)));
        var held = await proxy.LoggedAsync(item => item.Path == "/held");
        Assert.Equal(TrafficResult.Forwarded, held.Result);
        Assert.Null(held.DenialReason);
        await ExpectBlockedAsync(visitor, "/after");

        var restored = store.Restore(Assert.Single(store.History()).Id, store.Current.Version);
        Assert.False(restored.Outdated);
        Assert.Empty(restored.Problems);
        Assert.Equal(original, store.Current.Version);
        Assert.Equal(body, await visitor.GetStringAsync(proxy.Url(host, "/restored"), token));
        Assert.Equal(TrafficResult.Forwarded, (await proxy.LoggedAsync(item => item.Path == "/restored")).Result);
        Assert.Equal(["/held", "/restored"], backend.Requests.Select(request => request.Target));
        Assert.Equal(0, proxy.Server.Monitor.InProgress);
    }
}
