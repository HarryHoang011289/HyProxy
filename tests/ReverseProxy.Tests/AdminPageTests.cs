using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class AdminPageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A browser on the server itself.</summary>
    private static HttpClient Browser(TestProxy proxy) =>
        new(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { BaseAddress = new Uri($"http://localhost:{proxy.AdminPort}") };

    private static async Task<HttpClient> SignInAsync(TestProxy proxy)
    {
        var browser = Browser(proxy);
        var answer = await PostAsync(browser, "/api/sign-in", new { password = TestProxy.Password });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string?)answer["key"]);
        return browser;
    }

    private static async Task<JsonNode> PostAsync(HttpClient browser, string path, object body)
    {
        using var response = await browser.PostAsJsonAsync(path, body, Token);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!;
    }

    private static async Task<JsonNode> GetAsync(HttpClient browser, string path) => JsonNode.Parse(await browser.GetStringAsync(path, Token))!;

    [Fact]
    public async Task Nothing_works_without_signing_in()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = Browser(proxy);
        Assert.True((bool)(await GetAsync(browser, "/api/hello"))["passwordSet"]!);
        (HttpMethod Method, string Path)[] calls =
        [
            (HttpMethod.Get, "/api/config/history"), (HttpMethod.Get, "/api/config/export"),
            (HttpMethod.Post, "/api/config/import"), (HttpMethod.Post, "/api/config/restore"),
            (HttpMethod.Get, "/api/live"), (HttpMethod.Get, "/api/events"), (HttpMethod.Get, "/api/config"), (HttpMethod.Put, "/api/config"),
            (HttpMethod.Get, "/api/certificates"), (HttpMethod.Post, "/api/password"), (HttpMethod.Post, "/api/test-server"),
            (HttpMethod.Post, "/api/test-access"), (HttpMethod.Post, "/api/sign-out"), (HttpMethod.Get, "/API/Live"), (HttpMethod.Get, "/api/unknown"),
        ];
        foreach (var (method, path) in calls)
        {
            using var response = await browser.SendAsync(new HttpRequestMessage(method, path), Token);
            Assert.Equal((path, HttpStatusCode.Unauthorized), (path, response.StatusCode));
        }

        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "0123");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/live", Token)).StatusCode);
    }

    [Fact]
    public async Task Signing_in_and_out()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using (var stranger = Browser(proxy))
        {
            using var response = await stranger.PostAsJsonAsync("/api/sign-in", new { password = "wrong" }, Token);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(proxy.HasEvent("wrong password"));
        }

        using var browser = await SignInAsync(proxy);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/live", Token)).StatusCode);
        await browser.PostAsync("/api/sign-out", null, Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/live", Token)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_signs_everybody_else_out()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        using var other = await SignInAsync(proxy);
        Assert.Equal("The current password is not right.", (string?)(await PostAsync(browser, "/api/password", new { current = "wrong", @new = "a much better password" }))["message"]);
        Assert.Equal("Use at least 12 characters.", (string?)(await PostAsync(browser, "/api/password", new { current = TestProxy.Password, @new = "short" }))["message"]);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/live", Token)).StatusCode);

        var key = (string?)(await PostAsync(browser, "/api/password", new { current = TestProxy.Password, @new = "a much better password" }))["key"];
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/live", Token)).StatusCode);
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/live", Token)).StatusCode);
    }

    [Fact]
    public async Task It_can_only_be_reached_from_the_server_itself()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config() with { AllowedClients = ["0.0.0.0/0"] });
        // Check the actual bindings. Firewalls and virtual adapters can silently drop a connect attempt.
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var admin = listeners.Where(endpoint => endpoint.Port == proxy.AdminPort).ToList();
        Assert.Contains(admin, endpoint => endpoint.Address.Equals(IPAddress.Loopback));
        Assert.All(admin, endpoint => Assert.True(IPAddress.IsLoopback(endpoint.Address), endpoint.ToString()));
        Assert.Contains(listeners, endpoint => endpoint.Port == proxy.HttpPort && !IPAddress.IsLoopback(endpoint.Address));

        // Nor through the proxy's own ports.
        using var browser = proxy.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"http://localhost:{proxy.HttpPort}/api/hello", Token)).StatusCode);
    }

    [Theory]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("[::1]", HttpStatusCode.OK)]
    [InlineData("evil.example.org", HttpStatusCode.MisdirectedRequest)] // a website that points its own name at 127.0.0.1
    [InlineData("localhost.evil.example.org", HttpStatusCode.MisdirectedRequest)]
    public async Task Other_websites_can_not_use_the_browser_to_get_in(string host, HttpStatusCode expected)
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = Browser(proxy);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/hello") { Headers = { Host = host } };
        using var response = await browser.SendAsync(request, Token);
        Assert.Equal(expected, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task The_page_itself_is_built_in_and_loads_nothing_from_elsewhere()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = Browser(proxy);
        using var response = await browser.GetAsync("/", Token);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        var html = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("https://", html);
        using var again = new HttpRequestMessage(HttpMethod.Get, "/") { Headers = { IfNoneMatch = { response.Headers.ETag! } } };
        Assert.Equal(HttpStatusCode.NotModified, (await browser.SendAsync(again, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/config.json", Token)).StatusCode);
    }

    [Fact]
    public async Task Export_import_and_restore_require_a_current_version()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        var before = await GetAsync(browser, "/api/config");
        var version = (string?)before["version"];
        var exported = await GetAsync(browser, "/api/config/export");
        Assert.True(JsonNode.DeepEquals(before["config"], exported));
        exported["log"]!["keepDays"] = 7;
        var body = new { json = exported.ToJsonString(), basedOn = version };
        var imported = await PostAsync(browser, "/api/config/import", body);
        Assert.Equal(7, proxy.Server.Store.Current.Config.Log.KeepDays);
        using var conflict = await browser.PostAsJsonAsync("/api/config/import", body, Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var history = await GetAsync(browser, "/api/config/history");
        var id = (string?)Assert.Single(history.AsArray())!["id"];
        using var stale = await browser.PostAsJsonAsync("/api/config/restore", new { id, basedOn = version }, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var restored = await PostAsync(browser, "/api/config/restore", new { id, basedOn = (string?)imported["version"] });
        Assert.True(JsonNode.DeepEquals(before, restored));
        var live = await GetAsync(browser, "/api/live");
        Assert.Equal("standalone", (string?)live["sync"]!["role"]);
        Assert.Equal(96, live["metrics"]!["day"]!["counts"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("sites")]
    [InlineData("Sites")]
    [InlineData("s\\u0069tes")]
    public async Task Repeated_properties_in_a_save_request_are_rejected_before_any_settings_change(string repeated)
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        var store = proxy.Server.Store;
        var before = store.Current;
        var json = $$"""{"config":{"sites":[],"{{repeated}}":[]},"basedOn":"{{before.Version}}"}""";
        using var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await browser.PutAsync("/api/config", body, Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Same(before, store.Current);
        Assert.Empty(store.History());
    }

    [Fact]
    public async Task Settings_can_be_changed_and_problems_name_their_field()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        var answer = await GetAsync(browser, "/api/config");
        var version = (string?)answer["version"];
        var config = answer["config"]!;
        config["sites"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "Intranet",
            ["hosts"] = new JsonArray("Intranet.example.com"),
            ["servers"] = new JsonArray(new JsonObject { ["address"] = $"127.0.0.1:{backend.Port}" }),
        });

        var saved = JsonNode.Parse(await (await browser.PutAsJsonAsync("/api/config", new { config, basedOn = version }, Token)).Content.ReadAsStringAsync(Token))!;
        Assert.Equal("intranet.example.com", (string?)saved["config"]!["sites"]![0]!["hosts"]![0]);
        Assert.Equal("roundRobin", (string?)saved["config"]!["sites"]![0]!["loadBalancing"]);
        using var visitor = proxy.Client();
        Assert.Equal("backend", await visitor.GetStringAsync(proxy.Url("intranet.example.com"), Token));

        using var outdated = await browser.PutAsJsonAsync("/api/config", new { config, basedOn = version }, Token);
        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);

        saved["config"]!["sites"]![0]!["hosts"]![0] = "http://x";
        using var wrong = await browser.PutAsJsonAsync("/api/config", new { config = saved["config"], basedOn = saved["version"] }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("sites[0].hosts[0]", (string?)JsonNode.Parse(await wrong.Content.ReadAsStringAsync(Token))!["problems"]![0]!["field"]);

        saved["config"]!["sites"]![0]!["surprise"] = 1;
        using var unknown = await browser.PutAsJsonAsync("/api/config", new { config = saved["config"], basedOn = saved["version"] }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task If_a_change_can_not_be_written_the_page_says_why_and_nothing_changes()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        var answer = await GetAsync(browser, "/api/config");
        answer["config"]!["allowedClients"]!.AsArray().Add("10.0.0.0/8");
        var change = new { config = answer["config"], basedOn = (string?)answer["version"] };

        // Folders in the place of the temporary files make writing impossible, much like a full disk.
        var obstacles = new[] { "config.json.new", "admin-password.json.new" }.Select(name => Directory.CreateDirectory(Path.Combine(proxy.Folder, name))).ToList();
        using (var refused = await browser.PutAsJsonAsync("/api/config", change, Token))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
            var message = (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync(Token))!["message"];
            Assert.StartsWith("The change could not be saved", message);
            Assert.Contains("config.json.new", message);
            Assert.DoesNotContain("10.0.0.0/8", proxy.Server.Store.Current.Config.AllowedClients);
        }

        var password = await PostAsync(browser, "/api/password", new { current = TestProxy.Password, @new = "a much better password" });
        Assert.StartsWith("The change could not be saved", (string?)password["message"]);
        using (var again = await SignInAsync(proxy))
        {
            Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/live", Token)).StatusCode);
        }

        obstacles.ForEach(folder => folder.Delete());
        using var saved = await browser.PutAsJsonAsync("/api/config", change, Token);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Contains("10.0.0.0/8", proxy.Server.Store.Current.Config.AllowedClients);
    }

    [Fact]
    public async Task The_live_view_shows_requests_servers_and_refused_addresses()
    {
        await using var backend = await TestBackend.StartAsync();
        var down = $"http://127.0.0.1:{TestPorts.Next()}";
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address, down)));
        using var visitor = proxy.Client();
        for (var i = 0; i < 3; i++)
        {
            await visitor.GetStringAsync(proxy.Url("intranet.example.com", "/page" + i), Token);
        }

        using var stranger = proxy.Client(from: "127.0.0.9");
        await Assert.ThrowsAsync<HttpRequestException>(() => stranger.GetAsync(proxy.Url("intranet.example.com"), Token));

        using var browser = await SignInAsync(proxy);
        await Eventually.TrueAsync(() => proxy.Server.Proxy.ServersOf("intranet")[down].State == "down" && proxy.Server.Proxy.ServersOf("intranet")[backend.Address].State == "up");
        var live = await GetAsync(browser, "/api/live");
        Assert.Equal(["/page0", "/page1", "/page2", ""], live["requests"]!.AsArray().Select(request => (string?)request!["path"]));
        Assert.Equal("forwarded", (string?)live["requests"]![0]!["result"]);
        Assert.Equal("127.0.0.9", (string?)live["refused"]![0]!["address"]);
        Assert.Equal(["up", "down"], live["sites"]![0]!["servers"]!.AsArray().Select(server => (string?)server!["state"]));
        Assert.Contains("1 of 2 servers is down", (string?)live["notices"]![0]!["text"]);
        Assert.Equal(proxy.HttpPort, (int)live["ports"]![0]!["open"]!);
        Assert.Equal(proxy.HttpPort, (int)live["ports"]![0]!["wanted"]!);
        Assert.Equal(3, live["history"]!.AsArray().Sum(slice => (int)slice!["ok"]!));
        Assert.Single((await GetAsync(browser, "/api/live?after=3"))["requests"]!.AsArray());
        Assert.Contains((await GetAsync(browser, "/api/events")).AsArray(), item => ((string?)item!["message"])!.Contains("is down"));
    }

    [Fact]
    public async Task Legacy_TLS_exceptions_are_visible_until_removed_and_cannot_disable_manual_validation()
    {
        await using var backend = await TestBackend.StartAsync();
        var site = TestProxy.Site("intranet", backend.Address) with { AcceptAnyCertificate = true, HealthCheck = new() { Enabled = false } };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(site));
        using var browser = await SignInAsync(proxy);
        async Task<bool> WarnedAsync() => (await GetAsync(browser, "/api/live"))["notices"]!.AsArray()
            .Any(notice => (string?)notice!["level"] == "warning" && ((string)notice["text"]!).Contains("intranet still has acceptAnyCertificate"));

        Assert.True(await WarnedAsync());
        var result = await PostAsync(browser, "/api/test-server", new { address = backend.Address, acceptAnyCertificate = true });
        Assert.False((bool)result["ok"]!);
        Assert.Contains("always verifies HTTPS certificates", (string?)result["message"]);
        Assert.Empty(backend.Probes);
        Assert.True(await WarnedAsync());
        proxy.Change(config => config with { Sites = [site with { AcceptAnyCertificate = false }] });
        Assert.False(await WarnedAsync());
    }

    [Fact]
    public async Task The_dashboard_never_retains_queries_across_log_setting_changes()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.LoopbackConfig(TestProxy.Site("intranet", backend.Address));
        await using var proxy = await TestProxy.StartAsync(config with { Log = new() { QueryStrings = true } });
        using var browser = await SignInAsync(proxy);
        using var visitor = proxy.Client();
        await visitor.GetStringAsync(proxy.Url("intranet.example.com", "/one?token=secret"), Token);
        await proxy.LoggedAsync(record => record.Id == 1);
        Assert.Equal("/one", (string?)(await GetAsync(browser, "/api/live"))["requests"]![0]!["path"]);
        proxy.Change(current => current with { Log = new() { Enabled = false, QueryStrings = true } });
        await visitor.GetStringAsync(proxy.Url("intranet.example.com", "/two?color=blue"), Token);
        await proxy.LoggedAsync(record => record.Id == 2);
        proxy.Change(current => current with { Log = new() { QueryStrings = false } });
        var live = await GetAsync(browser, "/api/live");
        Assert.Equal(["/one", "/two"], live["requests"]!.AsArray().Select(item => (string?)item!["path"]));
        Assert.DoesNotContain("secret", live.ToJsonString());
    }

    [Fact]
    public async Task Manual_checks_apply_probe_settings_and_validate_headers()
    {
        await using var backend = await TestBackend.StartAsync();
        backend.HealthStatus = 404;
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);
        var options = new
        {
            address = backend.Address, hosts = new[] { "*.example.test", "app.example.test" },
            sendOriginalHost = true, path = "/health?full=1", requireSuccess = true,
            requestHeaders = new Dictionary<string, string> { ["X-Region"] = "East" },
        };
        var strict = await PostAsync(browser, "/api/test-server", options);
        Assert.False((bool)strict["ok"]!);
        Assert.Contains("404", (string?)strict["message"]);
        var probe = Assert.Single(backend.Probes);
        Assert.Equal(("app.example.test", "/health?full=1", "East"), (probe.Host, probe.Target, probe.Headers["X-Region"]));
        var relaxed = await PostAsync(browser, "/api/test-server", options with { sendOriginalHost = false, requireSuccess = false });
        Assert.True((bool)relaxed["ok"]!);
        Assert.Equal($"127.0.0.1:{backend.Port}", backend.Probes.Last().Host);
        var rejected = await PostAsync(browser, "/api/test-server", options with { requestHeaders = new() { ["Cookie"] = "bad" } });
        Assert.False((bool)rejected["ok"]!);
        Assert.Equal(2, backend.Probes.Count);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task The_server_test_tells_what_is_wrong()
    {
        await using var good = await TestBackend.StartAsync();
        await using var failing = await TestBackend.StartAsync();
        failing.HealthStatus = 500;
        using var windows = new RawServer("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: NTLM\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        using var browser = await SignInAsync(proxy);

        async Task<(bool, string)> TestAsync(string address)
        {
            var answer = await PostAsync(browser, "/api/test-server", new { address, host = "intranet.example.com", path = "/health" });
            return ((bool)answer["ok"]!, (string)answer["message"]!);
        }

        Assert.StartsWith("It answered with status 200", (await TestAsync($"127.0.0.1:{good.Port}")).Item2);
        Assert.Equal(("intranet.example.com", "/health"), (good.Probes.Single().Host, good.Probes.Single().Target));
        Assert.False((await TestAsync(failing.Address)).Item1);
        Assert.Contains("Windows sign-in", (await TestAsync(windows.Address)).Item2);
        Assert.Equal((false, "Connection refused: nothing is listening on that port."), await TestAsync($"http://127.0.0.1:{TestPorts.Next()}"));
        Assert.Contains("own admin page", (await TestAsync($"http://localhost:{proxy.AdminPort}")).Item2);
        Assert.StartsWith("Enter the server's address", (await TestAsync("nonsense://")).Item2);
    }

    [Fact]
    public async Task The_access_test_agrees_with_what_really_happens()
    {
        await using var one = await TestBackend.StartAsync();
        await using var two = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(
            TestProxy.Site("intranet", one.Address, two.Address), TestProxy.Site("app", one.Address) with { Hosts = ["intranet.example.com"], Path = "/app" }) with
        {
            AllowedClients = ["127.0.0.1", "127.0.0.2"],
            Rules =
            [
                new() { Name = "Two may", Action = RuleAction.Allow, Clients = ["127.0.0.2"], Paths = ["/admin"] },
                new() { Name = "No admin", Paths = ["/admin", "*.bak"] },
                new() { Name = "Not on two", Servers = [two.Address], Paths = ["/half"] },
                new() { Name = "App closed", Sites = ["app"], Clients = ["127.0.0.1"] },
            ],
        });
        using var browser = await SignInAsync(proxy);
        foreach (var client in new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3" })
        {
            using var visitor = proxy.Client(from: client);
            foreach (var url in new[] { "intranet.example.com/", "intranet.example.com/admin/x", "intranet.example.com/a.bak", "intranet.example.com/half", "intranet.example.com/app/", "other.example.com/" })
            {
                var answer = await PostAsync(browser, "/api/test-access", new { client, url });
                bool allowed;
                try
                {
                    using var response = await visitor.GetAsync(proxy.Url(url.Split('/')[0], url[url.IndexOf('/')..]), Token);
                    allowed = response.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    allowed = false;
                }

                Assert.Equal((client, url, allowed), (client, url, (bool)answer["allowed"]!));
            }
        }

        var message = (string?)(await PostAsync(browser, "/api/test-access", new { client = "127.0.0.1", url = "http://intranet.example.com/half" }))["message"];
        Assert.Equal($"No rule blocks it, but only on {one.Address}. It goes to the site \"intranet\".", message);
        Assert.StartsWith("Enter the client", (string?)(await PostAsync(browser, "/api/test-access", new { client = "nonsense", url = "x" }))["message"]);
    }

    [Fact]
    public async Task Certificates_are_listed_with_what_they_are_used_for()
    {
        using var certificates = new TestCertificates();
        var host = TestCertificates.UniqueName();
        var used = certificates.Add([host], daysLeft: 10, daysAgo: 300);
        var unused = certificates.Add([TestCertificates.UniqueName()]);
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", "http://127.0.0.1:1") with { Hosts = [host] }));
        using var browser = await SignInAsync(proxy);
        var items = (await GetAsync(browser, "/api/certificates"))["items"]!.AsArray();
        var first = items.Single(item => (string?)item!["thumbprint"] == used.Thumbprint)!;
        Assert.Equal([host], first["usedFor"]!.AsArray().Select(name => (string?)name));
        Assert.True((bool)first["soon"]!);
        Assert.Empty(items.Single(item => (string?)item!["thumbprint"] == unused.Thumbprint)!["usedFor"]!.AsArray());
        Assert.True(proxy.HasEvent($"The certificate for {host} expires on"));
    }
}
