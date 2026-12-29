using System.Net;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class RoutingTests
{
    private static SiteConfig Site(string name, string host, string path, TestBackend backend) =>
        TestProxy.Site(name, backend.Address) with { Hosts = [host], Path = path };

    [Fact]
    public async Task The_best_host_name_wins_then_the_longest_path()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(
            Site("any", "*", "/", backend),
            Site("any-api", "*", "/api", backend),
            Site("wildcard", "*.example.com", "/", backend),
            Site("deep-wildcard", "*.dev.example.com", "/", backend),
            Site("exact", "app.example.com", "/", backend),
            Site("exact-shop", "app.example.com", "/shop", backend),
            Site("only-path", "path.example.com", "/only", backend)));
        using var client = proxy.Client();

        (string Host, string Path, string Site)[] cases =
        [
            ("app.example.com", "/", "exact"),
            ("APP.Example.Com", "/x", "exact"),
            ("app.example.com", "/shop", "exact-shop"),
            ("app.example.com", "/SHOP/cart", "exact-shop"),
            ("app.example.com", "/shopping", "exact"),
            ("app.example.com", "/api", "exact"),
            ("other.example.com", "/api", "wildcard"),
            ("a.b.example.com", "/", "wildcard"),
            ("x.dev.example.com", "/", "deep-wildcard"),
            ("example.com", "/", "any"),
            ("example.com", "/api/v1", "any-api"),
            ("127.0.0.1", "/", "any"),
            ("path.example.com", "/only/this", "only-path"),
            ("path.example.com", "/something/else", "wildcard"),
        ];
        foreach (var (host, path, site) in cases)
        {
            var id = Guid.NewGuid().ToString("N");
            using var response = await client.GetAsync(proxy.Url(host, path + "?" + id), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var record = await proxy.LoggedAsync(record => record.Host.StartsWith(host, StringComparison.OrdinalIgnoreCase) && record.Path == path);
            Assert.Equal((host, path, site), (host, path, record.Site));

            var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, new Uri(proxy.Url(host, path)));
            Assert.True(preview.Allowed);
            Assert.Contains($"site \"{site}\"", preview.Message);
        }
    }

    [Fact]
    public async Task International_names_select_the_same_site_and_rules_in_preview_and_live_traffic()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.Config(Site("office", "büro.test", "/", backend),
            Site("teams", "*.büro.test", "/", backend), Site("fallback", "*", "/", backend));
        await using var proxy = await TestProxy.StartAsync(config with
        {
            Rules = [new RuleConfig { Name = "Private", Sites = ["office", "teams"], Paths = ["/private"] }],
        });
        using var client = proxy.Client();
        foreach (var (host, expected) in new[] { ("büro.test", "office"), ("xn--bro-hoa.test", "office"),
                     ("a.büro.test", "teams"), ("a.xn--bro-hoa.test", "teams") })
        {
            foreach (var path in new[] { "/public", "/private" })
            {
                var url = new Uri(proxy.Url(host, path));
                var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, url);
                Assert.Equal(path == "/public", preview.Allowed);
                Assert.Contains(preview.Allowed ? expected : "Private", preview.Message);
                using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
                Assert.Equal(preview.Allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
            }
        }

        Assert.Equal(4, backend.Requests.Count);
    }

    [Fact]
    public async Task An_unknown_name_gets_an_explanation_and_is_logged()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        using var client = proxy.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, proxy.Url("other.example.com", "/<script>"));
        request.Headers.Add("Accept", "text/html");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("No site is set up for other.example.com", page);
        Assert.DoesNotContain("<script>", page);
        Assert.Equal("noSite", ResultOf(await proxy.LoggedAsync(record => record.Host.StartsWith("other"))));
        Assert.Empty(backend.Requests);
    }

    [Theory]
    [InlineData(false, "/app/x?y=1", "/app/x?y=1")]
    [InlineData(true, "/app/x?y=1", "/x?y=1")]
    [InlineData(true, "/app", "/")]
    [InlineData(true, "/app?y=1", "/?y=1")]
    [InlineData(true, "/App/x%2Fz", "/x%2Fz")]
    [InlineData(true, "/%61pp/x", "/x")]
    public async Task The_site_path_can_be_removed(bool strip, string sent, string received)
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Path = "/app", StripPath = strip }));
        Assert.StartsWith("HTTP/1.1 200", await RawHttp.SendAsync(proxy.HttpPort, $"GET {sent} HTTP/1.1\r\nHost: intranet.example.com\r\nConnection: close\r\n\r\n"));
        Assert.Equal(received, backend.Requests.Single().Target);
    }

    [Theory]
    [InlineData("/app/..%2Fsecret")]
    [InlineData("/app/..%5Csecret")]
    [InlineData("/app/%2e%2e/secret")]
    [InlineData("/app/../secret")]
    [InlineData("/app/x/..%2F..%2Fsecret")]
    public async Task A_site_for_one_folder_does_not_open_the_rest_of_the_server(string path)
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Path = "/app" }));
        Assert.StartsWith("HTTP/1.1 404", await RawHttp.SendAsync(proxy.HttpPort, $"GET {path} HTTP/1.1\r\nHost: intranet.example.com\r\nConnection: close\r\n\r\n"));
        var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, new Uri(proxy.Url("intranet.example.com", path)));
        Assert.False(preview.Allowed);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task A_server_address_can_have_a_folder()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address + "/base")));
        using var client = proxy.Client();
        await client.GetStringAsync(proxy.Url("intranet.example.com", "/x?y=1"), TestContext.Current.CancellationToken);
        Assert.Equal("/base/x?y=1", backend.Requests.Single().Target);
    }

    [Fact]
    public async Task Changed_sites_work_at_once()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var client = proxy.Client();
        var url = proxy.Url("intranet.example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode);

        proxy.Change(config => config with { Sites = [TestProxy.Site("intranet", one.Address)] });
        Assert.Equal("one", await client.GetStringAsync(url, TestContext.Current.CancellationToken));

        proxy.Change(config => config with { Sites = [TestProxy.Site("intranet", two.Address)] });
        Assert.Equal("two", await client.GetStringAsync(url, TestContext.Current.CancellationToken));

        proxy.Change(config => config with { Sites = [] });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData("GET http://intranet.example.com/x HTTP/1.1\r\nHost: intranet.example.com", 200)]
    [InlineData("GET http://other.example.org/x HTTP/1.1\r\nHost: other.example.org", 404)]
    [InlineData("GET http://other.example.org/x HTTP/1.1\r\nHost: intranet.example.com", 400)]
    [InlineData("CONNECT other.example.org:443 HTTP/1.1\r\nHost: other.example.org:443", 404)]
    [InlineData("GET /x HTTP/1.1\r\nHost: intranet.example.com\r\nHost: other.example.org", 400)]
    [InlineData("GET /x HTTP/1.1", 400)]
    public async Task It_can_not_be_used_to_reach_other_addresses(string request, int status)
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        Assert.StartsWith($"HTTP/1.1 {status} ", await RawHttp.SendAsync(proxy.HttpPort, request + "\r\nConnection: close\r\n\r\n"));
        Assert.Equal(status == 200 ? 1 : 0, backend.Requests.Count);
    }

    private static string ResultOf(Traffic.TrafficRecord record) => char.ToLowerInvariant(record.Result.ToString()[0]) + record.Result.ToString()[1..];
}
