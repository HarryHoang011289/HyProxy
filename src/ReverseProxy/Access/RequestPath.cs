using System.IO.Enumeration;

namespace ReverseProxy.Access;

/// <summary>
/// The path of a request in the two ways a server might read it. Servers disagree about odd paths:
/// IIS treats "\" as "/", Tomcat ignores everything after ";" in a folder name, and so on. A rule that
/// blocks /admin must also catch /x/..%2Fadmin and /admin;a/ or it could be walked around.
/// </summary>
public readonly record struct RequestPath(string Literal, string Lenient)
{
    /// <param name="path">The path as the web server decoded it.</param>
    /// <param name="rawTarget">The path and query exactly as the client sent them.</param>
    public static RequestPath From(string path, string rawTarget)
    {
        if (path.Length == 0)
        {
            path = "/";
        }

        var raw = rawTarget.StartsWith('/') ? rawTarget.Split('?', 2)[0] : path;
        return new RequestPath(path, Simplify(raw));
    }

    private static string Simplify(string path)
    {
        // Nearly all paths are plain and need no work.
        if (path.AsSpan().IndexOfAny("%\\;") < 0 && !path.Contains("//") && !path.Contains("/.") && !path.Contains("./")
            && !path.EndsWith('.') && !path.Contains(' '))
        {
            return path;
        }

        // Undo encoding applied several times over, as in %252Fadmin.
        for (var round = 0; round < 5 && path.Contains('%'); round++)
        {
            var decoded = Uri.UnescapeDataString(path);
            if (decoded == path)
            {
                break;
            }

            path = decoded;
        }

        path = path.Replace('\\', '/');
        var folders = new List<string>();
        foreach (var part in path.Split('/'))
        {
            var name = part.Split(';', 2)[0];
            if (name == "..")
            {
                if (folders.Count > 0)
                {
                    folders.RemoveAt(folders.Count - 1);
                }

                continue;
            }

            // Windows ignores dots and spaces at the end of a name.
            name = name.TrimEnd('.', ' ');
            if (name.Length > 0)
            {
                folders.Add(name);
            }
        }

        var simple = "/" + string.Join('/', folders);
        return simple.Length > 1 && path.EndsWith('/') ? simple + "/" : simple;
    }
}

/// <summary>
/// "/admin" covers /admin and everything under it, but not /administrator.
/// With a "*" anywhere, the pattern is compared with the whole path: "*.bak", "/files/*.exe".
/// </summary>
public readonly struct PathPattern(string pattern)
{
    private readonly string _pattern = pattern;
    private readonly bool _wildcard = pattern.Contains('*');
    private readonly string _folder = pattern.TrimEnd('/');

    public bool Matches(string path) => _wildcard
        ? FileSystemName.MatchesSimpleExpression(_pattern, path, ignoreCase: true)
        : path.StartsWith(_folder, StringComparison.OrdinalIgnoreCase)
            && (path.Length == _folder.Length || path[_folder.Length] == '/');
}
