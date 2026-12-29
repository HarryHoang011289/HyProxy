using System.Net.Security;
using System.Security.Authentication;
using ReverseProxy.Access;
using ReverseProxy.Config;

namespace ReverseProxy.Tls;

internal sealed class CertificateSelection(ConfigStore store, CertificateCatalog certificates)
{
    /// <summary>Windows knows TLS 1.3 from Server 2022 on. Older versions are only asked for what they have.</summary>
    private static readonly SslProtocols SecureProtocols = OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)
        ? SslProtocols.Tls12
        : SslProtocols.Tls12 | SslProtocols.Tls13;

    public SslServerAuthenticationOptions Select(SslClientHelloInfo hello)
    {
        // Clients that connect by IP address or are very old don't send a name. They get the first site's certificate.
        var host = hello.ServerName.Length > 0
            ? HostPattern.CanonicalHost(hello.ServerName)
            : store.Current.Config.Sites.SelectMany(site => site.Hosts).FirstOrDefault(name => certificates.Find(name) is not null) ?? "";
        if (certificates.Find(host) is not { } certificate)
        {
            certificates.ReportMissing(host.Length > 0 ? host : "(no name)");
            throw new AuthenticationException($"There is no certificate for \"{host}\".");
        }

        return new SslServerAuthenticationOptions
        {
            ServerCertificateContext = certificate.Context,
            EnabledSslProtocols = SecureProtocols,
        };
    }
}
