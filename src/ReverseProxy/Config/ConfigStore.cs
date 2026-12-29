using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReverseProxy.Hosting;

namespace ReverseProxy.Config;

/// <param name="Version">Identifies this exact content, so two people editing at once can't overwrite each other.</param>
public sealed record ConfigSnapshot(ProxyConfig Config, string Version, ActiveConfig Active);

/// <summary>
/// Owns config.json. Changes made in the file by hand are picked up within a few seconds.
/// If the file is damaged, the proxy keeps running with the last settings that worked.
/// </summary>
public sealed class ConfigStore : IDisposable
{
    private const int BackupsToKeep = 20;
    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(2);

    private readonly AppPaths _paths;
    private readonly ILogger _log;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private (DateTime Time, long Size) _seen;
    private volatile ConfigSnapshot _current;

    public ConfigStore(AppPaths paths, ILogger<ConfigStore> log)
    {
        _paths = paths;
        _log = log;
        Directory.CreateDirectory(paths.Data);
        if (!File.Exists(paths.Config))
        {
            WriteSafely(paths.Config, ConfigJson.Write(new ProxyConfig()));
        }

        var stamp = Stamp();
        if (TryLoad(paths.Config, out var snapshot, out var error))
        {
            _seen = stamp;
            _current = snapshot;
            RememberAsGood(snapshot);
        }
        else
        {
            FileError = error;
            var haveLastGood = TryLoad(paths.LastGoodConfig, out var lastGood, out _);
            _current = haveLastGood ? lastGood : Snapshot(new ProxyConfig());
            _log.LogError(AppEvents.ConfigInvalid, "{File} can't be used: {Problem} Running with {Fallback}.", paths.Config, error,
                haveLastGood ? "the last settings that worked" : "empty settings");
        }
    }

    public ConfigSnapshot Current => _current;

    /// <summary>Why the file on disk is not in use, or null when it is.</summary>
    public string? FileError { get; private set; }

    /// <summary>Raised after <see cref="Current"/> has changed.</summary>
    public event Action<ConfigSnapshot>? Changed;

    /// <summary>Checks, saves and applies a new config. Nothing changes if there are problems.</summary>
    /// <param name="basedOn">The version the edit started from.</param>
    public SaveResult Save(ProxyConfig config, string basedOn)
    {
        ConfigSnapshot before, after;
        lock (_lock)
        {
            before = _current;
            if (basedOn != before.Version)
            {
                return new SaveResult(before, Outdated: true, []);
            }

            var (tidy, problems) = ConfigCheck.Run(config);
            if (problems.Count > 0)
            {
                return new SaveResult(before, Outdated: false, problems);
            }

            after = Snapshot(tidy);
            BackUpCurrentFile();
            WriteSafely(_paths.Config, ConfigJson.Write(tidy));
            _seen = Stamp();
            FileError = null;
            RememberAsGood(after);
            _current = after;
        }

        Announce(before, after, "in the admin page");
        return new SaveResult(after, Outdated: false, []);
    }

    /// <summary>Watches the file until the store is disposed.</summary>
    public async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(LookInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
            {
                LookForChanges();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    internal void LookForChanges()
    {
        ConfigSnapshot before, after;
        lock (_lock)
        {
            var stamp = Stamp();
            if (stamp == _seen)
            {
                return;
            }

            if (!TryLoad(_paths.Config, out after, out var error))
            {
                // Look again next time even if the file stays the same: maybe another program is only using it at the moment.
                if (error != FileError)
                {
                    FileError = error;
                    _log.LogError(AppEvents.ConfigInvalid, "The change to {File} was not applied: {Problem}", _paths.Config, error);
                }

                return;
            }

            _seen = stamp;
            FileError = null;
            before = _current;
            if (after.Version == before.Version)
            {
                return;
            }

            RememberAsGood(after);
            _current = after;
        }

        Announce(before, after, "in config.json");
    }

    public void Dispose() => _stopping.Cancel();

    private void Announce(ConfigSnapshot before, ConfigSnapshot after, string where)
    {
        _log.LogInformation(AppEvents.ConfigChanged, "Settings changed {Where}: {Changes}.", where, Describe(before.Config, after.Config));
        Changed?.Invoke(after);
    }

    private bool TryLoad(string file, out ConfigSnapshot snapshot, out string error)
    {
        snapshot = null!;
        byte[] bytes;
        try
        {
            bytes = WhenFree(() => File.ReadAllBytes(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }

        if (!ConfigJson.TryRead(bytes, out var config, out error))
        {
            return false;
        }

        var (tidy, problems) = ConfigCheck.Run(config);
        if (problems.Count > 0)
        {
            error = string.Join(" ", problems.Select(problem => $"{problem.Field}: {problem.Message}"));
            return false;
        }

        snapshot = Snapshot(tidy);
        return true;
    }

    private static ConfigSnapshot Snapshot(ProxyConfig config) =>
        new(config, Convert.ToHexStringLower(SHA256.HashData(ConfigJson.Write(config)))[..16], new ActiveConfig(config));

    private void RememberAsGood(ConfigSnapshot snapshot)
    {
        try
        {
            WriteSafely(_paths.LastGoodConfig, ConfigJson.Write(snapshot.Config));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("The safety copy {File} could not be written: {Problem}", _paths.LastGoodConfig, ex.Message);
        }
    }

    private void BackUpCurrentFile()
    {
        if (!File.Exists(_paths.Config))
        {
            return;
        }

        Directory.CreateDirectory(_paths.Backups);
        var backup = Path.Combine(_paths.Backups, $"config-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
        WhenFree(() => File.Copy(_paths.Config, backup, overwrite: true));
        foreach (var old in Directory.GetFiles(_paths.Backups, "config-*.json").OrderDescending().Skip(BackupsToKeep))
        {
            File.Delete(old);
        }
    }

    /// <summary>Writes to a temporary file first, so a crash or full disk can't leave half a config behind.</summary>
    internal static void WriteSafely(string file, byte[] content)
    {
        var temporary = file + ".new";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        WhenFree(() => File.Move(temporary, file, overwrite: true));
    }

    /// <summary>
    /// Tries again for half a second if the file can't be accessed. On Windows, virus scanners, backup programs
    /// and editors can lock a file for a moment.
    /// </summary>
    internal static T WhenFree<T>(Func<T> access)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return access();
            }
            catch (Exception ex) when (attempt < 10 && ex is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void WhenFree(Action access) => WhenFree(() =>
    {
        access();
        return true;
    });

    private (DateTime, long) Stamp()
    {
        var info = new FileInfo(_paths.Config);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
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

/// <param name="Current">The config in use after the call.</param>
/// <param name="Outdated">True when somebody else changed the config first; nothing was saved.</param>
public sealed record SaveResult(ConfigSnapshot Current, bool Outdated, IReadOnlyList<ConfigProblem> Problems);
