using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Access;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public class CountryTests
{
    // These addresses exercise the bundled database only. No network traffic goes to them.
    [Theory]
    [InlineData("8.8.8.8", "US")]
    [InlineData("::ffff:8.8.8.8", "US")]
    [InlineData("2001:4860:4860::8888", "US")]
    [InlineData("1.0.0.1", "AU")]
    [InlineData("127.0.0.1", null)]
    [InlineData("::1", null)]
    [InlineData("10.0.0.1", null)]
    [InlineData("172.16.1.1", null)]
    [InlineData("192.168.1.1", null)]
    [InlineData("fd00::1", null)]
    [InlineData("192.0.2.12", null)]
    [InlineData("2001:db8::1", null)]
    public void The_local_database_resolves_public_addresses(string ip, string? expected) =>
        Assert.Equal(expected, CountryDatabase.Find(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("0.0.0.0/0", "AU")]
    [InlineData("::/0", "AU")]
    [InlineData("0.255.255.255-1.0.0.0", "AU")]
    [InlineData("1.0.0.255-1.0.1.0", "CN")]
    [InlineData("1.0.0.254-1.0.4.0", "CN")] // Both ends are AU. The matching networks are in the middle.
    [InlineData("::ffff:8.8.8.8", "US")]
    [InlineData("2001:4860:4860::8888/128", "US")]
    public void Country_coverage_finds_the_requested_country_within_inclusive_ranges(string entry, string code)
    {
        var reachable = CountryDatabase.Reachable([entry], new HashSet<string> { code });
        Assert.Equal(code, Assert.Single(reachable));
    }

    [Fact]
    public void Country_coverage_combines_overlaps_and_keeps_the_two_address_families_separate()
    {
        string[] entries =
        [
            "1.0.1.0/24", "1.0.0.250-1.0.1.10", "1.0.1.1", "1.0.0.0/24", "2001:4860:4860::/64",
        ];
        var reachable = CountryDatabase.Reachable(entries, new HashSet<string> { "US", "AU", "CN", "GB" });
        Assert.Equal(new[] { "AU", "CN", "US" }, reachable.Order());
        Assert.Empty(CountryDatabase.Reachable(["1.0.0.0/24"], new HashSet<string> { "CN" }));
        Assert.Empty(CountryDatabase.Reachable(entries, new HashSet<string>()));
        Assert.Empty(CountryDatabase.Reachable([], reachable));
    }

    [Fact]
    public void Unknown_networks_and_maximum_addresses_do_not_leak_into_other_networks_or_wrap_around()
    {
        string[] entries =
        [
            "10.0.0.0/8", "127.0.0.1", "::1", "::ffff:192.168.1.1", "fd00::/8", "255.255.255.255/32",
            "ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff/128",
        ];
        Assert.Empty(CountryDatabase.Reachable(entries, new HashSet<string> { "US", "AU" }));
    }

    [Fact]
    public async Task Trusted_countries_apply_before_site_rules_and_follow_live_changes()
    {
        using var folder = new TestFolder();
        using var store = new ConfigStore(folder.Paths, NullLogger<ConfigStore>.Instance);
        var time = TimeProvider.System;
        var monitor = new TrafficMonitor(time);
        await using var log = new TrafficLog(folder.Paths, store, time, NullLogger<TrafficLog>.Instance);
        var pipeline = new ProxyPipeline(store, monitor, log, new RequestLimit(time), new Port("HTTPS"), time, NullLogger<ProxyPipeline>.Instance);
        var config = TestProxy.Config(TestProxy.Site("intranet", "http://127.0.0.1:8081")) with
        {
            AllowedClients = ["8.8.8.8", "2001:4860:4860::8888", "1.0.0.1", "127.0.0.1"],
            TrustedCountries = ["au"],
            Rules = [new() { Name = "Everyone", Action = RuleAction.Allow }],
        };
        Assert.Empty(store.Save(config, store.Current.Version).Problems);
        long lastRecord = 0;

        async Task CheckAsync(string address, int status)
        {
            var client = IPAddress.Parse(address);
            var preview = store.Current.Active.PreviewAccess(client, new Uri("https://intranet.example.com/"));
            Assert.Equal(status == 200, preview.Allowed);
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = client;
            context.Request.Host = new HostString("intranet.example.com");
            context.Request.Method = "GET";
            context.Request.Headers["X-Forwarded-For"] = "1.0.0.1";
            var routed = false;
            await pipeline.RecordAsync(context, request => pipeline.CheckAddressAsync(request, _ =>
            {
                routed = true;
                return Task.CompletedTask;
            }));
            Assert.Equal(status, context.Response.StatusCode);
            Assert.Equal(preview.Allowed, routed);
            var record = Assert.Single(monitor.After(lastRecord, 1));
            lastRecord = record.Id;
            if (!preview.Allowed)
            {
                Assert.Equal((TrafficResult.Blocked, preview.Message, ""), (record.Result, record.Detail, record.Server));
            }
        }

        await CheckAsync("8.8.8.8", 200);
        var enabled = config with { RequireTrustedCountry = true };
        Assert.Empty(store.Save(enabled, store.Current.Version).Problems);
        await CheckAsync("8.8.8.8", 403);
        await CheckAsync("::ffff:8.8.8.8", 403);
        await CheckAsync("2001:4860:4860::8888", 403);
        await CheckAsync("1.0.0.1", 200);
        await CheckAsync("127.0.0.1", 403);
        Assert.Empty(store.Save(enabled with { TrustedCountries = ["US"] }, store.Current.Version).Problems);
        await CheckAsync("8.8.8.8", 200);
        await CheckAsync("2001:4860:4860::8888", 200);
        await CheckAsync("1.0.0.1", 403);
        var grouped = enabled with
        {
            CountryGroups = [new() { Name = "Oceania", Countries = ["au", "NZ"] }],
            TrustedCountries = [],
            TrustedCountryGroups = ["oceania"],
        };
        Assert.Empty(store.Save(grouped, store.Current.Version).Problems);
        await CheckAsync("1.0.0.1", 200);
        await CheckAsync("8.8.8.8", 403);
        Assert.Empty(store.Save(config, store.Current.Version).Problems);
        await CheckAsync("8.8.8.8", 200);
    }

    [Fact]
    public void Trusted_countries_still_require_an_allowed_address_and_permission_for_the_path()
    {
        var active = new ActiveConfig(TestProxy.Config(TestProxy.Site("intranet", "http://127.0.0.1:8081")) with
        {
            AllowedClients = ["8.8.8.8"],
            RequireTrustedCountry = true,
            TrustedCountries = ["US"],
            Rules = [new() { Name = "Private", Paths = ["/private"] }],
        });
        AccessPreview Check(string ip, string path) => active.PreviewAccess(IPAddress.Parse(ip), new Uri($"https://intranet.example.com{path}"));
        Assert.True(Check("8.8.8.8", "/").Allowed);
        Assert.Contains("Private", Check("8.8.8.8", "/private").Message);
        Assert.Contains("not in the list", Check("8.8.4.4", "/").Message);
    }

    [Fact]
    public void A_site_can_narrow_the_global_trusted_list_but_cannot_expand_it()
    {
        var site = TestProxy.Site("payroll", "http://127.0.0.1:8081") with
        {
            RequireTrustedCountry = true,
            TrustedCountries = ["US"],
        };
        var settings = TestProxy.LoopbackConfig(site) with
        {
            AllowedClients = ["8.8.8.8", "2001:4860:4860::8888", "1.0.0.1"],
            RequireTrustedCountry = true,
            TrustedCountries = ["US", "AU"],
            Rules = [new() { Name = "Private", Paths = ["/private"] }],
        };
        var active = new ActiveConfig(settings);
        AccessPreview Check(string ip, string path = "/") =>
            active.PreviewAccess(IPAddress.Parse(ip), new Uri($"https://payroll.example.com{path}"));

        Assert.True(Check("8.8.8.8").Allowed);
        Assert.True(Check("2001:4860:4860::8888").Allowed);
        Assert.Contains("Private", Check("8.8.8.8", "/private").Message);
        var restricted = Check("1.0.0.1", "/private");
        Assert.False(restricted.Allowed);
        Assert.Equal("AU", restricted.Country);
        Assert.Contains(site.Name, restricted.Message);

        active = new ActiveConfig(settings with { TrustedCountries = ["AU"] });
        var global = Check("8.8.8.8");
        Assert.False(global.Allowed);
        Assert.Equal("US", global.Country);
        Assert.Equal("Country US is outside the trusted list.", global.Message);
        Assert.False(Check("1.0.0.1").Allowed);

        active = new ActiveConfig(settings with { TrustedCountries = ["AU"], Sites = [site with { RequireTrustedCountry = false }] });
        Assert.True(Check("1.0.0.1").Allowed);
        Assert.Equal(global, Check("8.8.8.8"));
    }

    [Fact]
    public async Task Only_the_matched_site_checks_its_trusted_list_before_redirects_and_forwarding()
    {
        await using var general = await TestBackend.StartAsync("general");
        await using var payroll = await TestBackend.StartAsync("payroll");
        var root = TestProxy.Site("portal", general.Address);
        var restricted = TestProxy.Site("payroll", payroll.Address) with
        {
            Hosts = root.Hosts,
            Path = "/payroll",
            TrustedCountries = ["US"],
        };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(root, restricted) with
        {
            AllowedClients = ["127.0.0.1", "10.0.0.0/8"],
            Rules = [new() { Name = "Everyone", Action = RuleAction.Allow }],
        });
        using var client = proxy.Client();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "8.8.8.8");
        client.DefaultRequestHeaders.Add("CF-IPCountry", "US");
        var token = TestContext.Current.CancellationToken;
        var url = proxy.Url("portal.example.com", "/payroll/report");
        Assert.Equal("payroll", await client.GetStringAsync(url, token));

        proxy.Change(settings => settings with { Sites = [root, restricted with { RequireTrustedCountry = true }] });
        using var blocked = await client.GetAsync(url, token);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Loopback, new Uri(url));
        Assert.False(preview.Allowed);
        Assert.Null(preview.Country);
        Assert.Contains(restricted.Name, preview.Message);
        var lan = IPAddress.Parse("10.0.0.7");
        var active = proxy.Server.Store.Current.Active;
        Assert.False(active.PreviewAccess(lan, new Uri(url)).Allowed);
        Assert.True(active.PreviewAccess(lan, new Uri(proxy.Url("portal.example.com"))).Allowed);
        var record = await proxy.LoggedAsync(item => item.Result == TrafficResult.Blocked);
        Assert.Equal((restricted.Name, preview.Message, ""), (record.Site, record.Detail, record.Server));
        Assert.Equal("general", await client.GetStringAsync(proxy.Url("portal.example.com"), token));
        Assert.Single(general.Requests);

        proxy.Change(settings => settings with { Sites = [root, restricted with { RequireTrustedCountry = true, RedirectToHttps = true }] });
        using var beforeRedirect = await client.GetAsync(url, token);
        Assert.Equal(HttpStatusCode.Forbidden, beforeRedirect.StatusCode);
        Assert.Null(beforeRedirect.Headers.Location);
        Assert.Single(payroll.Requests);

        proxy.Change(settings => settings with { Sites = [root, restricted] });
        Assert.Equal("payroll", await client.GetStringAsync(url, token));
        Assert.Equal(2, payroll.Requests.Count);
    }

    [Fact]
    public async Task Trusted_only_blocks_unknown_addresses_on_open_connections_until_disabled()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.Config(TestProxy.Site("intranet", backend.Address));
        await using var proxy = await TestProxy.StartAsync(config with
        {
            Listen = config.Listen with { Address = "127.0.0.1" },
            AllowedClients = ["127.0.0.1", "10.0.0.0/8", "192.0.2.0/24", "fd00::/8"],
            Rules = [new() { Name = "Everyone", Action = RuleAction.Allow }],
            TrustedCountries = ["US"],
        });
        using var client = proxy.Client();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "8.8.8.8");
        client.DefaultRequestHeaders.Add("CF-IPCountry", "US");
        var token = TestContext.Current.CancellationToken;
        var url = proxy.Url("intranet.example.com");
        Assert.Equal("backend", await client.GetStringAsync(url, token));
        proxy.Change(settings => settings with { RequireTrustedCountry = true });
        using var response = await client.GetAsync(url, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var record = await proxy.LoggedAsync(record => record.Result == TrafficResult.Blocked);
        Assert.Contains("no known country", record.Detail);
        Assert.Single(backend.Requests);
        foreach (var address in new[] { "127.0.0.1", "10.0.0.10", "192.0.2.12", "fd00::1" })
        {
            var preview = proxy.Server.Store.Current.Active.PreviewAccess(IPAddress.Parse(address), new Uri(url));
            Assert.False(preview.Allowed);
            Assert.Null(preview.Country);
            Assert.Equal(record.Detail, preview.Message);
        }

        proxy.Change(settings => settings with { RequireTrustedCountry = false });
        Assert.Equal("backend", await client.GetStringAsync(url, token));
        Assert.Equal(2, backend.Requests.Count);
    }

    [Fact]
    public async Task A_saved_trusted_list_leaves_path_rules_in_effect_when_country_filtering_is_off()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.Config(TestProxy.Site("intranet", backend.Address));
        await using var proxy = await TestProxy.StartAsync(config with
        {
            Listen = config.Listen with { Address = "127.0.0.1" },
            TrustedCountries = ["US"],
            Rules = [new() { Name = "Private", Paths = ["/private"] }],
        });
        using var client = proxy.Client();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "8.8.8.8");
        client.DefaultRequestHeaders.Add("CF-IPCountry", "US");
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("backend", await client.GetStringAsync(proxy.Url("intranet.example.com"), token));
        using var response = await client.GetAsync(proxy.Url("intranet.example.com", "/private"), token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(backend.Requests);
    }
}
