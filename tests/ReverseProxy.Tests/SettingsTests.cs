using ReverseProxy.Config;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public class SettingsTests
{
    [Fact]
    public void Older_files_get_safe_defaults_and_the_configured_spelling_of_names()
    {
        Assert.True(ConfigJson.TryRead("""
            {"sites":[{"name":"Intranet","hosts":["office"],"servers":[{"address":"app/Office"}]}],
             "rules":[{"name":"Block office","sites":["intranet"],"servers":["APP/office"]}]}
            """u8, out var config, out _));
        var (tidy, problems) = ConfigCheck.Run(config);
        Assert.Empty(problems);
        Assert.False(tidy.RequireTrustedCountry);
        Assert.Empty(tidy.TrustedCountries);
        Assert.Empty(tidy.CountryGroups);
        Assert.Empty(tidy.TrustedCountryGroups);
        var site = Assert.Single(tidy.Sites);
        Assert.False(site.RequireTrustedCountry);
        Assert.Empty(site.TrustedCountries);
        Assert.Empty(site.TrustedCountryGroups);
        Assert.Equal(0, site.RequestsPerMinute);
        Assert.Empty(site.RequestHeaders);
        Assert.Empty(site.ResponseHeaders);
        Assert.Equal(["Intranet"], tidy.Rules[0].Sites);
        Assert.Equal(["http://app/Office"], tidy.Rules[0].Servers);
    }

    [Fact]
    public void Content_only_headers_cannot_be_added_to_a_request()
    {
        var site = TestProxy.Site("intranet", "app") with { RequestHeaders = new Dictionary<string, string> { ["Last-Modified"] = "yesterday" } };
        var (_, problems) = ConfigCheck.Run(new ProxyConfig { Sites = [site] });
        Assert.Equal("sites[0].requestHeaders", Assert.Single(problems).Field);
    }

    [Theory]
    [InlineData("X-Bad Name", "one")]
    [InlineData("X-Office", "one\r\ntwo")]
    [InlineData("Host", "override")]
    [InlineData("Connection", "close")]
    [InlineData("x-Forwarded-For", "client")]
    [InlineData("Content-Length", "0")]
    [InlineData("X-ReverseProxy-Id", "other")]
    [InlineData("Set-Cookie", "x=y")]
    [InlineData("Authorization", "text")]
    public void Header_validation_is_shared_by_both_directions(string name, string value)
    {
        var headers = new Dictionary<string, string> { [name] = value };
        var site = TestProxy.Site("intranet", "app") with { RequestHeaders = headers, ResponseHeaders = headers, RequestsPerMinute = -1 };
        var (_, problems) = ConfigCheck.Run(new ProxyConfig { Sites = [site] });
        Assert.Equal(["sites[0].requestsPerMinute", "sites[0].requestHeaders", "sites[0].responseHeaders"], problems.Select(p => p.Field));
    }

    [Fact]
    public void History_expires_old_buckets_and_weights_latency_by_request_count()
    {
        var clock = new ManualTime("2026-01-01T12:00:00Z");
        var monitor = new TrafficMonitor(clock);
        var record = new TrafficRecord { Time = clock.Now, Client = "127.0.0.1", Method = "GET",
            Result = TrafficResult.Forwarded, Status = 200, Received = 10, Sent = 90, Milliseconds = 5 };
        monitor.Add(record);
        monitor.Add(record);
        clock.Now = clock.Now.AddMinutes(30);
        monitor.Add(record with { Milliseconds = 20, Status = 503 });
        monitor.Add(record with { Method = "", Result = TrafficResult.Refused, Received = 0, Sent = 0 });
        var hour = monitor.Metrics().Hour;
        Assert.Equal(3, hour.Requests);
        Assert.Equal(10, hour.MeanMilliseconds);
        Assert.Equal(300, hour.Bytes);
        Assert.Equal(2, hour.Counts.Sum(bucket => bucket.Ok));
        Assert.Equal(1, hour.Counts.Sum(bucket => bucket.Blocked));
        Assert.Equal(1, hour.Counts.Sum(bucket => bucket.Failed));
        clock.Now = clock.Now.AddMinutes(30);
        Assert.Equal(1, monitor.Metrics().Hour.Requests);
        Assert.Equal(3, monitor.Metrics().Day.Requests);
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(0, monitor.Metrics().Day.Requests);
    }
}
