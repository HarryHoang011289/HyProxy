using System.Globalization;
using System.Net;
using ReverseProxy.Access;

namespace ReverseProxy.Config;

/// <param name="Field">Where the problem is, for example "sites[0].hosts[1]". The admin page marks that field.</param>
/// <param name="Message">What to change, in plain words.</param>
public sealed record ConfigProblem(string Field, string Message);

/// <summary>
/// Tidies a config (spaces, upper case, missing http://) and finds everything that is wrong with it.
/// A config with problems is never put to use.
/// </summary>
public sealed class ConfigCheck
{
    private const string PathCharacters = "-._~!$&'()+,;=:@/";
    private readonly List<ConfigProblem> _problems = [];

    private ConfigCheck()
    {
    }

    public static (ProxyConfig Config, IReadOnlyList<ConfigProblem> Problems) Run(ProxyConfig config)
    {
        var check = new ConfigCheck();
        var tidy = check.Check(config);
        return (tidy, check._problems);
    }

    private void Problem(string field, string message) => _problems.Add(new ConfigProblem(field, message));

    private ProxyConfig Check(ProxyConfig config)
    {
        var listen = CheckListen(config.Listen);
        var sites = config.Sites.Select((site, i) => CheckSite(site ?? new SiteConfig(), $"sites[{i}]", listen)).ToList();
        FindDuplicateSites(sites);

        return config with
        {
            Listen = listen,
            AllowedClients = CheckAddresses(config.AllowedClients, "allowedClients"),
            Sites = sites,
            Rules = [.. config.Rules.Select((rule, i) => CheckRule(rule ?? new RuleConfig(), $"rules[{i}]", sites))],
            Log = CheckLog(config.Log),
        };
    }

    private ListenSettings CheckListen(ListenSettings listen)
    {
        var address = listen.Address.Trim();
        // IPAddress alone also takes "1" for 0.0.0.1, and AddressRange alone also takes whole ranges.
        if (address != "*" && !(IPAddress.TryParse(address, out _) && AddressRange.TryParse(address, out var single, out _) && single.Text == address))
        {
            Problem("listen.address", "Enter one of this server's IP addresses, or * for all of them.");
        }

        listen = listen with
        {
            Address = address,
            HttpPort = listen.HttpPort is 0 ? null : listen.HttpPort,
            HttpsPort = listen.HttpsPort is 0 ? null : listen.HttpsPort,
        };

        CheckPort(listen.HttpPort, "listen.httpPort");
        CheckPort(listen.HttpsPort, "listen.httpsPort");
        CheckPort(listen.AdminPort, "listen.adminPort");

        if (listen.HttpPort is null && listen.HttpsPort is null)
        {
            Problem("listen.httpPort", "Turn on HTTP, HTTPS or both. Without either, the proxy can't receive any traffic.");
        }

        if (listen.HttpPort is not null && listen.HttpPort == listen.HttpsPort)
        {
            Problem("listen.httpsPort", "HTTP and HTTPS need different ports.");
        }

        if (listen.AdminPort == listen.HttpPort || listen.AdminPort == listen.HttpsPort)
        {
            Problem(listen.AdminPort == listen.HttpPort ? "listen.httpPort" : "listen.httpsPort",
                $"Port {listen.AdminPort} is used by the admin page. Choose another one.");
        }

        return listen;
    }

    private void CheckPort(int? port, string field)
    {
        if (port is < 1 or > 65535)
        {
            Problem(field, "A port is a number from 1 to 65535.");
        }
    }

    private IReadOnlyList<string> CheckAddresses(IReadOnlyList<string> entries, string field)
    {
        var tidy = new List<string>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (AddressRange.TryParse(entries[i], out var range, out var error))
            {
                tidy.Add(range.Text);
            }
            else
            {
                Problem($"{field}[{i}]", error);
                tidy.Add(entries[i] ?? "");
            }
        }

        return [.. tidy.Distinct()];
    }

    private SiteConfig CheckSite(SiteConfig site, string field, ListenSettings listen)
    {
        var name = site.Name.Trim();
        if (name.Length is 0 or > 60)
        {
            Problem($"{field}.name", "Give the site a name of up to 60 characters.");
        }

        if (site.Hosts.Count == 0)
        {
            Problem($"{field}.hosts", "Enter at least one host name, such as intranet.example.com.");
        }

        if (site.Servers.Count == 0)
        {
            Problem($"{field}.servers", "Add at least one server to send requests to.");
        }

        if (site.TimeoutSeconds is < 1 or > 86400)
        {
            Problem($"{field}.timeoutSeconds", "The timeout must be from 1 to 86400 seconds (24 hours).");
        }

        if (site.RedirectToHttps && listen.HttpsPort is null)
        {
            Problem($"{field}.redirectToHttps", "HTTPS is turned off in the settings, so visitors can't be redirected to it.");
        }

        var path = CheckSitePath(site.Path, $"{field}.path");
        var servers = site.Servers.Select((server, i) =>
            CheckServer(server ?? new ServerConfig(), $"{field}.servers[{i}]", listen)).ToList();
        foreach (var (server, i) in servers.Select((server, i) => (server, i)))
        {
            if (servers.Take(i).Any(earlier => Same(earlier.Address, server.Address)))
            {
                Problem($"{field}.servers[{i}].address", "This server is already in the list.");
            }
        }

        return site with
        {
            Name = name,
            Hosts = [.. site.Hosts.Select((host, i) => CheckHost(host, $"{field}.hosts[{i}]")).Distinct()],
            Path = path,
            StripPath = site.StripPath && path != "/",
            Servers = servers,
            HealthCheck = CheckHealth(site.HealthCheck, $"{field}.healthCheck"),
        };
    }

    private string CheckHost(string? host, string field)
    {
        host = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (host == "*")
        {
            return host;
        }

        if (host.Contains("://") || host.Contains('/') || host.Contains(':'))
        {
            Problem(field, $"Enter only the host name, without http://, a port or a path: {SuggestHost(host)}");
            return host;
        }

        var wildcard = host.StartsWith("*.", StringComparison.Ordinal);
        var name = wildcard ? host[2..] : host;
        try
        {
            // Names with accents travel over the network in their "xn--" form.
            name = new IdnMapping().GetAscii(name);
        }
        catch (ArgumentException)
        {
            name = "";
        }

        var valid = name.Length is > 0 and <= 253 && name.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        if (!valid)
        {
            Problem(field, $"\"{host}\" is not a host name. Use a name such as intranet.example.com, *.example.com, or * for any name.");
            return host;
        }

        return wildcard ? "*." + name : name;
    }

    private static string SuggestHost(string text)
    {
        var name = text[(text.IndexOf("://", StringComparison.Ordinal) is >= 0 and var i ? i + 3 : 0)..];
        return name.Split('/', ':')[0];
    }

    private string CheckSitePath(string path, string field)
    {
        path = "/" + path.Trim().Trim('/');
        if (path.Contains("//") || path.Split('/').Any(part => part is "." or "..")
            || !path.All(c => char.IsLetterOrDigit(c) || PathCharacters.Contains(c)))
        {
            Problem(field, "Enter a path such as / or /app. Spaces, *, ?, % and \\ are not allowed.");
        }

        return path;
    }

    private ServerConfig CheckServer(ServerConfig server, string field, ListenSettings listen)
    {
        var text = server.Address.Trim();
        if (text.Length > 0 && !text.Contains("://"))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            Problem($"{field}.address", "Enter the server's address, such as http://10.0.0.11:8080 or https://app01.example.com.");
            return server with { Address = text };
        }

        var local = uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));
        if (local && uri.Port == listen.AdminPort)
        {
            Problem($"{field}.address", "This is the proxy's own admin page. Publishing it would open it to the network.");
        }
        else if (local && ListensOnLoopback(listen) && (uri.Port == listen.HttpPort || uri.Port == listen.HttpsPort))
        {
            Problem($"{field}.address", $"The proxy itself listens on port {uri.Port} here, so requests would go round in circles.");
        }

        return server with { Address = uri.GetLeftPart(UriPartial.Path).TrimEnd('/') };
    }

    private static bool ListensOnLoopback(ListenSettings listen) =>
        listen.Address == "*" || (IPAddress.TryParse(listen.Address, out var address) && IPAddress.IsLoopback(address));

    private HealthCheckSettings CheckHealth(HealthCheckSettings health, string field)
    {
        var path = "/" + health.Path.Trim().TrimStart('/');
        if (!Uri.TryCreate("http://server" + path, UriKind.Absolute, out var uri) || uri.Fragment.Length > 0 || path.Contains(' '))
        {
            Problem($"{field}.path", "Enter the page to check, such as / or /health.");
        }

        if (health.IntervalSeconds is < 2 or > 3600)
        {
            Problem($"{field}.intervalSeconds", "Check every 2 to 3600 seconds.");
        }

        return health with { Path = path };
    }

    private void FindDuplicateSites(List<SiteConfig> sites)
    {
        for (var i = 0; i < sites.Count; i++)
        {
            foreach (var earlier in sites.Take(i))
            {
                if (sites[i].Name.Length > 0 && Same(earlier.Name, sites[i].Name))
                {
                    Problem($"sites[{i}].name", $"Another site is already called \"{earlier.Name}\".");
                }

                var shared = earlier.Hosts.Intersect(sites[i].Hosts).FirstOrDefault();
                if (shared is not null && Same(earlier.Path, sites[i].Path))
                {
                    Problem($"sites[{i}].hosts", $"\"{earlier.Name}\" already uses {shared} with the path {earlier.Path}. Change the host name or the path.");
                }
            }
        }
    }

    private RuleConfig CheckRule(RuleConfig rule, string field, List<SiteConfig> sites)
    {
        var name = rule.Name.Trim();
        if (name.Length is 0 or > 60)
        {
            Problem($"{field}.name", "Give the rule a name of up to 60 characters. It appears in the traffic log.");
        }

        var ruleSites = rule.Sites.Select(site => site?.Trim() ?? "").ToList();
        for (var i = 0; i < ruleSites.Count; i++)
        {
            if (!sites.Any(site => Same(site.Name, ruleSites[i])))
            {
                Problem($"{field}.sites[{i}]", $"The rule \"{name}\" refers to the site \"{ruleSites[i]}\", which doesn't exist.");
            }
        }

        // Compare addresses in their tidy form, so "10.0.0.11:8080" finds "http://10.0.0.11:8080".
        var ruleServers = rule.Servers.Select(server => TidyAddress(server ?? "")).ToList();
        for (var i = 0; i < ruleServers.Count; i++)
        {
            if (!sites.SelectMany(site => site.Servers).Any(server => Same(server.Address, ruleServers[i])))
            {
                Problem($"{field}.servers[{i}]", $"The rule \"{name}\" refers to the server {ruleServers[i]}, which no site uses.");
            }
        }

        var paths = rule.Paths.Select(path => path?.Trim() ?? "").ToList();
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (!(path.StartsWith('/') || path.StartsWith('*')) || path.Contains("//")
                || !path.All(c => char.IsLetterOrDigit(c) || c is '*' or ' ' || PathCharacters.Contains(c)))
            {
                Problem($"{field}.paths[{i}]", $"\"{path}\" is not a path. Use /admin for that folder and everything in it, or * as a wildcard, as in *.bak.");
            }
        }

        return rule with
        {
            Name = name,
            Clients = CheckAddresses(rule.Clients, $"{field}.clients"),
            Sites = ruleSites,
            Paths = paths,
            Servers = ruleServers,
        };
    }

    private static string TidyAddress(string address)
    {
        address = address.Trim();
        var full = address.Contains("://") ? address : "http://" + address;
        return Uri.TryCreate(full, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : address;
    }

    private LogSettings CheckLog(LogSettings log)
    {
        if (log.KeepDays is < 1 or > 3650)
        {
            Problem("log.keepDays", "Keep logs for 1 to 3650 days.");
        }

        if (log.MaxTotalMegabytes is < 10 or > 1_000_000)
        {
            Problem("log.maxTotalMegabytes", "The limit must be from 10 to 1000000 MB.");
        }

        return log;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
