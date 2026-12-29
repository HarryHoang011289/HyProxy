using System.Globalization;
using ReverseProxy.Hosting;

namespace ReverseProxy.Config;

/// <summary>An entry from this machine's local history. Id is the exact managed file name.</summary>
public sealed record ConfigBackup(string Id, DateTimeOffset Created, long Bytes);

internal sealed class ConfigHistory(AppPaths paths)
{
    private const int Limit = 20;
    private const string Format = "'config-'yyyyMMdd-HHmmss-fffffff'.json'";
    private const string LegacyFormat = "'config-'yyyyMMdd-HHmmss-fff'.json'";

    public IReadOnlyList<ConfigBackup> List()
    {
        if (!Directory.Exists(paths.Backups))
        {
            return [];
        }

        var results = new List<ConfigBackup>();
        foreach (var file in new DirectoryInfo(paths.Backups).EnumerateFiles("config-*.json"))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                DateTimeOffset.TryParseExact(file.Name, [Format, LegacyFormat], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var created))
            {
                results.Add(new ConfigBackup(file.Name, created, file.Length));
            }
        }

        return [.. results.OrderByDescending(entry => entry.Created)];
    }

    public void Add(byte[] bytes)
    {
        Directory.CreateDirectory(paths.Backups);
        var now = DateTimeOffset.Now;
        var previous = List();
        // Keep separate versions even on a clock with millisecond precision.
        if (previous.Count > 0 && previous[0].Created >= now)
        {
            now = previous[0].Created.AddTicks(1);
        }

        var id = now.ToString(Format, CultureInfo.InvariantCulture);
        ConfigFile.WriteSafely(Path.Combine(paths.Backups, id), bytes);
        foreach (var old in previous.Skip(Limit - 1))
        {
            File.Delete(Path.Combine(paths.Backups, old.Id));
        }
    }

    public byte[]? Read(string id)
    {
        // Use only a name returned by List(), never a path supplied by the dashboard.
        var entry = List().FirstOrDefault(item => item.Id == id);
        return entry is null ? null : ConfigFile.WhenFree(() => File.ReadAllBytes(Path.Combine(paths.Backups, entry.Id)));
    }
}
