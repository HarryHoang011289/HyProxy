using System.Net;
using ReverseProxy.Config;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public class AccessTests
{
    private const string Host = "intranet.example.com";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Addresses_outside_the_list_are_cut_off_without_an_answer()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        var request = $"GET / HTTP/1.1\r\nHost: {Host}\r\nX-Forwarded-For: 127.0.0.1\r\nConnection: close\r\n\r\n";
        Assert.Equal("", await RawHttp.SendAsync(proxy.HttpPort, request, from: "127.0.0.9"));
        Assert.Equal("", await RawHttp.SendAsync(proxy.HttpsPort, request, from: "127.0.0.9"));
        Assert.StartsWith("HTTP/1.1 200", await RawHttp.SendAsync(proxy.HttpPort, request));

        var record = await proxy.LoggedAsync(record => record.Result == TrafficResult.Refused);
        Assert.Equal(("127.0.0.9", "http", 0), (record.Client, record.Scheme, record.Status));
        var refused = Assert.Single(proxy.Server.Refused.Latest(_ => false, 10));
        Assert.Equal(("127.0.0.9", 2), (refused.Address, refused.Attempts));
        Assert.Single(backend.Requests);
    }

    [Fact]
    public async Task Changes_to_the_list_work_at_once_even_for_open_connections()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        using var client = proxy.Client(from: "127.0.0.9");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(proxy.Url(Host), Token));

        proxy.Change(config => config with { AllowedClients = ["127.0.0.1", "127.0.0.8/30"] });
        Assert.Equal("backend", await client.GetStringAsync(proxy.Url(Host), Token));

        proxy.Change(config => config with { AllowedClients = ["127.0.0.1"] });
        using var response = await client.GetAsync(proxy.Url(Host), Token); // on the connection that is still open
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("127.0.0.9 is not allowed", await response.Content.ReadAsStringAsync(Token));
        Assert.True(response.Headers.ConnectionClose);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(proxy.Url(Host), Token));
        Assert.Single(backend.Requests);
    }

    [Theory]
    [InlineData("/admin", 403)]
    [InlineData("/Admin/users", 403)]
    [InlineData("/%61dmin", 403)]
    [InlineData("/x/..%2Fadmin", 403)]
    [InlineData("/x/..%5cadmin", 403)]
    [InlineData("/x/../admin", 403)]
    [InlineData("//admin", 403)]
    [InlineData("/admin;v=1/", 403)]
    [InlineData("/x/..;/admin", 403)]
    [InlineData("/administrator", 200)]
    [InlineData("/?/admin", 200)]
    public async Task Rules_block_paths_however_they_are_written(string path, int status)
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)) with
        {
            Rules = [new() { Name = "No admin", Paths = ["/admin"] }],
        });
        Assert.StartsWith($"HTTP/1.1 {status} ", await RawHttp.SendAsync(proxy.HttpPort, $"GET {path} HTTP/1.1\r\nHost: {Host}\r\nConnection: close\r\n\r\n"));
        var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, new Uri(proxy.Url(Host, path)));
        Assert.Equal(status == 200, preview.Allowed);
        Assert.Equal(status == 200 ? 1 : 0, backend.Requests.Count);
        if (status == 403)
        {
            var record = await proxy.LoggedAsync(_ => true);
            Assert.Equal((TrafficResult.Blocked, "No admin", "intranet"), (record.Result, record.Detail, record.Site));
        }
    }

    [Fact]
    public async Task Rules_can_look_at_the_client_and_the_site_and_work_at_once()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address), TestProxy.Site("shop", backend.Address)) with
        {
            AllowedClients = ["127.0.0.0/8"],
        });
        using var boss = proxy.Client(from: "127.0.0.2");
        using var guest = proxy.Client(from: "127.0.0.3");
        async Task<string> StatusesAsync()
        {
            var forBoss = await boss.GetAsync(proxy.Url(Host), Token);
            var forGuest = await guest.GetAsync(proxy.Url(Host), Token);
            var forGuestInShop = await guest.GetAsync(proxy.Url("shop.example.com"), Token);
            return $"{(int)forBoss.StatusCode} {(int)forGuest.StatusCode} {(int)forGuestInShop.StatusCode}";
        }

        Assert.Equal("200 200 200", await StatusesAsync());
        proxy.Change(config => config with
        {
            Rules =
            [
                new() { Name = "Boss may", Action = RuleAction.Allow, Clients = ["127.0.0.2"] },
                new() { Name = "Nobody else on the intranet", Sites = ["intranet"] },
            ],
        });
        Assert.Equal("200 403 200", await StatusesAsync());
        proxy.Change(config => config with { Rules = [config.Rules[1], config.Rules[0]] });
        Assert.Equal("403 403 200", await StatusesAsync());
        proxy.Change(config => config with { Rules = [config.Rules[0] with { Enabled = false }] });
        Assert.Equal("200 200 200", await StatusesAsync());
    }

    [Fact]
    public async Task Ipv6_clients_are_recognized()
    {
        Assert.SkipUnless(System.Net.Sockets.Socket.OSSupportsIPv6, "IPv6 is switched off on this computer.");
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)) with { AllowedClients = ["::1"] });
        using var ipv6 = proxy.Client(from: "::1");
        Assert.Equal("backend", await ipv6.GetStringAsync(proxy.Url(Host), Token));
        Assert.Equal("::1", (await proxy.LoggedAsync(_ => true)).Client);
        using var ipv4 = proxy.Client();
        await Assert.ThrowsAsync<HttpRequestException>(() => ipv4.GetAsync(proxy.Url(Host), Token));
    }
}
