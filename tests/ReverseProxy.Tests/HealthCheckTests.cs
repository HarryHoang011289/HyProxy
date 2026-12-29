using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class HealthCheckTests
{
    private const string Host = "intranet.example.com";

    [Fact]
    public async Task The_check_page_decides_which_servers_are_up()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", one.Address, two.Address) with
        {
            HealthCheck = new() { IntervalSeconds = 2, Path = "/health?full=1" },
        }));
        using var client = proxy.Client();
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, one.Address) == "up" && Servers.StateOf(proxy, two.Address) == "up");

        one.HealthStatus = 500;
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, one.Address) == "down");
        Assert.Equal("The check page answered with status 500", proxy.Server.Proxy.ServersOf("intranet")[one.Address].Problem);
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 6), answer => Assert.Equal("two", answer));

        one.HealthStatus = 404; // Below 500, so the server itself works.
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, one.Address) == "up");
        Assert.Contains("one", await Servers.AskAsync(client, proxy.Url(Host), 4));

        proxy.Change(config => config with { Sites = [config.Sites[0] with { HealthCheck = config.Sites[0].HealthCheck with { RequireSuccess = true } }] });
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, one.Address) == "down");
    }

    [Fact]
    public async Task New_and_changed_sites_are_checked_at_once()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        var down = $"http://127.0.0.1:{TestPorts.Next()}";
        var rarely = new HealthCheckSettings { IntervalSeconds = 3600 };
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("other", two.Address) with { HealthCheck = rarely }));
        await Eventually.TrueAsync(() => two.HealthChecks == 1);

        var site = TestProxy.Site("intranet", one.Address) with { HealthCheck = rarely };
        proxy.Change(config => config with { Sites = [config.Sites[0], site] });
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, one.Address) == "up");

        proxy.Change(config => config with { Sites = [config.Sites[0], site with { Servers = [.. site.Servers, new() { Address = down }] }] });
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, down) == "down");
        Assert.Equal((2, 1), (one.HealthChecks, two.HealthChecks)); // The other site did not change.
    }
}

/// <summary>Short questions about the servers of the site "intranet".</summary>
internal static class Servers
{
    public static string StateOf(TestProxy proxy, string address) => proxy.Server.Proxy.ServersOf("intranet")[address].State;

    public static async Task<string[]> AskAsync(HttpClient client, string url, int times)
    {
        var answers = new string[times];
        for (var i = 0; i < times; i++)
        {
            answers[i] = await client.GetStringAsync(url, TestContext.Current.CancellationToken);
        }

        return answers;
    }
}
