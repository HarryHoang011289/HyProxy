using System.Globalization;
using System.Text;

namespace ReverseProxy.Access;

/// <summary>A host name, "*.example.com" for every name below it, or "*" for any name.</summary>
public readonly record struct HostPattern(string Text)
{
    /// <summary>ASP.NET may decode a punycode Host header. Match the same DNS name as the settings and preview.</summary>
    internal static string CanonicalHost(string host)
    {
        host = host.TrimEnd('.');
        if (Ascii.IsValid(host))
        {
            return host; // Also leaves IP literals intact.
        }

        try
        {
            return new IdnMapping().GetAscii(host).TrimEnd('.');
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    public bool Matches(string host) => Text.StartsWith('*')
        ? host.EndsWith(Text[1..], StringComparison.OrdinalIgnoreCase) && host.Length >= Text.Length
        : string.Equals(Text, host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The lowest number wins when several patterns match: first an exact name, then the most
    /// specific wildcard, then "*".
    /// </summary>
    public int Order => Text switch
    {
        "*" => 1000,
        _ when Text.StartsWith('*') => 500 - Text.Count(c => c == '.'),
        _ => 0,
    };
}
