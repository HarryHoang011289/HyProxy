using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ReverseProxy.Config;
using ReverseProxy.Proxying;

namespace ReverseProxy.Admin;

internal sealed class DiagnosticsApi(ConfigStore store)
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/test-server", TestServerAsync);
        routes.MapPost("/api/test-access", TestAccess);
    }

    private static IResult Invalid(string message) => Results.BadRequest(new { message });

    /// <summary>Asks a server for a page, the same way the proxy would.</summary>
    private async Task<IResult> TestServerAsync(TestServerRequest request, CancellationToken cancellationToken)
    {
        if (request.AcceptAnyCertificate)
        {
            return Results.Json(new { Ok = false, Message = "HyProxy always verifies HTTPS certificates. Remove the legacy acceptAnyCertificate option and test again." }, ConfigJson.Options);
        }

        // Reuse the normal checks, so the answer matches what saving would say.
        var site = new SiteConfig
        {
            Name = "test",
            Hosts = request.Hosts is { Count: > 0 } ? request.Hosts : [request.Host.Length > 0 ? request.Host : "*"],
            SendOriginalHost = request.SendOriginalHost,
            RequestHeaders = request.RequestHeaders ?? new Dictionary<string, string>(),
            Servers = [new ServerConfig { Address = request.Address }],
            HealthCheck = new HealthCheckSettings { Path = request.Path, RequireSuccess = request.RequireSuccess },
        };
        var (tidy, problems) = ConfigCheck.Run(store.Current.Config with { Sites = [site], Rules = [] });
        if (problems.FirstOrDefault(problem => problem.Field.StartsWith("sites", StringComparison.Ordinal)) is { } invalid)
        {
            return Results.Json(new { Ok = false, invalid.Message }, ConfigJson.Options);
        }

        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        ProxyApp.ConfigureClient(handler);

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var message = HealthProbe.Test(tidy.Sites[0]);

        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            var answered = $"It answered with status {status} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.";
            if (WindowsSignIn.IsRequestedBy(response.Headers))
            {
                return Results.Json(new { Ok = false, Message = $"{answered} It asks for Windows sign-in (NTLM or Kerberos), which can't pass through this proxy." }, ConfigJson.Options);
            }

            var ok = HealthProbe.IsUp(response, request.RequireSuccess);
            return Results.Json(new { Ok = ok, Message = ok ? answered : $"{answered} This status fails the health check." }, ConfigJson.Options);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { Ok = false, Message = Failure.Describe(ex) + "." }, ConfigJson.Options);
        }
    }

    /// <summary>Explains whether a client could open a URL, and what decides it.</summary>
    private IResult TestAccess(TestAccessRequest request)
    {
        if (!IPAddress.TryParse(request.Client.Trim(), out var client))
        {
            return Invalid("Enter the client's IP address, such as 10.0.0.25.");
        }

        var text = request.Url.Trim();
        if (!Uri.TryCreate(text.Contains("://") ? text : "http://" + text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            return Invalid("Enter an address, such as http://intranet.example.com/admin.");
        }

        var (allowed, message) = store.Current.Active.PreviewAccess(client, url);
        return Answer(allowed, message);

        static IResult Answer(bool allowed, string message) => Results.Json(new { Allowed = allowed, Message = message }, ConfigJson.Options);
    }

    private sealed record TestServerRequest(string Address, string Host = "", string Path = "/", bool AcceptAnyCertificate = false,
        IReadOnlyList<string>? Hosts = null, bool SendOriginalHost = true, bool RequireSuccess = false,
        IReadOnlyDictionary<string, string>? RequestHeaders = null);

    private sealed record TestAccessRequest(string Client, string Url);
}
