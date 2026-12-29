using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ReverseProxy.Tests;

/// <summary>
/// Puts certificates into the current user's certificate store, and takes them out again afterwards.
/// The proxy uses the computer's store instead, which tests must not touch.
/// </summary>
internal sealed class TestCertificates : IDisposable
{
    private readonly List<X509Certificate2> _added = [];

    /// <param name="names">Host names; none for a certificate that only has a subject.</param>
    public X509Certificate2 Add(string[] names, int daysAgo = 1, int daysLeft = 300, bool forServers = true, string? subject = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={subject ?? names[0]}", key, HashAlgorithmName.SHA256);
        if (names.Length > 0)
        {
            var alternative = new SubjectAlternativeNameBuilder();
            foreach (var name in names)
            {
                alternative.AddDnsName(name);
            }

            request.CertificateExtensions.Add(alternative.Build());
        }

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(forServers ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], critical: false));
        var now = DateTimeOffset.UtcNow;
        using var temporary = request.CreateSelfSigned(now.AddDays(-daysAgo), now.AddDays(daysLeft));
        var certificate = X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.PersistKeySet);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser, OpenFlags.ReadWrite);
        store.Add(certificate);
        _added.Add(certificate);
        return certificate;
    }

    public void Remove(X509Certificate2 certificate)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser, OpenFlags.ReadWrite);
        store.Remove(certificate);
        _added.Remove(certificate);
    }

    /// <summary>
    /// A name no other test uses, because all tests share the store. Whatever else is in there
    /// doesn't matter either: even a certificate for *.example.com does not cover it.
    /// </summary>
    public static string UniqueName(string name = "site") => $"{name}-{Guid.NewGuid():N}.test.example.com";

    public void Dispose()
    {
        foreach (var certificate in _added.ToArray())
        {
            Remove(certificate);
        }
    }
}
