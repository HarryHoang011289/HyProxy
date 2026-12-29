namespace ReverseProxy.Config;

/// <summary>Non-access settings shown alongside the access review. Never serialize header values.</summary>
internal static class SettingsComparison
{
    public static IReadOnlyList<AccessChange> Describe(ProxyConfig before, ProxyConfig after)
    {
        var changes = new List<AccessChange>();
        void Compare(string name, object? previous, object? next)
        {
            static string Show(object? value) => value switch
            {
                null => "Site absent",
                bool on => on ? "On" : "Off",
                _ => value.ToString() ?? "",
            };
            if (!Equals(previous, next))
            {
                changes.Add(new(name, Show(previous), Show(next)));
            }
        }

        Compare("Listen address", before.Listen.Address, after.Listen.Address);
        Compare("HTTP port", before.Listen.HttpPort?.ToString() ?? "Off", after.Listen.HttpPort?.ToString() ?? "Off");
        Compare("HTTPS port", before.Listen.HttpsPort?.ToString() ?? "Off", after.Listen.HttpsPort?.ToString() ?? "Off");
        Compare("Admin port", before.Listen.AdminPort, after.Listen.AdminPort);
        Compare("Traffic logging", before.Log.Enabled, after.Log.Enabled);
        Compare("Log query names", before.Log.QueryStrings, after.Log.QueryStrings);
        Compare("Days to keep logs", before.Log.KeepDays, after.Log.KeepDays);
        Compare("Maximum log size (MB)", before.Log.MaxTotalMegabytes, after.Log.MaxTotalMegabytes);

        var oldSites = before.Sites.ToDictionary(site => site.Name, StringComparer.OrdinalIgnoreCase);
        var newSites = after.Sites.ToDictionary(site => site.Name, StringComparer.OrdinalIgnoreCase);
        Compare("Sites in order", string.Join(", ", oldSites.Keys), string.Join(", ", newSites.Keys));
        foreach (var name in oldSites.Keys.Union(newSites.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var old = oldSites.GetValueOrDefault(name);
            var site = newSites.GetValueOrDefault(name);
            var prefix = name + " · ";
            Compare(prefix + "Remove path prefix", old?.StripPath, site?.StripPath);
            Compare(prefix + "Redirect to HTTPS", old?.RedirectToHttps, site?.RedirectToHttps);
            Compare(prefix + "Load balancing", old?.LoadBalancing, site?.LoadBalancing);
            Compare(prefix + "Sticky sessions", old?.StickySessions, site?.StickySessions);
            Compare(prefix + "Send original host", old?.SendOriginalHost, site?.SendOriginalHost);
            Compare(prefix + "Legacy certificate flag (ignored)", old?.AcceptAnyCertificate, site?.AcceptAnyCertificate);
            Compare(prefix + "Timeout (seconds)", old?.TimeoutSeconds, site?.TimeoutSeconds);
            Compare(prefix + "Requests per minute", old?.RequestsPerMinute, site?.RequestsPerMinute);
            Compare(prefix + "Health checks", old?.HealthCheck.Enabled, site?.HealthCheck.Enabled);
            if (old?.HealthCheck.Path != site?.HealthCheck.Path)
            {
                static string Probe(string? path, string label)
                {
                    var query = path?.IndexOf('?') ?? -1;
                    return query >= 0 ? path![..query] + $" ({label} query hidden)" : path ?? "Site absent";
                }

                Compare(prefix + "Probe path", Probe(old?.HealthCheck.Path, "current"), Probe(site?.HealthCheck.Path, "proposed"));
            }

            Compare(prefix + "Probe interval (seconds)", old?.HealthCheck.IntervalSeconds, site?.HealthCheck.IntervalSeconds);
            Compare(prefix + "Require successful probe", old?.HealthCheck.RequireSuccess, site?.HealthCheck.RequireSuccess);
            if (old?.Servers.Any(server => !server.Enabled) == true || site?.Servers.Any(server => !server.Enabled) == true)
            {
                static string Servers(SiteConfig? item) => string.Join(", ", (item?.Servers ?? [])
                    .Select(server => server.Address + (server.Enabled ? "" : " (off)")));
                Compare(prefix + "Servers in order", Servers(old), Servers(site));
            }

            Headers(prefix + "Request header", old?.RequestHeaders, site?.RequestHeaders);
            Headers(prefix + "Response header", old?.ResponseHeaders, site?.ResponseHeaders);
        }

        return changes;

        void Headers(string label, IReadOnlyDictionary<string, string>? previous, IReadOnlyDictionary<string, string>? next)
        {
            foreach (var header in (previous?.Keys ?? []).Union(next?.Keys ?? [], StringComparer.Ordinal))
            {
                var old = previous?.GetValueOrDefault(header);
                var value = next?.GetValueOrDefault(header);
                if (old != value)
                {
                    changes.Add(new($"{label} {header}", old is null ? "Absent" : "Set · hidden",
                        value is null ? "Removed" : old is null ? "Added · hidden" : "Changed · hidden"));
                }
            }
        }
    }
}
