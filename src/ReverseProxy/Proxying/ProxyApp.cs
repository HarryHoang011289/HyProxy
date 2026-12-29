using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReverseProxy.Access;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Tls;
using ReverseProxy.Traffic;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.Model;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace ReverseProxy.Proxying;

/// <summary>
/// The web server that visitors talk to. It knows nothing about the admin page,
/// which runs in a web server of its own (<see cref="Admin.AdminApp"/>).
/// </summary>
internal sealed class ProxyApp : IAsyncDisposable
{
    /// <summary>A server that is switched off doesn't refuse connections, it just doesn't answer. Move on quickly.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Windows knows TLS 1.3 from Server 2022 on. Older versions are only asked for what they have.</summary>
    private static readonly SslProtocols SecureProtocols = OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)
        ? SslProtocols.Tls12
        : SslProtocols.Tls12 | SslProtocols.Tls13;

    private readonly WebApplication _app;
    private readonly InMemoryConfigProvider _routes;
    private readonly ConfigStore _store;

    public ProxyApp(Port http, Port https, ConfigStore store, CertificateCatalog certificates, TrafficMonitor monitor,
        TrafficLog trafficLog, RefusedClients refused, TimeProvider time, ILoggerFactory loggerFactory)
    {
        _store = store;
        var active = store.Current.Active;
        _routes = new InMemoryConfigProvider(active.Routes, active.Clusters);

        var builder = EmbeddedWebServer.CreateBuilder(loggerFactory);
        var services = builder.Services;
        services.AddSingleton(store);
        services.AddSingleton(monitor);
        services.AddSingleton(trafficLog);
        services.AddSingleton(time);
        services.AddSingleton<ProxyPipeline>();
        services.AddSingleton<ServerHealth>();
        services.AddSingleton<IActiveHealthCheckPolicy>(provider => provider.GetRequiredService<ServerHealth>());
        services.AddSingleton<IPassiveHealthCheckPolicy>(provider => provider.GetRequiredService<ServerHealth>());
        services.AddSingleton<IClusterChangeListener, CheckChangedSites>();
        services.AddSingleton<ILoadBalancingPolicy, FirstAvailablePolicy>();
        services.AddSingleton<MatcherPolicy, SiteHostPolicy>();
        services.AddSingleton<IProxyConfigProvider>(_routes);
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = new KeysInMemory());
        services.AddReverseProxy().ConfigureHttpClient((_, handler) => ConfigureClient(handler)).AddTransforms(AddTransforms);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null; // Upload limits are up to the servers behind the proxy.
            kestrel.Limits.MaxRequestLineSize = 16 * 1024;
            kestrel.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
            kestrel.RequestHeaderEncodingSelector = _ => Encoding.Latin1;
            kestrel.ResponseHeaderEncodingSelector = _ => Encoding.Latin1;
            kestrel.Listen(http, listen =>
            {
                listen.Protocols = HttpProtocols.Http1;
                listen.Use(next => connection => AdmitAsync(connection, next, http, monitor, trafficLog, refused, time));
            });
            kestrel.Listen(https, listen =>
            {
                listen.Use(next => connection => AdmitAsync(connection, next, https, monitor, trafficLog, refused, time));
                listen.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = tls => ValueTask.FromResult(ChooseCertificate(tls.ClientHelloInfo, certificates)) });
            });
        });

        _app = builder.Build();
        var pipeline = _app.Services.GetRequiredService<ProxyPipeline>();
        _app.Use(pipeline.RecordAsync);
        _app.Use(pipeline.CheckAddressAsync);
        _app.UseRouting();
        _app.Use(pipeline.FindSiteAsync);
        _app.MapReverseProxy(proxy =>
        {
            proxy.Use(pipeline.CheckRulesAsync);
            proxy.Use(pipeline.TryServersAsync);
            proxy.UseSessionAffinity();
            proxy.UseLoadBalancing();
            proxy.UsePassiveHealthChecks();
        });
    }

    /// <summary>The state of every server of a site, by address.</summary>
    public IReadOnlyDictionary<string, ServerState> ServersOf(string site)
    {
        var health = _app.Services.GetRequiredService<ServerHealth>();
        return _app.Services.GetRequiredService<IProxyStateLookup>().TryGetCluster(site, out var cluster)
            ? cluster.Destinations.ToDictionary(pair => pair.Key, pair => health.StateOf(pair.Value), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ServerState>();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _store.Changed += Apply;
        return _app.StartAsync(cancellationToken);
    }

    /// <summary>Stops taking new connections and gives open requests until the token is cancelled to finish.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _store.Changed -= Apply;
        await _app.StopAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    internal static void ConfigureClient(SocketsHttpHandler handler)
    {
        handler.ConnectTimeout = ConnectTimeout;
        // Look the server's name up again now and then, in case it has moved.
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(10);
    }

    private void Apply(ConfigSnapshot snapshot) => _routes.Update(snapshot.Active.Routes, snapshot.Active.Clusters);

    /// <summary>Drops connections from addresses that are not in the list, before any encryption or HTTP.</summary>
    private Task AdmitAsync(ConnectionContext connection, ConnectionDelegate next, Port port,
        TrafficMonitor monitor, TrafficLog trafficLog, RefusedClients refused, TimeProvider time)
    {
        var client = AddressRange.Normalize((connection.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None);
        if (_store.Current.Active.AllowedClients.Contains(client))
        {
            return next(connection);
        }

        if (refused.Add(client) is > 0 and var attempts)
        {
            trafficLog.Add(monitor.Add(new TrafficRecord
            {
                Time = time.GetLocalNow(),
                Client = client.ToString(),
                Scheme = port.Name.ToLowerInvariant(),
                Result = TrafficResult.Refused,
                Detail = attempts == 1 ? "Not in the list of allowed addresses" : $"Not in the list of allowed addresses ({attempts} attempts)",
            }));
        }

        connection.Abort();
        return Task.CompletedTask;
    }

    private SslServerAuthenticationOptions ChooseCertificate(SslClientHelloInfo hello, CertificateCatalog certificates)
    {
        // Clients that connect by IP address or are very old don't send a name. They get the first site's certificate.
        var host = hello.ServerName.Length > 0
            ? hello.ServerName
            : _store.Current.Config.Sites.SelectMany(site => site.Hosts).FirstOrDefault(name => certificates.Find(name) is not null) ?? "";
        if (certificates.Find(host) is not { } certificate)
        {
            certificates.ReportMissing(host.Length > 0 ? host : "(no name)");
            throw new AuthenticationException($"There is no certificate for \"{host}\".");
        }

        return new SslServerAuthenticationOptions
        {
            ServerCertificateContext = certificate.Context,
            EnabledSslProtocols = SecureProtocols,
        };
    }

    private static void AddTransforms(TransformBuilderContext builder)
    {
        var store = builder.Services.GetRequiredService<ConfigStore>();
        var pipeline = builder.Services.GetRequiredService<ProxyPipeline>();
        var health = builder.Services.GetRequiredService<ServerHealth>();
        var log = builder.Services.GetRequiredService<ILogger<ProxyApp>>();

        // Some frameworks believe these headers over the real path, which would get around the rules.
        builder.AddRequestHeaderRemove("X-Original-URL");
        builder.AddRequestHeaderRemove("X-Rewrite-URL");
        builder.AddRequestHeader(ProxyPipeline.LoopHeader, pipeline.InstanceId, append: false);

        // Copy the visitor's Host header, then drop it again for sites that want the server's own name. Deciding
        // this per request means a changed setting works at once; YARP rebuilds transforms only when a route changes.
        builder.AddOriginalHost(true);
        builder.AddRequestTransform(context =>
        {
            var site = store.Current.Active.FindSite(builder.Route.ClusterId);
            if (site?.SendOriginalHost == false)
            {
                context.ProxyRequest.Headers.Host = null;
            }

            KeepOriginalUrl(context, site?.StripPath == true ? site.Path : "");
            return ValueTask.CompletedTask;
        });

        builder.AddResponseTransform(context =>
        {
            if (context.ProxyResponse is not { StatusCode: HttpStatusCode.Unauthorized } response || !WindowsSignIn.IsRequestedBy(response.Headers))
            {
                return ValueTask.CompletedTask;
            }

            var http = context.HttpContext;
            var note = RequestNote.Of(http);
            if (http.GetReverseProxyFeature().ProxiedDestination is { } server && health.NoteWindowsSignIn(server))
            {
                log.LogWarning(AppEvents.WindowsSignIn, "Site {Site} asks for Windows sign-in (NTLM or Kerberos), which can't pass through the proxy.", note.Site);
            }

            var others = WindowsSignIn.WithoutWindowsSchemes(http.Response.Headers.WWWAuthenticate);
            http.Response.Headers.WWWAuthenticate = others;
            if (others.Count > 0)
            {
                return ValueTask.CompletedTask; // The visitor can still sign in another way, such as with a password.
            }

            context.SuppressResponseBody = true;
            http.Response.Headers.Clear();
            http.Response.StatusCode = StatusCodes.Status502BadGateway;
            note.Result = TrafficResult.ServerError;
            note.Server = http.GetReverseProxyFeature().ProxiedDestination?.DestinationId ?? "";
            note.Detail = "Windows sign-in (NTLM or Kerberos) can't pass through the proxy";
            note.Page = ("Windows sign-in is not supported",
                "This site asks for Windows sign-in (NTLM or Kerberos), which can't pass through this proxy. Please tell the administrator.");
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>
    /// Passes the URL on exactly as the visitor sent it. YARP would rebuild it and turn %2F into %252F,
    /// which IIS rejects. Paths with ".." are left to YARP, which sends the cleaned-up form that the rules have checked.
    /// </summary>
    private static void KeepOriginalUrl(RequestTransformContext context, string prefixToRemove)
    {
        var target = context.HttpContext.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        if (!target.StartsWith('/') || target.Contains('#') || HasDotSegments(target))
        {
            return;
        }

        if (prefixToRemove.Length > 0)
        {
            var end = prefixToRemove.Length;
            if (!target.StartsWith(prefixToRemove, StringComparison.OrdinalIgnoreCase) || (target.Length > end && target[end] is not ('/' or '?')))
            {
                return; // The prefix was written with %-codes, so it can't simply be cut off.
            }

            target = target[end..];
            target = target.StartsWith('/') ? target : "/" + target;
        }

        context.ProxyRequest.RequestUri = new Uri(context.DestinationPrefix.TrimEnd('/') + target,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }

    private static bool HasDotSegments(string target)
    {
        var path = target.Split('?', 2)[0];
        return (path.Contains("/.") || path.Contains('%') || path.Contains('\\'))
            && path.Replace('\\', '/').Split('/').Any(part => Uri.UnescapeDataString(part) is "." or "..");
    }

    /// <summary>
    /// YARP can encrypt sticky-session cookies and creates keys for that at every start. This program uses
    /// the plain kind, so there is no reason to leave keys behind on the disk.
    /// </summary>
    private sealed class KeysInMemory : IXmlRepository
    {
        private readonly List<XElement> _keys = [];

        public IReadOnlyCollection<XElement> GetAllElements() => [.. _keys];

        public void StoreElement(XElement element, string friendlyName) => _keys.Add(element);
    }
}
