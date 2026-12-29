using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using ReverseProxy.Hosting;

namespace ReverseProxy.Tests;

public sealed class HttpsTests : IDisposable
{
    private readonly TestCertificates _certificates = new();
    private readonly string _host = TestCertificates.UniqueName("intranet");
    private readonly string _other = TestCertificates.UniqueName("shop");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _certificates.Dispose();

    /// <summary>Connects like a browser and tells which certificate it was shown.</summary>
    private static async Task<string?> CertificateShownAsync(TestProxy proxy, string? name)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.HttpsPort, Token);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = name }, Token);
        return (tls.RemoteCertificate as X509Certificate2)?.Thumbprint;
    }

    [Fact]
    public async Task Each_name_gets_its_own_certificate_including_after_a_renewal()
    {
        var first = _certificates.Add([_host], daysAgo: 60);
        var second = _certificates.Add([_other]);
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(
            TestProxy.Site("intranet", backend.Address) with { Hosts = [_host] },
            TestProxy.Site("shop", backend.Address) with { Hosts = [_other] }));
        Assert.Equal(first.Thumbprint, await CertificateShownAsync(proxy, _host));
        Assert.Equal(second.Thumbprint, await CertificateShownAsync(proxy, _other));
        Assert.Equal(first.Thumbprint, await CertificateShownAsync(proxy, null)); // a client that sends no name

        var renewed = _certificates.Add([_host], daysAgo: 0);
        proxy.Server.Certificates.Refresh(); // Happens by itself every minute.
        Assert.Equal(renewed.Thumbprint, await CertificateShownAsync(proxy, _host));
        Assert.Equal(second.Thumbprint, await CertificateShownAsync(proxy, _other));
    }

    [Fact]
    public async Task Requests_arrive_and_the_server_knows_they_were_encrypted()
    {
        _certificates.Add([_host]);
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Hosts = [_host] }));
        using var client = proxy.Client();
        using var response = await client.SendAsync(new(HttpMethod.Get, proxy.SecureUrl(_host)) { VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher }, Token);
        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal("https", backend.Requests.Single().Headers["X-Forwarded-Proto"]);
        Assert.Equal("https", (await proxy.LoggedAsync(_ => true)).Scheme);
    }

    [Fact]
    public async Task A_name_without_a_certificate_is_refused_and_reported()
    {
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Hosts = [_host] }));
        await Assert.ThrowsAnyAsync<Exception>(() => CertificateShownAsync(proxy, _host));
        await Eventually.TrueAsync(() => proxy.Server.Events.Latest.Any(item => item.Id == AppEvents.CertificateMissing.Id && item.Message.Contains(_host)));
    }

    [Fact]
    public async Task Old_encryption_is_refused()
    {
        _certificates.Add([_host]);
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Hosts = [_host] }));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.HttpsPort, Token);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
#pragma warning disable SYSLIB0039, CS0618 // That these are obsolete is the point.
        var options = new SslClientAuthenticationOptions { TargetHost = _host, EnabledSslProtocols = SslProtocols.Tls | SslProtocols.Tls11 };
#pragma warning restore SYSLIB0039, CS0618
        await Assert.ThrowsAnyAsync<Exception>(() => tls.AuthenticateAsClientAsync(options, Token));
    }

    [Fact]
    public async Task Http_can_be_redirected_to_https()
    {
        _certificates.Add([_host]);
        await using var backend = await TestBackend.StartAsync();
        await using var proxy = await TestProxy.StartAsync(TestProxy.Config(TestProxy.Site("intranet", backend.Address) with { Hosts = [_host], RedirectToHttps = true }));
        using var client = proxy.Client();
        using var response = await client.GetAsync(proxy.Url(_host, "/a%20b?c=d%2Fe"), Token);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(proxy.SecureUrl(_host, "/a%20b?c=d%2Fe"), response.Headers.Location?.AbsoluteUri);
        Assert.Equal("backend", await client.GetStringAsync(response.Headers.Location, Token));
        Assert.Single(backend.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Https_backends_must_be_trusted_at_startup_and_after_a_legacy_setting_changes(bool legacy)
    {
        var certificate = _certificates.Add([_host]);
        using var secure = new SecureServer(certificate);
        var site = TestProxy.Site("intranet", secure.Address) with
        {
            AcceptAnyCertificate = legacy,
            HealthCheck = new() { IntervalSeconds = 3600 },
        };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(site));
        // Only the automatic probe has run, so a failed visitor request cannot mask a successful probe.
        await Eventually.TrueAsync(() => Servers.StateOf(proxy, secure.Address) == "down");
        using var client = proxy.Client();
        using var response = await client.GetAsync(proxy.Url("intranet.example.com"), Token);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.StartsWith("HTTPS problem: ", (await proxy.LoggedAsync(_ => true)).Detail);

        proxy.Change(config => config with { Sites = [site with { AcceptAnyCertificate = !legacy }] });
        Assert.False(Assert.Single(proxy.Server.Store.Current.Active.Clusters).HttpClient!.DangerousAcceptAnyServerCertificate);
        using var retried = await client.GetAsync(proxy.Url("intranet.example.com"), Token);
        Assert.Equal(HttpStatusCode.BadGateway, retried.StatusCode);
        Assert.StartsWith("HTTPS problem: ", (await proxy.LoggedAsync(record => record.Id > 1)).Detail);
    }

    /// <summary>A small web server with HTTPS.</summary>
    private sealed class SecureServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, TestPorts.Next());

        public SecureServer(X509Certificate2 certificate)
        {
            _listener.Start();
            _ = RunAsync(certificate);
        }

        public string Address => $"https://{_listener.LocalEndpoint}";

        public void Dispose() => _listener.Dispose();

        private async Task RunAsync(X509Certificate2 certificate)
        {
            while (true)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(certificate);
                    _ = await tls.ReadAsync(new byte[8192]);
                    await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nsecure"u8.ToArray());
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException)
                {
                    // The proxy didn't trust the certificate.
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }
}
