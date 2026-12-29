using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ReverseProxy.Admin;

/// <summary>
/// Who is signed in to the admin page. The browser keeps the session key itself and sends it with each request
/// in a header. A cookie would also go to every other website on "localhost", whatever its port.
/// </summary>
public sealed class AdminSessions(AdminPassword password, TimeProvider time)
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan TotalLimit = TimeSpan.FromHours(12);
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ForgetFailuresAfter = TimeSpan.FromMinutes(15);
    private const int FailuresAllowed = 5;
    private const int ChecksPerMinute = 30;

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _oneAtATime = new(1);
    private readonly Queue<DateTimeOffset> _checks = new();
    private readonly Dictionary<string, (int Count, DateTimeOffset Expires)> _failures = new();

    internal AdminAccounts Accounts { get; } = new(password);

    public async Task<SignIn> SignInAsync(string attempt, string name = AdminAccounts.Owner)
    {
        name = AdminAccounts.Normalize(name);
        var (stamp, wait) = await CheckAsync(name, attempt);
        return new SignIn(stamp is null ? null : Start(name, stamp), wait);
    }

    internal async Task<(string? Stamp, TimeSpan? Wait)> CheckAsync(string name, string attempt)
    {
        // One at a time, so parallel guesses can't slip past the limit.
        await _oneAtATime.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            // Bound expensive checks across all names, including invented ones. Already locked
            // accounts need no password check and cannot consume the remaining budget.
            while (_checks.TryPeek(out var expires) && expires <= now)
            {
                _checks.Dequeue();
            }

            // Expiry plus the global budget bounds this table even for unknown accounts.
            // Keep only a hash here: a mistyped user name could itself be a password.
            foreach (var (id, failure) in _failures)
            {
                if (failure.Expires <= now)
                {
                    _failures.Remove(id);
                }
            }

            var account = IdOf(name);
            var previous = _failures.GetValueOrDefault(account);
            if (previous.Count >= FailuresAllowed)
            {
                return (null, previous.Expires - now);
            }

            if (_checks.Count >= ChecksPerMinute)
            {
                return (null, _checks.Peek() - now);
            }

            _checks.Enqueue(now.AddMinutes(1));
            // Use the owner's hash for an unknown name so a failed check still costs the same work.
            // Start a session only for the exact stored credential that was checked.
            var stored = Accounts.Find(name);
            var check = stored ?? Accounts.Find(AdminAccounts.Owner);
            if (check is null || !await Task.Run(() => AdminPassword.Verify(attempt, check)) || stored is null)
            {
                var count = previous.Count + 1;
                var locked = count >= FailuresAllowed;
                _failures[account] = (count, now + (locked ? LockTime : ForgetFailuresAfter));
                return (null, locked ? LockTime : null);
            }

            _failures.Remove(account);
            return (stored.Hash, null);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public string Start() => Start(AdminAccounts.Owner, Accounts.Find(AdminAccounts.Owner)?.Hash ?? throw new InvalidOperationException("No password set."));

    internal string Start(string name, string stamp)
    {
        var now = time.GetUtcNow();
        foreach (var (id, session) in _sessions)
        {
            if (IsOver(session, now))
            {
                _sessions.TryRemove(id, out _);
            }
        }

        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _sessions[IdOf(key)] = new Session(name, stamp, now);
        return key;
    }

    public bool IsValid(string key) => NameOf(key, renew: true) is not null;

    internal string? NameOf(string key, bool renew)
    {
        var now = time.GetUtcNow();
        if (!_sessions.TryGetValue(IdOf(key), out var session) || IsOver(session, now)
            || session.PasswordStamp != Accounts.Find(session.Name)?.Hash)
        {
            return null;
        }

        if (renew)
        {
            Interlocked.Exchange(ref session.LastUsed, now.UtcTicks);
        }

        return session.Name;
    }

    public void End(string key) => _sessions.TryRemove(IdOf(key), out _);

    private static bool IsOver(Session session, DateTimeOffset now) =>
        now.UtcTicks - Interlocked.Read(ref session.LastUsed) >= IdleLimit.Ticks || now - session.Started >= TotalLimit;

    // Looking sessions up by hash means the lookup time says nothing about the key.
    private static string IdOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed class Session(string name, string stamp, DateTimeOffset started)
    {
        public string Name { get; } = name;
        public string PasswordStamp { get; } = stamp;
        public DateTimeOffset Started { get; } = started;
        public long LastUsed = started.UtcTicks;
    }
}

/// <param name="Key">The new session, or null if the password was wrong.</param>
/// <param name="Wait">Set after too many wrong passwords: how long until the next try.</param>
public sealed record SignIn(string? Key, TimeSpan? Wait);
