using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReverseProxy.Config;

public static class ConfigJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
        // A misspelled setting must be reported, not silently ignored: it could be an access restriction.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>Reads a config, or explains in one sentence why it can't be read.</summary>
    public static bool TryRead(ReadOnlySpan<byte> json, out ProxyConfig config, out string error)
    {
        config = new ProxyConfig();
        error = "";
        if (json.StartsWith("\uFEFF"u8))
        {
            json = json[3..]; // Notepad adds a byte order mark.
        }

        try
        {
            config = JsonSerializer.Deserialize<ProxyConfig>(json, Options) ?? throw new JsonException("The file is empty.");
            return true;
        }
        catch (JsonException ex)
        {
            error = Explain(ex);
            return false;
        }
    }

    public static byte[] Write(ProxyConfig config) => JsonSerializer.SerializeToUtf8Bytes(config, Options);

    private static string Explain(JsonException ex)
    {
        var where = ex.LineNumber is { } line ? $"Line {line + 1}: " : "";
        var path = ex.Path is { Length: > 1 } p ? $" (at {p[2..]})" : "";
        var message = ex.Message;
        if (message.StartsWith("Duplicate ", StringComparison.Ordinal))
        {
            return $"{where}a setting is repeated{path}.";
        }

        const string unmapped = "The JSON property '";
        if (message.StartsWith(unmapped, StringComparison.Ordinal))
        {
            var name = message[unmapped.Length..message.IndexOf('\'', unmapped.Length)];
            return $"{where}\"{name}\" is not a known setting.";
        }

        // The rest of the runtime's message repeats the path and line in its own notation.
        var cut = message.IndexOf(" Path: ", StringComparison.Ordinal);
        if (cut > 0)
        {
            message = message[..cut];
        }

        return message.StartsWith("The JSON value could not be converted", StringComparison.Ordinal)
            ? $"{where}the value has the wrong type or is not one of the allowed choices{path}."
            : $"{where}{message.TrimEnd('.')}{path}.";
    }
}
