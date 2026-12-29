using Microsoft.Extensions.Logging;
using ReverseProxy.Hosting;

namespace ReverseProxy.Config;

/// <summary>File operations shared by the store, the installer and the password file.</summary>
internal sealed class ConfigFile(AppPaths paths, ILogger log)
{
    public static bool HasRecoveryData(AppPaths paths) =>
        File.Exists(paths.LastGoodConfig) || Directory.Exists(paths.Backups);

    public ConfigSnapshot? LastGood()
    {
        try
        {
            var bytes = WhenFree(() => File.ReadAllBytes(paths.LastGoodConfig));
            return ConfigSnapshot.TryRead(bytes, out var snapshot, out _) ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void RememberAsGood(ProxyConfig config)
    {
        try
        {
            WriteSafely(paths.LastGoodConfig, ConfigJson.Write(config));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("The safety copy {File} could not be written: {Problem}", paths.LastGoodConfig, ex.Message);
        }
    }

    public byte[]? Read() => WhenFree(ReadOnce);

    private byte[]? ReadOnce()
    {
        try
        {
            return File.ReadAllBytes(paths.Config);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // An editor can save while we are backing up or waiting for a scanner to release the file.
    // Check again just before every rename, even when the length and timestamp stayed the same.
    public bool Replace(byte[]? expected, byte[] content) => WriteSafely(paths.Config, content, () =>
    {
        var current = ReadOnce();
        return current is null ? expected is null : expected is not null && current.AsSpan().SequenceEqual(expected);
    });

    internal static bool WriteSafely(string file, byte[] content, Func<bool>? stillCurrent = null, bool overwrite = true)
    {
        var temporary = file + ".new";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        return WhenFree(() =>
        {
            if (stillCurrent is not null && !stillCurrent())
            {
                File.Delete(temporary);
                return false;
            }

            File.Move(temporary, file, overwrite);
            return true;
        });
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
}
