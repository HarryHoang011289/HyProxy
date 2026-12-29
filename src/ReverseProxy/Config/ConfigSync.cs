using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReverseProxy.Access;

namespace ReverseProxy.Config;

public sealed record ConfigSyncStatus(string Role, string? Problem)
{
    public bool CountryDatabaseVerified { get; init; }
}

/// <summary>The publisher sends only validated proxy settings. Each follower keeps its own listener addresses.</summary>
internal sealed class ConfigSync : IDisposable
{
    private readonly string? _directory;
    private readonly ILogger _log;
    private FileStream? _lease;
    private volatile ConfigSyncStatus _status;

    public ConfigSync(string? role, string? directory, ILogger log)
    {
        _log = log;
        if (string.IsNullOrWhiteSpace(role) && string.IsNullOrWhiteSpace(directory))
        {
            _status = new("standalone", null);
            return;
        }

        role = role?.Trim().ToLowerInvariant();
        if (role is not ("publisher" or "follower") || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("Set HYPROXY_SYNC_ROLE to publisher or follower and HYPROXY_SYNC_DIRECTORY to an absolute path, or remove both.");
        }

        _directory = Path.GetFullPath(directory);
        _status = new(role, "Waiting for the first synchronization.");
    }

    public ConfigSyncStatus Status => _status;
    public bool IsFollower => Status.Role == "follower";
    public bool Enabled => _directory is not null;

    public void Check(ConfigStore store, CancellationToken stopping)
    {
        if (_directory is null || stopping.IsCancellationRequested)
        {
            return;
        }

        var path = Path.Combine(_directory, "hyproxy.settings.json");
        var manifest = Path.Combine(_directory, "hyproxy.country.json");
        if (CountryDatabase.Version.Sha256 is not { } database)
        {
            Report("Synchronization paused. Repair the local country database and restart HyProxy.");
            return;
        }

        try
        {
            if (IsFollower)
            {
                if (store.MissingFollowerSettings)
                {
                    Report("Restore config.json with the correct local listener settings and restart the follower.");
                    return;
                }

                var bytes = File.ReadAllBytes(path);
                var problem = CompareDatabase(manifest, bytes, database, store.Current.Config, out var verified);
                if (problem is not null)
                {
                    Report(problem);
                    return;
                }

                if (!stopping.IsCancellationRequested)
                {
                    Report(store.ApplyShared(bytes) ? null : "The shared settings are invalid for this machine. Keeping the last valid settings.", verified);
                }
            }
            else if (store.FileError is not null)
            {
                Report("Correct the local settings file before publishing.");
            }
            else
            {
                // A lease held for this process's lifetime prevents competing publishers on a file share.
                _lease ??= new FileStream(Path.Combine(_directory, "hyproxy.publisher.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var content = store.Export();
                // Bind the fingerprint to this exact export. A reader between the two
                // atomic replacements keeps its last valid snapshot and retries.
                Publish(manifest, CountryManifest(content, database), stopping);
                Publish(path, content, stopping);
                Report(null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _lease?.Dispose();
            _lease = null;
            Report(IsFollower
                ? "Cannot read or cache the shared settings. Check the publisher and folder permissions."
                : "Cannot publish settings. Check the shared folder permissions and that no other publisher is running.");
        }
    }

    private static void Publish(string path, byte[] content, CancellationToken stopping)
    {
        if ((!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) && !stopping.IsCancellationRequested)
        {
            ConfigFile.WriteSafely(path, content);
        }
    }

    private sealed record Manifest(string SettingsSha256, string DatabaseSha256);

    internal static byte[] CountryManifest(byte[] settings, string database) =>
        JsonSerializer.SerializeToUtf8Bytes(new Manifest(Convert.ToHexStringLower(SHA256.HashData(settings)), database), ConfigJson.Options);

    private static string? CompareDatabase(string path, byte[] settings, string database, ProxyConfig current, out bool verified)
    {
        verified = false;
        try
        {
            var published = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path), ConfigJson.Options);
            if (published?.SettingsSha256 != Convert.ToHexStringLower(SHA256.HashData(settings)))
            {
                return "The settings and country database manifest are from different updates. Keeping the last valid settings and retrying.";
            }

            if (published.DatabaseSha256 != database)
            {
                return "Country databases differ. Install the same verified database as the publisher and restart HyProxy. Keeping the last valid settings.";
            }

            verified = true;
            return null;
        }
        catch (FileNotFoundException)
        {
            // Unfiltered legacy exports cannot turn off a follower's existing checks.
            static bool Ungated(ProxyConfig config) => !config.RequireTrustedCountry &&
                config.Sites.All(site => site is { RequireTrustedCountry: false });
            if (Ungated(current) && ConfigJson.TryRead(settings, out var legacy, out _) && Ungated(legacy))
            {
                return null;
            }

            return "The publisher's country database manifest is missing. Keeping the last valid settings. Upgrade the publisher first.";
        }
        catch (JsonException)
        {
            return "Invalid country database manifest. Keeping the last valid settings and retrying.";
        }
    }

    private void Report(string? problem, bool verified = false)
    {
        verified &= problem is null;
        if (_status.Problem == problem && _status.CountryDatabaseVerified == verified)
        {
            return;
        }

        _status = _status with { Problem = problem, CountryDatabaseVerified = verified };
        if (problem is not null)
        {
            _log.LogWarning("Settings synchronization: {Problem}", problem);
        }
    }

    public void Dispose() => _lease?.Dispose();
}
