using System.Net;
using ReverseProxy.Config;

namespace ReverseProxy.Proxying;

/// <summary>One fixed UTC minute per site and client. A retry to a different server consumes no additional quota.</summary>
internal sealed class RequestLimit(TimeProvider time)
{
    // Bound memory on a busy public site. New partitions wait for the next minute if the table fills up.
    private const int Capacity = 100_000;
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Site, IPAddress Client), int> _counts = [];
    private long _minute;

    public bool Admit(SiteConfig site, IPAddress client, out int retryAfter)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var minute = now / 60;
            if (_minute != minute)
            {
                _minute = minute;
                _counts.Clear();
            }

            var key = (site.Name, client);
            var used = _counts.GetValueOrDefault(key);
            if (used >= site.RequestsPerMinute || (used == 0 && _counts.Count >= Capacity))
            {
                retryAfter = (int)(60 - now % 60);
                return false;
            }

            _counts[key] = used + 1;
            retryAfter = 0;
            return true;
        }
    }
}
