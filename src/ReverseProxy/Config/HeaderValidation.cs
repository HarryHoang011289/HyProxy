namespace ReverseProxy.Config;

public sealed partial class ConfigCheck
{
    // Leave routing, message framing, proxy identity, authentication and protocol upgrades to the transport.
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Proxy-Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Upgrade", "Trailer",
        "Authorization", "Proxy-Authorization", "WWW-Authenticate", "Proxy-Authenticate", "Cookie", "Set-Cookie",
        "Expect", "Forwarded", "Via", "X-Real-IP", "X-Original-URL", "X-Rewrite-URL", "X-ReverseProxy-Id",
        "X-HTTP-Method-Override", "X-Method-Override", "X-HTTP-Method",
    };

    private void CheckHeaders(IReadOnlyDictionary<string, string> headers, string field)
    {
        if (headers.Count > 32)
        {
            Problem(field, "Use at most 32 headers.");
            return;
        }

        using var request = new HttpRequestMessage();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (name.Length is 0 or > 128 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
                || ReservedHeaders.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && !name.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
            {
                Problem(field, $"The header name \"{name}\" is reserved or invalid. Use letters, digits and hyphens.");
            }
            else if (field.EndsWith(".requestHeaders", StringComparison.Ordinal) && !request.Headers.TryAddWithoutValidation(name, "test"))
            {
                Problem(field, $"The header \"{name}\" cannot be set on a request.");
            }
            else if (!names.Add(name))
            {
                Problem(field, $"The header \"{name}\" is repeated.");
            }
            else if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(c => c is < ' ' or > '~'))
            {
                Problem(field, $"Give \"{name}\" a single line of up to 4096 printable ASCII characters.");
            }
        }
    }
}
