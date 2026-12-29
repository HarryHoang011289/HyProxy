using System.Net;
using System.Security.Cryptography;
using MaxMind.Db;
using ReverseProxy.Config;
using ReverseProxy.Hosting;

namespace ReverseProxy.Access;

internal sealed record CountryVersion(string Source, DateOnly? Updated, string? Sha256, string? Problem)
{
    public int? AgeDays => Updated is { } date ? Math.Max(0, DateOnly.FromDateTime(DateTime.UtcNow).DayNumber - date.DayNumber) : null;
}

/// <summary>Local override. The digest and MMDB travel together in a single atomic file replacement.</summary>
internal sealed class CountryFile(Reader? reader, CountryVersion version) : IDisposable
{
    private const int DigestSize = 32;
    private const int MaxBytes = 64 * 1024 * 1024;
    public CountryVersion Version { get; } = version;
    public Reader? Reader { get; } = reader;
    public void Dispose() => Reader?.Dispose();

    private static string FileName(AppPaths paths) => Path.Combine(paths.Data, "country-db.bin");

    public static CountryFile Open(AppPaths? paths)
    {
        if (paths is not null)
        {
            try
            {
                var bytes = Read(FileName(paths), 0);
                if (bytes.Length <= DigestSize)
                {
                    throw new InvalidDataException("Incomplete country database.");
                }

                return Verify(bytes, Convert.ToHexStringLower(bytes.AsSpan(0, DigestSize)), scan: false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A new installation needs only the executable.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(null, new("Unavailable", null, null,
                    "The local country database could not be verified. All country checks deny access. Install verified data or run country-db-reset and restart HyProxy."));
            }
        }

        using var stream = typeof(CountryFile).Assembly.GetManifestResourceStream("user-country.mmdb")!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        return FromReader(new Reader(stream), "Bundled", hash);
    }

    private static CountryFile FromReader(Reader data, string source, string digest) =>
        new(data, new(source, DateOnly.FromDateTime(data.Metadata.BuildDate), digest, null));

    private static byte[] Read(string file, int offset)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length + offset > MaxBytes + DigestSize)
        {
            throw new InvalidDataException("The country database exceeds 64 MB.");
        }

        var bytes = new byte[(int)stream.Length + offset];
        stream.ReadExactly(bytes.AsSpan(offset));
        return bytes;
    }

    public static CountryVersion Install(AppPaths paths, string file, string sha256)
    {
        var bytes = Read(file, DigestSize);
        using var update = Verify(bytes, sha256, scan: true);
        Directory.CreateDirectory(paths.Data);
        using var lease = LockUpdates(paths);
        using var existing = Open(paths);
        using var bundled = existing.Reader is null ? Open(null) : null;
        if (update.Reader!.Metadata.BuildDate < (existing.Reader ?? bundled!.Reader!).Metadata.BuildDate)
        {
            throw new InvalidDataException("The candidate is older than the configured database. No change was made.");
        }

        ConfigFile.WriteSafely(FileName(paths), bytes);
        return update.Version;
    }

    public static void Reset(AppPaths paths)
    {
        Directory.CreateDirectory(paths.Data);
        using var lease = LockUpdates(paths);
        File.Delete(FileName(paths));
    }

    private static FileStream LockUpdates(AppPaths paths) =>
        new(Path.Combine(paths.Data, "country-db.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

    private static CountryFile Verify(byte[] bytes, string expected, bool scan)
    {
        var hash = SHA256.HashData(bytes.AsSpan(DigestSize));
        var digest = Convert.ToHexStringLower(hash);
        if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The country database SHA-256 does not match the expected digest.");
        }

        hash.CopyTo(bytes, 0);
        Reader? data = null;
        try
        {
            using var stream = new MemoryStream(bytes, DigestSize, bytes.Length - DigestSize, writable: false);
            data = new Reader(stream);
            var metadata = data.Metadata;
            if (metadata.BinaryFormatMajorVersion != 2 || metadata.IPVersion != 6 ||
                metadata.DatabaseType != "Country (compat=GeoLite2-Country)" ||
                !metadata.Description.TryGetValue("en", out var description) || description != "ip-location-db - user-country" ||
                metadata.BuildDate <= DateTime.UnixEpoch || metadata.BuildDate > DateTime.UtcNow.AddDays(1))
            {
                throw new InvalidDataException("Expected a dated user-country MMDB with combined IPv4 and IPv6 data.");
            }

            if (scan)
            {
                ValidateNetworks(data);
            }

            return FromReader(data, "Local update", digest);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            data?.Dispose();
            throw new InvalidDataException("Cannot use this country database. " + ex.Message, ex);
        }
    }

    private static void ValidateNetworks(Reader data)
    {
        var supported = CountryDatabase.Codes.ToHashSet(StringComparer.Ordinal);
        foreach (var record in data.FindAll<CountryDatabase.Location>())
        {
            if (record.Data?.Code is not { } code || !supported.Contains(code))
            {
                throw new InvalidDataException("A network has a missing or unsupported country code.");
            }
        }

        foreach (var address in new[] { "8.8.8.8", "2001:4860:4860::8888" })
        {
            if (data.Find<CountryDatabase.Location>(IPAddress.Parse(address))?.Code is null)
            {
                throw new InvalidDataException("Missing IPv4 or IPv6 coverage.");
            }
        }

        string[] privateRanges = ["127.0.0.0/8", "::1", "10.0.0.0/8", "192.168.0.0/16", "172.16.0.0/12", "fc00::/7"];
        if (CountryDatabase.Reachable(data, privateRanges, supported).Count != 0)
        {
            throw new InvalidDataException("Private and loopback addresses must have unknown locations.");
        }
    }
}
