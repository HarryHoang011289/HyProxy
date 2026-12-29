namespace ReverseProxy.Access;

/// <summary>A host name, "*.example.com" for every name below it, or "*" for any name.</summary>
public readonly record struct HostPattern(string Text)
{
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
