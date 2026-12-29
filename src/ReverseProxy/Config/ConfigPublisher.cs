using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReverseProxy.Hosting;

namespace ReverseProxy.Config;

/// <summary>Commits enqueue under the store lock. Only one caller delivers them, outside that lock.</summary>
internal sealed class ConfigPublisher(ILogger log)
{
    private readonly Queue<(ConfigSnapshot Before, ConfigSnapshot After, string Where)> _queue = new();
    private readonly Lock _gate = new();
    private bool _delivering;

    public event Action<ConfigSnapshot>? Changed;

    public void Enqueue(ConfigSnapshot before, ConfigSnapshot after, string where)
    {
        lock (_gate)
        {
            _queue.Enqueue((before, after, where));
        }
    }

    public void Deliver()
    {
        lock (_gate)
        {
            if (_delivering)
            {
                return;
            }

            _delivering = true;
        }

        while (true)
        {
            (ConfigSnapshot Before, ConfigSnapshot After, string Where) next;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out next))
                {
                    _delivering = false;
                    return;
                }
            }

            log.LogInformation(AppEvents.ConfigChanged, "Settings changed {Where}: {Changes}.", next.Where, Describe(next.Before.Config, next.After.Config));
            foreach (var handle in Delegate.EnumerateInvocationList(Changed))
            {
                try
                {
                    handle(next.After);
                }
                catch (Exception ex)
                {
                    // A failing consumer must not stop other consumers or future reloads.
                    log.LogError(ex, "A component could not apply settings {Version}.", next.After.Version);
                }
            }
        }
    }

    /// <summary>A short summary for the event log, such as: site "Intranet" changed, rule "Block admin" added.</summary>
    private static string Describe(ProxyConfig before, ProxyConfig after)
    {
        var changes = new List<string>();
        Compare("site", before.Sites, after.Sites, site => site.Name);
        Compare("rule", before.Rules, after.Rules, rule => rule.Name);
        if (!SameJson(before.AllowedClients, after.AllowedClients))
        {
            var added = after.AllowedClients.Except(before.AllowedClients).Select(entry => $"+{entry}");
            var removed = before.AllowedClients.Except(after.AllowedClients).Select(entry => $"-{entry}");
            changes.Add($"allowed addresses {string.Join(" ", added.Concat(removed))}".TrimEnd());
        }

        if (before.Listen != after.Listen)
        {
            changes.Add("ports");
        }

        if (before.Log != after.Log)
        {
            changes.Add("logging");
        }

        return changes.Count > 0 ? string.Join(", ", changes) : "order only";

        void Compare<T>(string kind, IReadOnlyList<T> old, IReadOnlyList<T> now, Func<T, string> name)
        {
            foreach (var item in now)
            {
                var match = old.FirstOrDefault(other => name(other) == name(item));
                if (match is null)
                {
                    changes.Add($"{kind} \"{name(item)}\" added");
                }
                else if (!SameJson(match, item))
                {
                    changes.Add($"{kind} \"{name(item)}\" changed");
                }
            }

            changes.AddRange(old.Where(item => now.All(other => name(other) != name(item))).Select(item => $"{kind} \"{name(item)}\" removed"));
        }

        static bool SameJson<T>(T a, T b) => JsonSerializer.Serialize(a, ConfigJson.Options) == JsonSerializer.Serialize(b, ConfigJson.Options);
    }
}
