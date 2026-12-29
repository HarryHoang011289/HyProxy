using System.Text.Json.Serialization;

namespace ReverseProxy.Traffic;

/// <summary>What became of a request.</summary>
[JsonConverter(typeof(TrafficResultConverter))]
public enum TrafficResult
{
    /// <summary>Passed to a server, which answered.</summary>
    Forwarded,

    /// <summary>Sent to the https:// address.</summary>
    Redirected,

    /// <summary>Stopped by a rule.</summary>
    Blocked,

    /// <summary>Not connected at all: the address is not in the list of allowed clients.</summary>
    Refused,

    /// <summary>No site has this host name and path.</summary>
    NoSite,

    /// <summary>The server could not be reached or failed while answering.</summary>
    ServerError,

    /// <summary>The visitor closed the connection before the answer was complete.</summary>
    VisitorLeft,
}

internal sealed class TrafficResultConverter() : JsonStringEnumConverter<TrafficResult>(System.Text.Json.JsonNamingPolicy.CamelCase);

/// <summary>One line of the traffic log.</summary>
public sealed record TrafficRecord
{
    /// <summary>Counts up from 1 since the start; lets the admin page ask for what is new.</summary>
    public long Id { get; init; }

    public required DateTimeOffset Time { get; init; }
    public required string Client { get; init; }
    public string Method { get; init; } = "";
    public string Scheme { get; init; } = "";
    public string Host { get; init; } = "";
    public string Path { get; init; } = "";
    public int Status { get; init; }
    public required TrafficResult Result { get; init; }
    public string Site { get; init; } = "";
    public string Server { get; init; } = "";

    /// <summary>Size of the request body in bytes.</summary>
    public long Received { get; init; }

    /// <summary>Size of the response body in bytes.</summary>
    public long Sent { get; init; }

    public double Milliseconds { get; init; }

    /// <summary>The rule that blocked it, or what went wrong.</summary>
    public string Detail { get; init; } = "";
}
