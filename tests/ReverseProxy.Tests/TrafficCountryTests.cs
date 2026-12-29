using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public class TrafficCountryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Country_totals_outlive_the_latest_requests_and_expire_with_the_chart_intervals()
    {
        var time = new ManualTime("2026-03-10T12:00:05Z");
        var monitor = new TrafficMonitor(time);
        var request = new TrafficRecord
        {
            Time = time.Now, Client = "8.8.8.8", Country = "US", Method = "GET", Result = TrafficResult.Forwarded, Status = 200,
        };
        for (var i = 0; i < 1500; i++)
        {
            monitor.Add(request);
        }

        // A response from the backend passed access checks, regardless of its HTTP status.
        monitor.Add(request with { Status = 403 });
        monitor.Add(request with { Status = 503 });
        monitor.Add(request with { Status = 307, Result = TrafficResult.Redirected });
        monitor.Add(request with { Status = 403, Result = TrafficResult.Blocked, DenialReason = TrafficDenial.AccessRule });
        monitor.Add(request with { Status = 404, Result = TrafficResult.NoSite });
        monitor.Add(request with { Status = 502, Result = TrafficResult.ServerError });
        monitor.Add(request with { Status = 0, Result = TrafficResult.VisitorLeft });
        var first = new TrafficCountryCount("US", 1503, 1);
        Assert.Equal(first, Assert.Single(monitor.Metrics().Live.Countries));
        Assert.Equal(1000, monitor.After(0, 2000).Count);

        time.Now = time.Now.AddMinutes(10);
        monitor.Add(request with { Client = "1.0.0.1", Country = "AU", Result = TrafficResult.Blocked, Status = 403,
            DenialReason = TrafficDenial.SiteCountry });
        var second = new TrafficCountryCount("AU", 0, 1);
        Assert.Equal(second, Assert.Single(monitor.Metrics().Live.Countries));
        Assert.Contains(first, monitor.Metrics().Hour.Countries);
        time.Now = time.Now.AddMinutes(50);
        Assert.Empty(monitor.Metrics().Live.Countries);
        Assert.Equal(second, Assert.Single(monitor.Metrics().Hour.Countries));
        Assert.Contains(first, monitor.Metrics().Day.Countries);
        time.Now = time.Now.AddDays(1);
        Assert.Empty(monitor.Metrics().Day.Countries);
    }

    [Fact]
    public async Task Traffic_uses_the_direct_peers_country_even_when_country_checks_are_off()
    {
        using var folder = new TestFolder();
        using var store = new ConfigStore(folder.Paths, NullLogger<ConfigStore>.Instance);
        var time = TimeProvider.System;
        var monitor = new TrafficMonitor(time);
        await using var log = new TrafficLog(folder.Paths, store, time, NullLogger<TrafficLog>.Instance);
        var pipeline = new ProxyPipeline(store, monitor, log, new RequestLimit(time), new Port("HTTPS"), time, NullLogger<ProxyPipeline>.Instance);
        var config = TestProxy.LoopbackConfig() with { AllowedClients = ["8.8.8.8", "1.0.0.1"] };
        Assert.Empty(store.Save(config, store.Current.Version).Problems);

        async Task<TrafficRecord> RecordAsync(string ip)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Headers["X-Forwarded-For"] = "1.0.0.1";
            context.Request.Headers["CF-IPCountry"] = "GB";
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            await pipeline.RecordAsync(context, request => pipeline.CheckAddressAsync(request, _ => Task.CompletedTask));
            return Assert.Single(monitor.After(0, 1));
        }

        var allowed = await RecordAsync("::ffff:8.8.8.8");
        Assert.Equal("US", allowed.Country);
        Assert.Null(allowed.DenialReason);
        var outside = await RecordAsync("8.8.4.4");
        Assert.Equal("US", outside.Country);
        Assert.Equal(TrafficDenial.AddressList, outside.DenialReason);
        var enabled = config with { RequireTrustedCountry = true, TrustedCountries = ["US"] };
        Assert.Empty(store.Save(enabled, store.Current.Version).Problems);
        var denied = await RecordAsync("1.0.0.1");
        Assert.Equal("AU", denied.Country);
        Assert.Equal(TrafficDenial.GlobalCountry, denied.DenialReason);
        Assert.Empty(denied.Site);
        Assert.EndsWith(",AU,globalCountry", TrafficLog.Format(denied));
        Assert.Contains(new TrafficCountryCount("US", 1, 1), monitor.Metrics().Live.Countries);
        Assert.Contains(new TrafficCountryCount("AU", 0, 1), monitor.Metrics().Live.Countries);
    }

    [Fact]
    public async Task Live_status_distinguishes_denials_and_counts_every_refusal_without_duplicate_rows()
    {
        var time = new ManualTime("2026-03-10T12:00:05Z");
        await using var backend = await TestBackend.StartAsync();
        var portal = TestProxy.Site("portal", backend.Address) with { RequestsPerMinute = 1 };
        var payroll = TestProxy.Site("payroll", backend.Address) with { RequireTrustedCountry = true, TrustedCountries = ["US"] };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(portal, payroll) with
        {
            Rules = [new() { Name = "Private", Paths = ["/admin"] }],
        }, time);
        using var client = proxy.Client();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "8.8.8.8");
        client.DefaultRequestHeaders.Add("CF-IPCountry", "US");
        Assert.Equal("backend", await client.GetStringAsync(proxy.Url("portal.example.com"), Token));
        using var rule = await client.GetAsync(proxy.Url("portal.example.com", "/admin"), Token);
        Assert.Equal(HttpStatusCode.Forbidden, rule.StatusCode);
        using var limited = await client.GetAsync(proxy.Url("portal.example.com"), Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var site = await client.GetAsync(proxy.Url("payroll.example.com"), Token);
        Assert.Equal(HttpStatusCode.Forbidden, site.StatusCode);
        proxy.Change(config => config with { RequireTrustedCountry = true, TrustedCountries = ["US"] });
        using var global = await client.GetAsync(proxy.Url("portal.example.com"), Token);
        Assert.Equal(HttpStatusCode.Forbidden, global.StatusCode);
        await proxy.LoggedAsync(record => record.DenialReason == TrafficDenial.GlobalCountry);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("", await RawHttp.SendAsync(proxy.HttpPort, "GET / HTTP/1.1\r\nHost: portal.example.com\r\n\r\n", "127.0.0.9"));
        }

        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{proxy.AdminPort}") };
        using var signedIn = await browser.PostAsJsonAsync("/api/sign-in", new { password = TestProxy.Password }, Token);
        var session = JsonNode.Parse(await signedIn.Content.ReadAsStringAsync(Token))!;
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string?)session["key"]);
        var live = JsonNode.Parse(await browser.GetStringAsync("/api/live", Token))!;
        var rows = live["requests"]!.AsArray();
        Assert.Equal(6, rows.Count);
        Assert.All(rows, row => Assert.Null(row!["country"]));
        JsonNode Denial(string reason) => Assert.Single(rows, row => (string?)row!["denialReason"] == reason)!;
        Assert.Equal("portal", (string?)Denial("accessRule")["site"]);
        Assert.True((bool)Denial("accessRule")["blockedByRule"]!);
        Assert.Equal("portal", (string?)Denial("rateLimit")["site"]);
        Assert.Equal("payroll", (string?)Denial("siteCountry")["site"]);
        Assert.Equal("", (string?)Denial("globalCountry")["site"]);
        Assert.Equal("", (string?)Denial("addressList")["site"]);
        foreach (var period in new[] { "live", "hour", "day" })
        {
            var totals = Assert.Single(live["metrics"]![period]!["countries"]!.AsArray())!;
            Assert.Null(totals["country"]);
            Assert.Equal(1, (int)totals["allowed"]!);
            Assert.Equal(6, (int)totals["denied"]!);
        }

        Assert.Single(backend.Requests);
    }
}
