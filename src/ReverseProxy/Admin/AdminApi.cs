using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using ReverseProxy.Access;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;
using ReverseProxy.Tls;
using ReverseProxy.Traffic;

namespace ReverseProxy.Admin;

/// <summary>What the admin page can ask for. All of it needs a session, except signing in.</summary>
internal sealed class AdminApi(ProxyServer server, AdminPassword password, AdminSessions sessions, TimeProvider time, ILogger<AdminApi> log)
{
    private const int MaxRequests = 200;

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/hello", () => new { passwordSet = password.IsSet, version = ProxyServer.Version });
        routes.MapPost("/api/sign-in", SignInAsync);

        routes.MapPost("/api/sign-out", (HttpContext context) => sessions.End(KeyOf(context)));
        routes.MapPost("/api/password", ChangePasswordAsync);
        routes.MapGet("/api/live", Live);
        routes.MapGet("/api/events", () => server.Events.Latest);
        routes.MapGet("/api/config", () => new { server.Store.Current.Config, server.Store.Current.Version });
        routes.MapPut("/api/config", SaveConfig);
        routes.MapGet("/api/certificates", Certificates);
        routes.MapPost("/api/test-server", TestServerAsync);
        routes.MapPost("/api/test-access", TestAccess);
    }

    /// <summary>Lets a request through only with a valid session, or to one of the two open addresses.</summary>
    public bool IsAuthorized(HttpContext context) =>
        context.Request.Path.Value is "/api/hello" or "/api/sign-in" || sessions.IsValid(KeyOf(context));

    private static string KeyOf(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.Ordinal) ? header[scheme.Length..] : "";
    }

    private async Task<IResult> SignInAsync(SignInRequest request)
    {
        if (!password.IsSet)
        {
            return Message(StatusCodes.Status409Conflict, "No password has been set yet.");
        }

        var result = await sessions.SignInAsync(request.Password);
        if (result.Key is not null)
        {
            log.LogInformation(AppEvents.SignedIn, "Somebody signed in to the admin page.");
            return Results.Json(new { result.Key }, ConfigJson.Options);
        }

        log.LogWarning(AppEvents.SignInFailed, "Somebody tried to sign in to the admin page with a wrong password.");
        return result.Wait is { } wait
            ? Message(StatusCodes.Status429TooManyRequests, $"Too many wrong passwords. Try again in {Math.Ceiling(wait.TotalSeconds)} seconds.")
            : Message(StatusCodes.Status401Unauthorized, "That password is not right.");
    }

    private async Task<IResult> ChangePasswordAsync(PasswordRequest request)
    {
        var check = await sessions.SignInAsync(request.Current);
        if (check.Key is null)
        {
            return Message(StatusCodes.Status400BadRequest, check.Wait is null ? "The current password is not right." : "Too many wrong passwords. Wait a minute, then try again.");
        }

        sessions.End(check.Key);
        if (AdminPassword.FindProblem(request.New) is { } problem)
        {
            return Message(StatusCodes.Status400BadRequest, problem);
        }

        try
        {
            password.Set(request.New);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotSaved(ex);
        }

        log.LogInformation(AppEvents.PasswordChanged, "The admin page's password was changed. Everybody else has been signed out.");
        return Results.Json(new { Key = sessions.Start() }, ConfigJson.Options);
    }

    private object Live(long after = 0) => new
    {
        Now = time.GetUtcNow(),
        server.Monitor.Started,
        server.Monitor.InProgress,
        server.Store.Current.Version,
        History = server.Monitor.History(),
        Requests = server.Monitor.After(after, MaxRequests),
        Refused = server.Refused.Latest(server.Store.Current.Active.AllowedClients.Contains, 8),
        Ports = server.Ports.Select(port => new { port.Name, Open = port.Open?.Port, port.Problem, port.Warning }),
        Sites = server.Store.Current.Config.Sites.Select(DescribeSite),
        Notices = Notices.Find(server, time.GetUtcNow()),
        LogFolder = server.Paths.TrafficLogs,
        ConfigFile = server.Paths.Config,
    };

    private object DescribeSite(SiteConfig site)
    {
        var states = server.Proxy.ServersOf(site.Name);
        var now = time.GetUtcNow();
        return new
        {
            site.Name,
            Servers = site.Servers.Select(item => new
            {
                item.Address,
                item.Enabled,
                State = item.Enabled ? states.GetValueOrDefault(item.Address)?.State ?? "unknown" : "off",
                states.GetValueOrDefault(item.Address)?.Problem,
                Active = states.GetValueOrDefault(item.Address)?.Active ?? 0,
                WindowsSignIn = states.GetValueOrDefault(item.Address)?.AsksForWindowsSignIn ?? false,
            }),
            Certificates = site.Hosts.Where(host => host != "*").Select(host => server.Certificates.Find(host) is { } entry
                ? new { Host = host, Found = true, Expires = (DateTime?)entry.Certificate.NotAfter.ToUniversalTime(), Soon = Notices.ExpiresSoon(entry, now), entry.Trusted }
                : new { Host = host, Found = false, Expires = (DateTime?)null, Soon = false, Trusted = false }),
        };
    }

    private IResult SaveConfig(SaveRequest request)
    {
        SaveResult result;
        try
        {
            result = server.Store.Save(request.Config, request.BasedOn);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotSaved(ex);
        }

        if (result.Outdated)
        {
            return Message(StatusCodes.Status409Conflict, "The settings were changed somewhere else in the meantime. Reload the page and make your change again.");
        }

        return result.Problems.Count > 0
            ? Results.Json(new { Message = "Some settings need attention.", result.Problems }, ConfigJson.Options, statusCode: StatusCodes.Status400BadRequest)
            : Results.Json(new { result.Current.Config, result.Current.Version }, ConfigJson.Options);
    }

    private object Certificates()
    {
        server.Certificates.Refresh();
        var now = time.GetUtcNow();
        var hosts = server.Store.Current.Config.Sites.SelectMany(site => site.Hosts).Where(host => host != "*").Distinct().ToList();
        return new
        {
            server.Certificates.StoreError,
            Items = server.Certificates.All.OrderBy(entry => entry.Certificate.NotAfter).Select(entry => new
            {
                entry.Names,
                Issuer = entry.Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
                Expires = entry.Certificate.NotAfter.ToUniversalTime(),
                Valid = entry.IsValidAt(now),
                Soon = Notices.ExpiresSoon(entry, now),
                entry.Trusted,
                entry.Problem,
                entry.Certificate.Thumbprint,
                UsedFor = hosts.Where(host => server.Certificates.Find(host) == entry),
            }),
        };
    }

    /// <summary>Asks a server for a page, the same way the proxy would.</summary>
    private async Task<IResult> TestServerAsync(TestServerRequest request, CancellationToken cancellationToken)
    {
        // Reuse the normal checks, so the answer matches what saving would say.
        var site = new SiteConfig { Name = "test", Hosts = ["test"], Servers = [new ServerConfig { Address = request.Address }], HealthCheck = new HealthCheckSettings { Path = request.Path } };
        var (tidy, problems) = ConfigCheck.Run(server.Store.Current.Config with { Sites = [site], Rules = [] });
        if (problems.FirstOrDefault(problem => problem.Field.StartsWith("sites", StringComparison.Ordinal)) is { } invalid)
        {
            return Results.Json(new { Ok = false, invalid.Message }, ConfigJson.Options);
        }

        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        ProxyApp.ConfigureClient(handler);
        if (request.AcceptAnyCertificate)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var message = new HttpRequestMessage(HttpMethod.Get, tidy.Sites[0].Servers[0].Address + tidy.Sites[0].HealthCheck.Path);
        if (request.Host.Length > 0 && Uri.CheckHostName(request.Host) == UriHostNameType.Dns)
        {
            message.Headers.Host = request.Host;
        }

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

            return Results.Json(new { Ok = status < 500, Message = status < 500 ? answered : $"{answered} That means something is wrong on the server." }, ConfigJson.Options);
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
            return Message(StatusCodes.Status400BadRequest, "Enter the client's IP address, such as 10.0.0.25.");
        }

        var text = request.Url.Trim();
        if (!Uri.TryCreate(text.Contains("://") ? text : "http://" + text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            return Message(StatusCodes.Status400BadRequest, "Enter an address, such as http://intranet.example.com/admin.");
        }

        client = AddressRange.Normalize(client);
        var active = server.Store.Current.Active;
        if (!active.AllowedClients.Contains(client))
        {
            return Answer(false, $"{client} is not in the list of allowed addresses, so it can't connect at all.");
        }

        var path = RequestPath.From(Uri.UnescapeDataString(url.AbsolutePath), url.AbsolutePath);
        if (active.MatchSite(url.Host, path.Literal) is not { } site)
        {
            return Answer(false, $"No site is set up for {url.Host}{url.AbsolutePath}.");
        }

        var results = site.Servers.Where(item => item.Enabled).Select(item => (item.Address, Result: active.Rules.Check(client, site.Name, path, item.Address))).ToList();
        if (results.Count == 0)
        {
            return Answer(false, $"All servers of the site \"{site.Name}\" are switched off.");
        }

        var allowed = results.Where(item => item.Result.Allowed).ToList();
        if (allowed.Count == 0)
        {
            return Answer(false, $"The rule \"{results[0].Result.Rule}\" blocks it.");
        }

        var by = allowed[0].Result.Rule is { } rule ? $"The rule \"{rule}\" allows it" : "No rule blocks it";
        var which = allowed.Count == results.Count ? "" : $", but only on {string.Join(" and ", allowed.Select(item => item.Address))}";
        return Answer(true, $"{by}{which}. It goes to the site \"{site.Name}\".");

        static IResult Answer(bool allowed, string message) => Results.Json(new { Allowed = allowed, Message = message }, ConfigJson.Options);
    }

    /// <summary>For a full disk, missing permissions and the like.</summary>
    private static IResult NotSaved(Exception ex) =>
        Message(StatusCodes.Status500InternalServerError, $"The change could not be saved, so nothing has changed. {ex.Message}");

    private static IResult Message(int status, string message) => Results.Json(new { Message = message }, ConfigJson.Options, statusCode: status);

    private sealed record SignInRequest(string Password);

    private sealed record PasswordRequest(string Current, string New);

    private sealed record SaveRequest(ProxyConfig Config, string BasedOn);

    private sealed record TestServerRequest(string Address, string Host = "", string Path = "/", bool AcceptAnyCertificate = false);

    private sealed record TestAccessRequest(string Client, string Url);
}
