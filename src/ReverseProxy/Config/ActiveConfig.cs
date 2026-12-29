using System.Net;
using Microsoft.AspNetCore.Http;
using ReverseProxy.Access;
using ReverseProxy.Proxying;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.SessionAffinity;

namespace ReverseProxy.Config;

/// <summary>
/// A checked config, converted to what the proxy needs for each request.
/// One site becomes one YARP cluster with the site's name, and one route per host name.
/// </summary>
public sealed class ActiveConfig
{
    private readonly Dictionary<string, SiteConfig> _sites;
    private readonly string _revision = Guid.NewGuid().ToString("N");
    private const string RevisionKey = "revision";

    public ActiveConfig(ProxyConfig config)
    {
        AllowedClients = AddressList.Parse(config.AllowedClients);
        Rules = new RuleSet(config.Rules);
        _sites = config.Sites.ToDictionary(site => site.Name, StringComparer.OrdinalIgnoreCase);
        Routes = [.. config.Sites.SelectMany(site => site.Hosts.Select(host => ToRoute(site, host)))];
        Clusters = [.. config.Sites.Select(ToCluster)];
        HttpsPort = config.Listen.HttpsPort;
        LogQueryStrings = config.Log.QueryStrings;
    }

    public AddressList AllowedClients { get; }
    public RuleSet Rules { get; }
    public IReadOnlyList<RouteConfig> Routes { get; }
    public IReadOnlyList<ClusterConfig> Clusters { get; }
    public int? HttpsPort { get; }
    public bool LogQueryStrings { get; }

    public SiteConfig? FindSite(string? name) => name is null ? null : _sites.GetValueOrDefault(name);

    /// <summary>The site a URL belongs to. The web server's own routing decides for real traffic; this is for the access test.</summary>
    public SiteConfig? MatchSite(string host, string path) =>
        (from site in _sites.Values
         from pattern in site.Hosts.Select(text => new HostPattern(text))
         where pattern.Matches(host) && new PathPattern(site.Path).Matches(path)
         orderby pattern.Order, site.Path.Length descending
         select site).FirstOrDefault();

    // The route table and the store are published separately. Never combine an old route with new policies.
    internal bool Owns(RouteConfig route) => route.Metadata?.GetValueOrDefault(RevisionKey) == _revision;

    internal SiteConfig? SiteFor(string name, RequestPath path) =>
        FindSite(name) is { } site && new PathPattern(site.Path).Matches(path.Lenient) ? site : null;

    /// <summary>Apply the same path boundary and destination checks as the live proxy, without sending traffic.</summary>
    internal (bool Allowed, string Message) PreviewAccess(IPAddress client, Uri url)
    {
        client = AddressRange.Normalize(client);
        if (!AllowedClients.Contains(client))
        {
            return (false, $"{client} is not in the list of allowed addresses, so it can't connect at all.");
        }

        var path = RequestPath.From(PathString.FromUriComponent(url.AbsolutePath).Value ?? "/", url.AbsolutePath);
        var match = MatchSite(url.Host, path.Literal);
        if (match is null || SiteFor(match.Name, path) is not { } site)
        {
            return (false, $"No site is set up for {url.Host}{url.AbsolutePath}.");
        }

        var servers = site.Servers.Where(server => server.Enabled).Select(server => server.Address).ToArray();
        if (servers.Length == 0)
        {
            return (false, $"All servers of the site \"{site.Name}\" are switched off.");
        }

        var (result, allowed) = Rules.CheckServers(client, site.Name, path, servers, static address => address);
        if (!result.Allowed)
        {
            return (false, $"The rule \"{result.Rule}\" blocks it.");
        }

        var by = result.Rule is { } rule ? $"The rule \"{rule}\" allows it" : "No rule blocks it";
        var which = allowed.Count == servers.Length ? "" : $", but only on {string.Join(" and ", allowed)}";
        return (true, $"{by}{which}. It goes to the site \"{site.Name}\".");
    }

    private RouteConfig ToRoute(SiteConfig site, string host) => new()
    {
        RouteId = $"{site.Name} {host}",
        ClusterId = site.Name,
        // The best host name wins before paths are compared. Without this, "*" with the
        // path /api would beat app.example.com with the path /.
        Order = new HostPattern(host).Order,
        Match = new RouteMatch { Path = site.Path == "/" ? "/{**rest}" : site.Path + "/{**rest}" },
        Metadata = new Dictionary<string, string> { [SiteHostPolicy.HostKey] = host, [RevisionKey] = _revision },
        Transforms = site.StripPath ? [new Dictionary<string, string> { ["PathRemovePrefix"] = site.Path }] : null,
    };

    private static ClusterConfig ToCluster(SiteConfig site) => new()
    {
        ClusterId = site.Name,
        LoadBalancingPolicy = site.LoadBalancing switch
        {
            LoadBalancing.LeastBusy => LoadBalancingPolicies.LeastRequests,
            LoadBalancing.FirstAvailable => FirstAvailablePolicy.PolicyName,
            _ => LoadBalancingPolicies.RoundRobin,
        },
        SessionAffinity = !site.StickySessions ? null : new SessionAffinityConfig
        {
            Enabled = true,
            Policy = SessionAffinityConstants.Policies.HashCookie,
            FailurePolicy = SessionAffinityConstants.FailurePolicies.Redistribute,
            AffinityKeyName = CookieName(site.Name),
        },
        HealthCheck = new HealthCheckConfig
        {
            // If every server looks down, try them anyway: a wrong check page must not take a working site offline.
            AvailableDestinationsPolicy = HealthCheckConstants.AvailableDestinations.HealthyOrPanic,
            Active = new ActiveHealthCheckConfig
            {
                Enabled = site.HealthCheck.Enabled,
                Interval = TimeSpan.FromSeconds(site.HealthCheck.IntervalSeconds),
                Timeout = TimeSpan.FromSeconds(Math.Min(5, site.HealthCheck.IntervalSeconds)),
                Policy = ServerHealth.PolicyName,
                Path = site.HealthCheck.Path.Split('?', 2)[0],
                Query = site.HealthCheck.Path.Split('?', 2) is [_, var query] ? "?" + query : null,
            },
            Passive = new PassiveHealthCheckConfig { Enabled = true, Policy = ServerHealth.PolicyName },
        },
        HttpClient = new HttpClientConfig
        {
            DangerousAcceptAnyServerCertificate = site.AcceptAnyCertificate,
            // Latin-1 maps every byte to one character and back, so unusual header bytes
            // (file names with accents, for example) pass through unchanged.
            RequestHeaderEncoding = "latin1",
            ResponseHeaderEncoding = "latin1",
        },
        HttpRequest = new ForwarderRequestConfig
        {
            ActivityTimeout = TimeSpan.FromSeconds(site.TimeoutSeconds),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        },
        Destinations = site.Servers.Where(server => server.Enabled).Select((server, i) => (server, i)).ToDictionary(
            item => item.server.Address,
            item => new DestinationConfig
            {
                Address = item.server.Address,
                // Health checks ask for the site's own name, as visitors do. IIS needs it to pick the right site.
                Host = site.SendOriginalHost && !site.Hosts[0].StartsWith('*') ? site.Hosts[0] : null,
                Metadata = new Dictionary<string, string> { [FirstAvailablePolicy.PositionKey] = item.i.ToString() },
            },
            StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>Each site needs its own cookie, because a browser sends cookies to every site on the same host name.</summary>
    private static string CookieName(string site) =>
        "ProxyServer." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(site)))[..8];
}
