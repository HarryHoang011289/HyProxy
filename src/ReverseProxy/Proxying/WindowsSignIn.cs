using System.Net.Http.Headers;
using Microsoft.Extensions.Primitives;

namespace ReverseProxy.Proxying;

/// <summary>
/// NTLM and Kerberos ("Negotiate") sign a user in once per network connection. This proxy shares its
/// connections to a server between visitors, so passing such a sign-in on could let one visitor act
/// as another. It is therefore stopped here, with an explanation.
/// </summary>
internal static class WindowsSignIn
{
    public static bool IsScheme(string? headerValue) =>
        headerValue is not null
        && (headerValue.StartsWith("NTLM", StringComparison.OrdinalIgnoreCase) || headerValue.StartsWith("Negotiate", StringComparison.OrdinalIgnoreCase));

    public static bool IsRequestedBy(HttpResponseHeaders headers) =>
        headers.WwwAuthenticate.Any(challenge => IsScheme(challenge.Scheme));

    /// <summary>The other sign-in methods the server offers, such as Basic.</summary>
    public static StringValues WithoutWindowsSchemes(StringValues challenges) =>
        new([.. challenges.Where(challenge => !IsScheme(challenge))]);
}
