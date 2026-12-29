using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using ReverseProxy.Admin;
using ReverseProxy.Config;
using ReverseProxy.Proxying;
using ReverseProxy.Tls;
using ReverseProxy.Traffic;

namespace ReverseProxy.Hosting;

/// <summary>The whole program: puts the parts together, starts and stops them.</summary>
public sealed class ProxyServer : IAsyncDisposable
{
    /// <summary>How long downloads and other open requests get to finish when the service stops.</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Port _admin = new("Admin page");
    private readonly Port _adminIpv6 = new("Admin page over IPv6", quiet: true);
    private readonly AdminApp _adminApp;
    private readonly AdminPassword _password;
    private readonly CancellationTokenSource _stopping = new();
    private Task _background = Task.CompletedTask;

    /// <param name="certificateStore">The computer's own store on a server; tests use the current user's.</param>
    public ProxyServer(AppPaths paths, EventBuffer events, ILoggerFactory loggerFactory, TimeProvider time,
        StoreLocation certificateStore = StoreLocation.LocalMachine)
    {
        _time = time;
        _log = loggerFactory.CreateLogger<ProxyServer>();
        Paths = paths;
        Events = events;
        Store = new ConfigStore(paths, loggerFactory.CreateLogger<ConfigStore>());
        Certificates = new CertificateCatalog(certificateStore, time, loggerFactory.CreateLogger<CertificateCatalog>());
        Monitor = new TrafficMonitor(time);
        Refused = new RefusedClients(time);
        TrafficLog = new TrafficLog(paths, Store, time, loggerFactory.CreateLogger<TrafficLog>());
        Proxy = new ProxyApp(Http, Https, Store, Certificates, Monitor, TrafficLog, Refused, time, loggerFactory);
        _password = new AdminPassword(paths);
        _adminApp = new AdminApp(this, _admin, _adminIpv6, _password, time, loggerFactory);
    }

    public static string Version { get; } = typeof(ProxyServer).Assembly.GetName().Version!.ToString(3);

    public AppPaths Paths { get; }
    public EventBuffer Events { get; }
    public ConfigStore Store { get; }
    public CertificateCatalog Certificates { get; }
    public TrafficMonitor Monitor { get; }
    public TrafficLog TrafficLog { get; }
    public RefusedClients Refused { get; }
    public Port Http { get; } = new("HTTP");
    public Port Https { get; } = new("HTTPS");
    public Port AdminPage => _admin;
    public IReadOnlyList<Port> Ports => [Http, Https, _admin];
    internal ProxyApp Proxy { get; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        SetPorts(Store.Current);
        Store.Changed += SetPorts;

        await Proxy.StartAsync(cancellationToken);
        await _adminApp.StartAsync(cancellationToken);
        _background = Task.WhenAll(Store.WatchAsync(), Certificates.WatchAsync(), RemindOfExpiryAsync());

        _log.LogInformation(AppEvents.Started, "ReverseProxy {Version} started. Admin page: http://localhost:{Port}",
            Version, _admin.Open?.Port ?? Store.Current.Config.Listen.AdminPort);
        if (!_password.IsSet)
        {
            _log.LogWarning("The admin page has no password yet. Run \"ReverseProxy.exe set-password\" as an administrator.");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Store.Changed -= SetPorts;
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(DrainTime);
        await Task.WhenAll(Proxy.StopAsync(drain.Token), _adminApp.StopAsync(drain.Token));

        await _stopping.CancelAsync();
        Store.Dispose();
        Certificates.Dispose();
        await _background;
        await TrafficLog.DisposeAsync();
        _log.LogInformation(AppEvents.Stopped, "ReverseProxy stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await Proxy.DisposeAsync();
        await _adminApp.DisposeAsync();
    }

    private void SetPorts(ConfigSnapshot snapshot)
    {
        var listen = snapshot.Config.Listen;
        Http.Set(Port.EndPointFor(listen.Address, listen.HttpPort));
        Https.Set(Port.EndPointFor(listen.Address, listen.HttpsPort));
        _admin.Set(new IPEndPoint(IPAddress.Loopback, listen.AdminPort));
        _adminIpv6.Set(new IPEndPoint(IPAddress.IPv6Loopback, listen.AdminPort));
    }

    /// <summary>Writes to the event log once a day while a certificate that is in use is about to expire.</summary>
    private async Task RemindOfExpiryAsync()
    {
        try
        {
            while (true)
            {
                var hosts = Store.Current.Config.Sites.SelectMany(site => site.Hosts).Distinct();
                foreach (var (host, certificate) in hosts.Select(host => (host, Certificates.Find(host))))
                {
                    if (certificate is not null && Notices.ExpiresSoon(certificate, _time.GetUtcNow()))
                    {
                        _log.LogWarning(AppEvents.CertificateExpiring, "The certificate for {Host} expires on {Date:yyyy-MM-dd}.", host, certificate.Certificate.NotAfter);
                    }
                }

                await Task.Delay(TimeSpan.FromDays(1), _time, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
