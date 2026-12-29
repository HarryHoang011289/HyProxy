using System.Net.Sockets;
using System.Security.Authentication;
using Yarp.ReverseProxy.Forwarder;

namespace ReverseProxy.Proxying;

/// <summary>Sorts out what went wrong while talking to a server.</summary>
internal static class Failure
{
    /// <summary>
    /// True if the connection could not be made at all. The server never saw the request,
    /// so sending it to another server can't make anything happen twice.
    /// </summary>
    public static bool NeverConnected(Exception? exception) => exception switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError } => true,
        // The server cut the connection in the very moment it was made, before anything was sent.
        SocketException { SocketErrorCode: SocketError.NotConnected } => true,
        // How SocketsHttpHandler reports that ConnectTimeout ran out. Other timeouts have no inner TimeoutException.
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    /// <summary>True if the connection broke before the server had answered, for example because the server crashed.</summary>
    public static bool HungUp(Exception? exception) => exception
        is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded }
        or HttpRequestException { HttpRequestError: HttpRequestError.Unknown, InnerException: IOException };

    /// <summary>True if the visitor went away, as opposed to something being wrong with the server.</summary>
    public static bool ByVisitor(ForwarderError error) => error
        is ForwarderError.RequestCanceled
        or ForwarderError.RequestBodyCanceled
        or ForwarderError.RequestBodyClient
        or ForwarderError.ResponseBodyCanceled
        or ForwarderError.ResponseBodyClient
        or ForwarderError.UpgradeRequestCanceled
        or ForwarderError.UpgradeRequestClient
        or ForwarderError.UpgradeResponseCanceled
        or ForwarderError.UpgradeResponseClient;

    /// <summary>One short sentence for the traffic log and the admin page.</summary>
    public static string Describe(Exception? exception)
    {
        if (exception is null)
        {
            return "Unknown problem";
        }

        if (NeverConnected(exception) && exception is OperationCanceledException)
        {
            return $"No answer within {ProxyApp.ConnectTimeout.TotalSeconds:0} seconds";
        }

        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case AuthenticationException tls:
                    return $"HTTPS problem: {tls.Message}";
                case SocketException socket:
                    return socket.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => "Connection refused: nothing is listening on that port",
                        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "The server's name was not found in DNS",
                        SocketError.HostUnreachable or SocketError.NetworkUnreachable => "No network route to the server",
                        SocketError.TimedOut => "No answer from the server",
                        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NotConnected or SocketError.Shutdown => "The server cut the connection",
                        _ => socket.Message,
                    };
                case HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded }:
                    return "The server closed the connection without answering";
            }
        }

        return exception is OperationCanceledException ? "The server took too long to answer" : exception.GetBaseException().Message;
    }
}
