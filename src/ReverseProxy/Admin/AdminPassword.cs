using System.Security.Cryptography;
using System.Text.Json;
using ReverseProxy.Config;
using ReverseProxy.Hosting;

namespace ReverseProxy.Admin;

/// <summary>
/// The password of the admin page. Only a salted hash is stored, in a file of its own, so config.json can be
/// copied or shown to somebody without giving it away.
/// </summary>
public sealed class AdminPassword(AppPaths paths)
{
    public const int MinLength = 12;
    private const int Iterations = 600_000;
    private const int HashBytes = 32;

    /// <summary>Changes whenever the password does. Null when no password is set.</summary>
    public string? Stamp => Read()?.Hash;

    public bool IsSet => Read() is not null;

    public static string? FindProblem(string password) => password.Length < MinLength
        ? $"Use at least {MinLength} characters."
        : password.Distinct().Count() < 5 ? "Use more different characters." : null;

    public void Set(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var stored = new Stored(Iterations, Convert.ToBase64String(salt), Convert.ToBase64String(Hash(password, salt, Iterations)));
        Directory.CreateDirectory(paths.Data);
        ConfigStore.WriteSafely(paths.Password, JsonSerializer.SerializeToUtf8Bytes(stored, ConfigJson.Options));
    }

    public bool Verify(string password)
    {
        if (Read() is not { } stored)
        {
            return false;
        }

        var actual = Hash(password, Convert.FromBase64String(stored.Salt), stored.Iterations);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(stored.Hash));
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);

    private Stored? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<Stored>(ConfigStore.WhenFree(() => File.ReadAllBytes(paths.Password)), ConfigJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record Stored(int Iterations, string Salt, string Hash);
}
