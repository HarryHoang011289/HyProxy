using Microsoft.Extensions.Logging;

namespace ReverseProxy.Hosting;

/// <summary>
/// Event IDs, as they appear in the Windows Application log under the source "ReverseProxy".
/// They are listed in the README so monitoring tools can watch for them; don't renumber them.
/// </summary>
public static class AppEvents
{
    public static readonly EventId Started = new(100, nameof(Started));
    public static readonly EventId Stopped = new(101, nameof(Stopped));
    public static readonly EventId PortOpen = new(110, nameof(PortOpen));
    public static readonly EventId PortUnavailable = new(111, nameof(PortUnavailable));
    public static readonly EventId PortShared = new(112, nameof(PortShared));
    public static readonly EventId ConfigChanged = new(120, nameof(ConfigChanged));
    public static readonly EventId ConfigInvalid = new(121, nameof(ConfigInvalid));
    public static readonly EventId ServerDown = new(200, nameof(ServerDown));
    public static readonly EventId ServerUp = new(201, nameof(ServerUp));
    public static readonly EventId WindowsSignIn = new(210, nameof(WindowsSignIn));
    public static readonly EventId RequestLoop = new(211, nameof(RequestLoop));
    public static readonly EventId CertificateMissing = new(300, nameof(CertificateMissing));
    public static readonly EventId CertificateExpiring = new(301, nameof(CertificateExpiring));
    public static readonly EventId CertificateUnusable = new(302, nameof(CertificateUnusable));
    public static readonly EventId SignedIn = new(400, nameof(SignedIn));
    public static readonly EventId SignInFailed = new(401, nameof(SignInFailed));
    public static readonly EventId PasswordChanged = new(402, nameof(PasswordChanged));
    public static readonly EventId TrafficLogFailed = new(500, nameof(TrafficLogFailed));
}
