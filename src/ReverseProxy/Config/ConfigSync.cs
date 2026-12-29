using Microsoft.Extensions.Logging;

namespace ReverseProxy.Config;

public sealed record ConfigSyncStatus(string Role, string? Problem);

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
                if (!stopping.IsCancellationRequested)
                {
                    Report(store.ApplyShared(bytes) ? null : "The shared settings are invalid for this machine. Keeping the last valid settings.");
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
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
                {
                    if (!stopping.IsCancellationRequested)
                    {
                        ConfigFile.WriteSafely(path, content);
                    }
                }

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

    private void Report(string? problem)
    {
        if (_status.Problem == problem)
        {
            return;
        }

        _status = _status with { Problem = problem };
        if (problem is not null)
        {
            _log.LogWarning("Settings synchronization: {Problem}", problem);
        }
    }

    public void Dispose() => _lease?.Dispose();
}
