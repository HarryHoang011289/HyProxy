using System.Net;
using Microsoft.AspNetCore.Http;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class LoadBalancingTests
{
    private const string Host = "intranet.example.com";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requests_go_to_each_server_in_turn()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        await using var three = await TestBackend.StartAsync("three");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", one.Address, two.Address, three.Address)));
        using var client = proxy.Client();
        var answers = await Servers.AskAsync(client, proxy.Url(Host), 9);
        Assert.All(answers.GroupBy(answer => answer), group => Assert.Equal(3, group.Count()));
        Assert.Equal(3, answers.Distinct().Count());
    }

    [Fact]
    public async Task Least_busy_avoids_the_server_that_is_still_working()
    {
        var finish = new TaskCompletionSource();
        var working = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestDelegate Handler(string name) => async context =>
        {
            if (context.Request.Path == "/slow")
            {
                working.SetResult(name);
                await finish.Task;
            }

            await context.Response.WriteAsync(name);
        };
        await using var one = await TestBackend.StartAsync("one", Handler("one"));
        await using var two = await TestBackend.StartAsync("two", Handler("two"));
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(
            TestProxy.Site("intranet", one.Address, two.Address) with { LoadBalancing = LoadBalancing.LeastBusy }));
        using var client = proxy.Client();
        var slow = client.GetStringAsync(proxy.Url(Host, "/slow"), Token);
        var busy = await working.Task;
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 6), answer => Assert.NotEqual(busy, answer));
        finish.SetResult();
        await slow;
    }

    [Fact]
    public async Task First_available_uses_the_standby_only_while_the_first_is_down()
    {
        await using var first = await TestBackend.StartAsync("first");
        await using var standby = await TestBackend.StartAsync("standby");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(
            TestProxy.Site("intranet", first.Address, standby.Address) with { LoadBalancing = LoadBalancing.FirstAvailable }));
        using var client = proxy.Client();
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 4), answer => Assert.Equal("first", answer));

        await first.StopAsync();
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 4), answer => Assert.Equal("standby", answer));

        await first.RestartAsync();
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, first.Address) == "up", seconds: 30);
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 4), answer => Assert.Equal("first", answer));
    }

    [Fact]
    public async Task Servers_can_be_switched_off_for_maintenance()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", one.Address, two.Address)));
        using var client = proxy.Client();
        void Switch(bool first, bool second) => proxy.Change(config => config with
        {
            Sites = [config.Sites[0] with { Servers = [new() { Address = one.Address, Enabled = first }, new() { Address = two.Address, Enabled = second }] }],
        });

        Switch(false, true);
        Assert.All(await Servers.AskAsync(client, proxy.Url(Host), 6), answer => Assert.Equal("two", answer));

        Switch(false, false);
        using var response = await client.GetAsync(proxy.Url(Host), Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("switched off", await response.Content.ReadAsStringAsync(Token));

        Switch(true, true);
        Assert.Contains("one", await Servers.AskAsync(client, proxy.Url(Host), 4));
    }

    [Fact]
    public async Task Sticky_sessions_keep_a_visitor_on_one_server_until_it_goes_away()
    {
        await using var one = await TestBackend.StartAsync("one");
        await using var two = await TestBackend.StartAsync("two");
        TestBackend[] backends = [one, two];
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", one.Address, two.Address) with { StickySessions = true }));
        using var visitor = proxy.Client(cookies: true);
        using var other = proxy.Client(cookies: true);
        var home = (await Servers.AskAsync(visitor, proxy.Url(Host), 6)).Distinct().Single();
        Assert.NotEqual(home, (await Servers.AskAsync(other, proxy.Url(Host), 6)).Distinct().Single());

        await backends.Single(backend => backend.Name == home).StopAsync();
        var refuge = (await Servers.AskAsync(visitor, proxy.Url(Host), 6)).Distinct().Single();
        Assert.NotEqual(home, refuge);

        // The visitor's session now lives on the second server. It must not move back when the first returns.
        await backends.Single(backend => backend.Name == home).RestartAsync();
        await Eventually.TrueAsync(() => backends.All(backend => Servers.StateOf(proxy, backend.Address) == "up"), seconds: 30);
        Assert.Equal(refuge, (await Servers.AskAsync(visitor, proxy.Url(Host), 6)).Distinct().Single());
    }
}
