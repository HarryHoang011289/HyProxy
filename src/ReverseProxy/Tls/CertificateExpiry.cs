namespace ReverseProxy.Tls;

internal static class CertificateExpiry
{
    /// <summary>A month ahead, or less for certificates that only live a few weeks anyway.</summary>
    public static bool ExpiresSoon(CertificateEntry entry, DateTimeOffset now)
    {
        var lifetime = entry.Certificate.NotAfter - entry.Certificate.NotBefore;
        var ahead = TimeSpan.FromDays(Math.Min(30, lifetime.TotalDays / 4));
        return entry.Certificate.NotAfter.ToUniversalTime() - now.UtcDateTime < ahead;
    }
}
