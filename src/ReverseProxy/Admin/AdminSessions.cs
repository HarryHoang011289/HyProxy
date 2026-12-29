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
    private const int FailuresAllowed = 5;

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _oneAtATime = new(1);
    private int _failures;
    private DateTimeOffset _lockedUntil;

    public async Task<SignIn> SignInAsync(string attempt)
    {
        // One at a time, so parallel guesses can't slip past the limit.
        await _oneAtATime.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            if (now < _lockedUntil)
            {
                return new SignIn(null, _lockedUntil - now);
            }

            // Hashing takes a noticeable moment on purpose; keep it off the request threads.
            if (!await Task.Run(() => password.Verify(attempt)))
            {
                if (++_failures >= FailuresAllowed)
                {
                    _failures = 0;
                    _lockedUntil = now + LockTime;
                    return new SignIn(null, LockTime);
                }

                return new SignIn(null, null);
            }

            _failures = 0;
            return new SignIn(Start(), null);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Opens a session without asking for the password, right after it was changed.</summary>
    public string Start()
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
        _sessions[IdOf(key)] = new Session { Started = now, LastUsed = now, PasswordStamp = password.Stamp };
        return key;
    }

    public bool IsValid(string key)
    {
        var now = time.GetUtcNow();
        if (!_sessions.TryGetValue(IdOf(key), out var session) || IsOver(session, now) || session.PasswordStamp != password.Stamp)
        {
            return false;
        }

        session.LastUsed = now;
        return true;
    }

    public void End(string key) => _sessions.TryRemove(IdOf(key), out _);

    private static bool IsOver(Session session, DateTimeOffset now) =>
        now - session.LastUsed > IdleLimit || now - session.Started > TotalLimit;

    // Looking sessions up by hash means the lookup time says nothing about the key.
    private static string IdOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed class Session
    {
        public DateTimeOffset Started, LastUsed;
        public string? PasswordStamp;
    }
}

/// <param name="Key">The new session, or null if the password was wrong.</param>
/// <param name="Wait">Set after too many wrong passwords: how long until the next try.</param>
public sealed record SignIn(string? Key, TimeSpan? Wait);
