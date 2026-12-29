using System.Net;
using ReverseProxy.Access;

namespace ReverseProxy.Traffic;

/// <summary>
/// Remembers who was turned away because of the address list. The admin page shows them, so an address that
/// was forgotten can be added. The log gets one line per address and minute, or a flood could fill the disk.
/// </summary>
public sealed class RefusedClients(TimeProvider time)
{
    private const int MaxAddresses = 500;
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, Entry> _entries = [];

    /// <returns>How many attempts to log now, or 0 when this address was logged less than a minute ago.</returns>
    public int Add(IPAddress client) => Add(client, out _);

    internal int Add(IPAddress client, out string? country)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_entries.TryGetValue(client, out var entry))
            {
                if (_entries.Count >= MaxAddresses)
                {
                    _entries.Remove(_entries.MinBy(pair => pair.Value.Last).Key);
                }

                _entries[client] = entry = new Entry { Country = CountryDatabase.Find(client) };
            }

            country = entry.Country;
            entry.Count++;
            entry.NotLogged++;
            entry.Last = now;
            if (now - entry.Logged < LogInterval)
            {
                return 0;
            }

            var attempts = entry.NotLogged;
            entry.NotLogged = 0;
            entry.Logged = now;
            return attempts;
        }
    }

    /// <summary>The latest addresses first, leaving out those that have been allowed since.</summary>
    public IReadOnlyList<RefusedClient> Latest(Func<IPAddress, bool> isAllowedNow, int limit)
    {
        lock (_lock)
        {
            return [.. _entries.Where(pair => !isAllowedNow(pair.Key))
                .OrderByDescending(pair => pair.Value.Last)
                .Take(limit)
                .Select(pair => new RefusedClient(pair.Key.ToString(), pair.Value.Count, pair.Value.Last))];
        }
    }

    private sealed class Entry
    {
        public string? Country { get; init; }
        public int Count, NotLogged;
        public DateTimeOffset Last, Logged = DateTimeOffset.MinValue;
    }
}

public sealed record RefusedClient(string Address, int Attempts, DateTimeOffset Last);
