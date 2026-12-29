using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;
using ReverseProxy.Tls;
using ReverseProxy.Traffic;

namespace ReverseProxy.Tests;

public sealed class SharedHttpsTests(ITestOutputHelper output)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_https_sites_share_a_listener_and_keep_their_backend_identity_and_country_policy()
    {
        // No external DNS, trusted-root installation, HTTP.sys changes or machine certificates.
        var port = Environment.GetEnvironmentVariable("HYPROXY_TEST_PORT_443") == "1" ? 443 : TestPorts.Next();
        var portal = TestCertificates.UniqueName("portal");
        var payroll = TestCertificates.UniqueName("payroll");
        using var certificates = new TestCertificates();
        var first = certificates.Add([portal]);
        var second = certificates.Add([payroll]);
        var firstAddress = IPAddress.Parse("127.0.0.2");
        var secondAddress = IPAddress.Parse("127.0.0.3");
        var iisPortal = Environment.GetEnvironmentVariable("HYPROXY_IIS_PORTAL_PORT");
        var iisPayroll = Environment.GetEnvironmentVariable("HYPROXY_IIS_PAYROLL_PORT");
        Assert.Equal(iisPortal is null, iisPayroll is null);
        await using var portalOrigin = iisPortal is null ? await TestBackend.StartAsync("portal") : null;
        await using var payrollOrigin = iisPayroll is null ? await TestBackend.StartAsync("payroll") : null;
        var firstSni = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSni = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var portalTls = await TlsEndpointAsync(firstAddress, port, first, portalOrigin?.Port ?? int.Parse(iisPortal!), firstSni);
        await using var payrollTls = await TlsEndpointAsync(secondAddress, port, second, payrollOrigin?.Port ?? int.Parse(iisPayroll!), secondSni);

        SiteConfig Site(string name, string host) => TestProxy.Site(name, $"https://{name}.vm.test:{port}") with
        {
            Hosts = [host],
            HealthCheck = new() { Path = "/ready.txt", RequireSuccess = true, IntervalSeconds = 3600 },
        };
        var one = Site("portal", portal);
        var two = Site("payroll", payroll);
        using var directory = new TestFolder();
        var config = TestProxy.LoopbackConfig(one, two);
        config = config with { Listen = config.Listen with { HttpPort = null, HttpsPort = port } };
        await File.WriteAllBytesAsync(directory.Paths.Config, ConfigJson.Write(config), Token);
        using var store = new ConfigStore(directory.Paths, NullLogger<ConfigStore>.Instance);
        Assert.Null(store.FileError);
        var time = TimeProvider.System;
        var https = new Port("HTTPS");
        https.Set(Port.EndPointFor(config.Listen.Address, port));
        using var catalog = new CertificateCatalog(StoreLocation.CurrentUser, time, NullLogger<CertificateCatalog>.Instance);
        var monitor = new TrafficMonitor(time);
        await using var log = new TrafficLog(directory.Paths, store, time, NullLogger<TrafficLog>.Instance);
        await using var app = new ProxyApp(new Port("HTTP"), https, store, catalog, monitor, log, new RefusedClients(time),
            time, NullLoggerFactory.Instance, handler =>
            {
                handler.UseProxy = false;
                handler.SslOptions.CertificateChainPolicy = Trust(first, second);
                handler.ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint.Host switch
                {
                    "portal.vm.test" => firstAddress,
                    "payroll.vm.test" => secondAddress,
                    _ => throw new InvalidOperationException("Unexpected destination"),
                }, context.DnsEndPoint.Port, token);
            });

        await app.StartAsync(Token);
        try
        {
            Assert.Equal(port, https.Open?.Port);
            await Eventually.TrueAsync(() => Healthy("portal") && Healthy("payroll"));
            Assert.Equal(portal, await firstSni.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.Equal(payroll, await secondSni.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
            using var browser = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                SslOptions = { CertificateChainPolicy = Trust(first, second) },
                ConnectCallback = (context, token) => ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, token),
            }) { Timeout = TimeSpan.FromSeconds(10) };
            string Url(string host) => $"https://{host}:{port}/ready.txt";
            // Certificate chains and names are checked independently on both hops.
            var pages = await Task.WhenAll(browser.GetStringAsync(Url(portal), Token), browser.GetStringAsync(Url(payroll), Token));
            Assert.Equal(["portal", "payroll"], pages);
            await Eventually.TrueAsync(() => monitor.After(0, 10).Count == 2);
            foreach (var row in monitor.After(0, 10))
            {
                var site = Assert.Single(store.Current.Config.Sites, item => item.Name == row.Site);
                Assert.Equal(new Uri(Url(site.Hosts[0])).Authority, row.Host);
                Assert.Equal(site.Servers[0].Address, row.Server);
                Assert.Equal(TrafficResult.Forwarded, row.Result);
            }

            // Reuse both TLS connections after a site-only policy update.
            Save(two with { RequireTrustedCountry = true, TrustedCountries = ["AU"] });
            using var denied = await browser.GetAsync(Url(payroll), Token);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("portal", await browser.GetStringAsync(Url(portal), Token));
            await Eventually.TrueAsync(() => monitor.After(0, 10).Any(row =>
                row.Site == "payroll" && row.DenialReason == TrafficDenial.SiteCountry && row.Server == ""));
            if (payrollOrigin is not null && portalOrigin is not null)
            {
                Assert.Single(payrollOrigin.Requests);
                Assert.Equal(2, portalOrigin.Requests.Count);
                foreach (var (origin, host) in new[] { (portalOrigin, portal), (payrollOrigin, payroll) })
                {
                    Assert.Equal(host, origin.Probes.First().Host);
                    Assert.All(origin.Requests, request =>
                    {
                        Assert.Equal(new Uri(Url(host)).Authority, request.Host);
                        Assert.Equal("https", request.Headers["X-Forwarded-Proto"]);
                    });
                }
            }

            // Misroute payroll to the portal VM. Both leaf certificates are trusted, but the
            // hostname mismatch must take the probe down and prevent the other site answering.
            Save(two with { Servers = one.Servers });
            await Eventually.TrueAsync(() => app.ServersOf("payroll").Values.SingleOrDefault()?.State == "down");
            using var wrong = await browser.GetAsync(Url(payroll), Token);
            Assert.Equal(HttpStatusCode.BadGateway, wrong.StatusCode);
            await Eventually.TrueAsync(() => monitor.After(0, 10).Any(row =>
                row.Site == "payroll" && row.Detail.StartsWith("HTTPS problem: ", StringComparison.Ordinal)));
            Save(two);
            await Eventually.TrueAsync(() => Healthy("payroll"));
            Assert.Equal("payroll", await browser.GetStringAsync(Url(payroll), Token));
            output.WriteLine($"HTTPS port {port} on three loopback IPs, two {(iisPortal is null ? "test" : "IIS Express")} origins. " +
                "Both certificates, health checks, site isolation, wrong-name rejection and recovery verified.");
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }

        bool Healthy(string name) => app.ServersOf(name).Values.SingleOrDefault()?.State == "up";
        void Save(SiteConfig next)
        {
            var result = store.Save(config with { Sites = [one, next] }, store.Current.Version);
            Assert.False(result.Outdated);
            Assert.Empty(result.Problems);
        }
    }

    private static X509ChainPolicy Trust(X509Certificate2 first, X509Certificate2 second) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { first, second },
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck,
    };

    private static async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellation)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(address, port, cancellation);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Terminate each backend's TLS in the test process and pass HTTP/1.1 bytes unchanged
    // to its own loopback site. IIS Express needs no system-wide certificate binding.
    private static async Task<WebApplication> TlsEndpointAsync(IPAddress address, int port, X509Certificate2 certificate,
        int origin, TaskCompletionSource<string?> firstSni)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(options =>
            options.Listen(address, port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(options => options.ServerCertificateSelector = (_, host) =>
                {
                    firstSni.TrySetResult(host);
                    return certificate;
                });
                listener.Run(async connection =>
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
                    await using var server = await ConnectAsync(IPAddress.Loopback, origin, stop.Token);
                    var send = connection.Transport.Input.CopyToAsync(server, stop.Token);
                    var receive = server.CopyToAsync(connection.Transport.Output.AsStream(), stop.Token);
                    await Task.WhenAny(send, receive);
                    await stop.CancelAsync();
                    try
                    {
                        await Task.WhenAll(send, receive);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        // One end closed the connection.
                    }
                });
            }));
        var endpoint = builder.Build();
        try
        {
            await endpoint.StartAsync(Token);
            return endpoint;
        }
        catch
        {
            await endpoint.DisposeAsync();
            throw;
        }
    }
}
