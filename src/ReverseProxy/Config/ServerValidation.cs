using System.Net;

namespace ReverseProxy.Config;

public sealed partial class ConfigCheck
{
    private ServerConfig CheckServer(ServerConfig server, string field, ListenSettings listen)
    {
        var text = server.Address.Trim();
        if (text.Length > 0 && !text.Contains("://"))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            Problem($"{field}.address", "Enter the server's address, such as http://10.0.0.11:8080 or https://app01.example.com.");
            return server with { Address = text };
        }

        var local = uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));
        if (local && uri.Port == listen.AdminPort)
        {
            Problem($"{field}.address", "This is the proxy's own admin page. Publishing it would open it to the network.");
        }
        else if (local && ListensOnLoopback(listen) && (uri.Port == listen.HttpPort || uri.Port == listen.HttpsPort))
        {
            Problem($"{field}.address", $"The proxy itself listens on port {uri.Port} here, so requests would go round in circles.");
        }

        return server with { Address = uri.GetLeftPart(UriPartial.Path).TrimEnd('/') };
    }

    private static bool ListensOnLoopback(ListenSettings listen) =>
        listen.Address == "*" || (IPAddress.TryParse(listen.Address, out var address) && IPAddress.IsLoopback(address));
}
