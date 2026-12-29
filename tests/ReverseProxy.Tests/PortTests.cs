using System.Net;
using System.Net.Sockets;
using ReverseProxy.Admin;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class PortTests
{
    private const string Host = "intranet.example.com";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Another program that has the port, on all addresses or on one.</summary>
    private static TcpListener Occupy(int port, IPAddress? address = null)
    {
        var program = address is null ? TcpListener.Create(port) : new TcpListener(address, port);
        program.Start();
        return program;
    }

    private static async Task<string> AskAsync(TestProxy proxy, int port)
    {
        using var client = proxy.Client(); // A new one each time, so no old connection is reused.
        return await client.GetStringAsync($"http://{Host}:{port}/", Token);
    }

    private static string[] Errors(TestProxy proxy) =>
        [.. Notices.Find(proxy.Server, DateTimeOffset.UtcNow).Where(notice => notice.Level == "error").Select(notice => notice.Text)];

    [Fact]
    public async Task A_busy_port_does_not_stop_the_proxy_and_is_taken_when_it_becomes_free()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.Config(TestProxy.Site("intranet", backend.Address));
        var port = config.Listen.HttpPort!.Value;
        using (Occupy(port))
        {
            await using var proxy = await TestProxy.StartAsync(config);
            Assert.Null(proxy.Server.Http.Open);
            Assert.NotNull(proxy.Server.Https.Open);
            Assert.NotNull(proxy.Server.AdminPage.Open);
            Assert.Equal([$"Port {port} is already in use by another program. HTTP is not available until this is solved."], Errors(proxy));
            Assert.True(proxy.HasEvent($"HTTP: Port {port} is already in use by another program."));
        }

        using (var program = Occupy(port))
        {
            await using var proxy = await TestProxy.StartAsync(config);
            program.Stop();
            await Eventually.TrueAsync(() => proxy.Server.Http.Open is not null);
            Assert.Equal("backend", await AskAsync(proxy, port));
            Assert.Empty(Errors(proxy));
        }
    }

    [Fact]
    public async Task Another_program_on_one_address_of_the_same_port_is_noticed()
    {
        await using var backend = await TestBackend.StartAsync();
        var config = TestProxy.Config(TestProxy.Site("intranet", backend.Address));
        using var program = Occupy(config.Listen.HttpPort!.Value, IPAddress.Loopback);
        await using var proxy = await TestProxy.StartAsync(config);

        // Linux refuses to open the port on all addresses then; Windows allows it and splits the visitors up.
        await Eventually.TrueAsync(() => Notices.Find(proxy.Server, DateTimeOffset.UtcNow).Any(notice => notice.Level is "error" or "warning"));
        var notice = Assert.Single(Notices.Find(proxy.Server, DateTimeOffset.UtcNow), notice => notice.Level is "error" or "warning");
        Assert.Contains(proxy.Server.Http.Open is null ? "already in use by another program" : "Another program listens on port", notice.Text);

        program.Stop();
        await Eventually.TrueAsync(() => proxy.Server.Http is { Open: not null, Warning: null });
        Assert.Equal("backend", await AskAsync(proxy, proxy.HttpPort));
    }

    [Fact]
    public async Task Ports_can_be_changed_without_a_restart_and_open_connections_survive()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        var before = proxy.HttpPort;
        using var visitor = proxy.Client();
        await visitor.GetStringAsync($"http://{Host}:{before}/", Token);

        var after = TestPorts.Next();
        proxy.Change(config => config with { Listen = config.Listen with { HttpPort = after } });
        await Eventually.TrueAsync(() => proxy.Server.Http.Open?.Port == after);
        Assert.Equal("backend", await AskAsync(proxy, after));
        Assert.Equal("backend", await visitor.GetStringAsync($"http://{Host}:{before}/", Token)); // on its old connection
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(proxy, before));
    }

    [Fact]
    public async Task Moving_to_a_busy_port_keeps_the_old_one_until_the_new_one_is_free()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        var before = proxy.HttpPort;
        var busy = TestPorts.Next();
        using (Occupy(busy))
        {
            proxy.Change(config => config with { Listen = config.Listen with { HttpPort = busy } });
            await Eventually.TrueAsync(() => proxy.Server.Http.Problem is not null);
            Assert.Equal("backend", await AskAsync(proxy, before));
            Assert.Equal([$"Port {busy} is already in use by another program. HTTP is still using port {before}."], Errors(proxy));
        }

        await Eventually.TrueAsync(() => proxy.Server.Http.Open?.Port == busy);
        Assert.Equal("backend", await AskAsync(proxy, busy));
        Assert.Empty(Errors(proxy));
    }

    [Fact]
    public async Task The_address_can_be_changed_while_the_port_stays_the_same()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        var port = proxy.HttpPort;
        proxy.Change(config => config with { Listen = config.Listen with { Address = "127.0.0.1" } });
        await Eventually.TrueAsync(() => Equals(proxy.Server.Http.Open?.Address, IPAddress.Loopback));
        Assert.Equal("backend", await AskAsync(proxy, port));

        // An address this computer doesn't have. The proxy goes back to the one that worked.
        proxy.Change(config => config with { Listen = config.Listen with { Address = "192.0.2.1" } });
        await Eventually.TrueAsync(() => proxy.Server.Http.Problem is not null && proxy.Server.Http.Open is not null);
        Assert.Contains("192.0.2.1 is not an address of this server.", proxy.Server.Http.Problem);
        Assert.Equal("backend", await AskAsync(proxy, port));

        proxy.Change(config => config with { Listen = config.Listen with { Address = "*" } });
        await Eventually.TrueAsync(() => proxy.Server.Http.Open is { } open && !open.Address.Equals(IPAddress.Loopback));
        Assert.Equal("backend", await AskAsync(proxy, port));
        Assert.Null(proxy.Server.Http.Problem);
    }

    [Fact]
    public async Task Https_can_be_switched_off_and_on()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address)));
        var port = proxy.HttpsPort;
        proxy.Change(config => config with { Listen = config.Listen with { HttpsPort = null } });
        await Eventually.TrueAsync(() => proxy.Server.Https.Open is null);
        using (Occupy(port))
        {
            Assert.Null(proxy.Server.Https.Problem);
        }

        proxy.Change(config => config with { Listen = config.Listen with { HttpsPort = port } });
        await Eventually.TrueAsync(() => proxy.Server.Https.Open?.Port == port);
    }

    [Fact]
    public async Task The_admin_page_can_move_too()
    {
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config());
        var port = TestPorts.Next();
        proxy.Change(config => config with { Listen = config.Listen with { AdminPort = port } });
        await Eventually.TrueAsync(() => proxy.AdminPort == port);
        using var client = new HttpClient();
        Assert.Contains("version", await client.GetStringAsync($"http://127.0.0.1:{port}/api/hello", Token));
    }
}
