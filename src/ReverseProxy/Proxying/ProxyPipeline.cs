using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using ReverseProxy.Access;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Traffic;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace ReverseProxy.Proxying;

/// <summary>The steps every request goes through, in the order in which <see cref="ProxyApp"/> adds them.</summary>
internal sealed class ProxyPipeline(ConfigStore store, TrafficMonitor monitor, TrafficLog trafficLog, TimeProvider time, ILogger<ProxyPipeline> log)
{
    /// <summary>Marks requests this proxy has sent, so it notices when one comes back to it.</summary>
    public const string LoopHeader = "X-ReverseProxy-Id";

    private const int MaxAttempts = 3;
    private DateTimeOffset _lastLoopReport = DateTimeOffset.MinValue;

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Outermost step: measures the request and writes it to the log, whatever happens inside.</summary>
    public async Task RecordAsync(HttpContext context, RequestDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        var startTime = time.GetLocalNow();
        var bytes = ByteCounter.Attach(context);
        var note = new RequestNote();
        context.Features.Set(note);
        monitor.Begin();
        try
        {
            await next(context);
            var error = context.Features.Get<IForwarderErrorFeature>();
            if (note.Result is null)
            {
                Judge(context, note, error);
            }

            if (note.Page is { } page && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                await WritePageAsync(context, page.Title, page.Text);
            }
        }
        catch (Exception ex)
        {
            note.Detail = ex.Message;
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }

            throw;
        }
        finally
        {
            monitor.End();
            trafficLog.Add(monitor.Add(new TrafficRecord
            {
                Time = startTime,
                Client = ClientOf(context).ToString(),
                Method = context.Request.Method,
                Scheme = context.Request.Scheme,
                Host = context.Request.Host.Value ?? "",
                Path = store.Current.Active.LogQueryStrings ? context.Request.GetEncodedPathAndQuery() : context.Request.Path.ToUriComponent(),
                // If the visitor left before the answer began, no status was ever sent.
                Status = note.Result == TrafficResult.VisitorLeft && !context.Response.HasStarted ? 0 : context.Response.StatusCode,
                Result = note.Result ?? TrafficResult.ServerError,
                Site = note.Site,
                Server = note.Server,
                Received = bytes.Received,
                Sent = bytes.Sent,
                Milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Detail = note.Detail,
            }));
        }
    }

    /// <summary>
    /// New connections from addresses outside the list never get this far (see <see cref="ProxyApp"/>).
    /// This catches connections that were already open when an address was taken off the list.
    /// </summary>
    public Task CheckAddressAsync(HttpContext context, RequestDelegate next)
    {
        if (store.Current.Active.AllowedClients.Contains(ClientOf(context)))
        {
            return next(context);
        }

        context.Response.Headers.Connection = "close";
        return Stop(context, StatusCodes.Status403Forbidden, TrafficResult.Refused, "Not in the list of allowed addresses",
            "No access", $"Your address {ClientOf(context)} is not allowed to use this proxy.");
    }

    /// <summary>Finds the site. Requests for an unknown name and requests that go in circles end here.</summary>
    public Task FindSiteAsync(HttpContext context, RequestDelegate next)
    {
        var note = RequestNote.Of(context);
        note.Path = RequestPath.From(context.Request.Path.Value ?? "", context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget);
        note.Site = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Cluster?.ClusterId ?? "";
        if (store.Current.Active.FindSite(note.Site) is not { } site
            // A site for /app must not be a way to reach the rest of the server through /app/..%2Fother.
            || !new PathPattern(site.Path).Matches(note.Path.Lenient))
        {
            note.Site = "";
            return Stop(context, StatusCodes.Status404NotFound, TrafficResult.NoSite, "",
                "No site here", $"No site is set up for {context.Request.Host}{context.Request.Path}.");
        }

        if (context.Request.Headers[LoopHeader] == InstanceId)
        {
            ReportLoop(context, site);
            return Stop(context, StatusCodes.Status508LoopDetected, TrafficResult.ServerError, "The request came back to the proxy: a server address of this site leads to the proxy itself",
                "Request loop", "A server address of this site leads back to the proxy itself. The administrator needs to correct it.");
        }

        if (site.RedirectToHttps && !context.Request.IsHttps && store.Current.Active.HttpsPort is { } port)
        {
            var host = port == 443 ? new HostString(context.Request.Host.Host) : new HostString(context.Request.Host.Host, port);
            // 307 keeps the method and body, and browsers don't remember it if the setting is changed back.
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = UriHelper.BuildAbsolute("https", host, context.Request.PathBase, context.Request.Path, context.Request.QueryString);
            note.Result = TrafficResult.Redirected;
            return Task.CompletedTask;
        }

        return next(context);
    }

    /// <summary>Applies the allow/block rules, server by server.</summary>
    public Task CheckRulesAsync(HttpContext context, RequestDelegate next)
    {
        var rules = store.Current.Active.Rules;
        var proxy = context.GetReverseProxyFeature();
        var note = RequestNote.Of(context);
        var client = ClientOf(context);
        note.Candidates = proxy.AllDestinations;

        RuleResult result;
        if (!rules.DependsOnServer)
        {
            result = rules.Check(client, note.Site, note.Path, "");
        }
        else
        {
            var allowed = new List<DestinationState>();
            result = new RuleResult(Allowed: true, Rule: null);
            foreach (var server in proxy.AllDestinations)
            {
                var forServer = rules.Check(client, note.Site, note.Path, server.DestinationId);
                if (forServer.Allowed)
                {
                    allowed.Add(server);
                }
                else
                {
                    result = forServer;
                }
            }

            if (allowed.Count > 0)
            {
                result = new RuleResult(Allowed: true, Rule: null);
                note.Candidates = allowed;
                proxy.AvailableDestinations = OrAll([.. proxy.AvailableDestinations.Where(allowed.Contains)], allowed);
            }
        }

        return result.Allowed
            ? next(context)
            : Stop(context, StatusCodes.Status403Forbidden, TrafficResult.Blocked, result.Rule ?? "", "Access blocked",
                "This page is blocked by a rule of the network administrator.");
    }

    /// <summary>
    /// If a server can't be reached, sends the request to another one. The visitor only notices a short delay.
    /// </summary>
    public async Task TryServersAsync(HttpContext context, RequestDelegate next)
    {
        if (WindowsSignIn.IsScheme(context.Request.Headers.Authorization))
        {
            await RefuseWindowsSignInAsync(context);
            return;
        }

        if (!ChangesNothing(context.Request.Method) && !HasBody(context))
        {
            // When a server hangs up, HttpClient by itself sends a request without content again, up to three
            // times. That must not happen to one that may change something. Naming the length prevents it.
            context.Request.ContentLength = 0;
        }

        var proxy = context.GetReverseProxyFeature();
        var candidates = RequestNote.Of(context).Candidates;
        var available = proxy.AvailableDestinations;
        var itemsBefore = context.Items.Keys.ToArray();
        var tried = new List<DestinationState>(MaxAttempts);
        while (true)
        {
            await next(context);
            if (proxy.ProxiedDestination is not { } server)
            {
                return;
            }

            tried.Add(server);
            if (tried.Count == MaxAttempts || context.Response.HasStarted || context.RequestAborted.IsCancellationRequested
                || !IsSafeToRepeat(context))
            {
                return;
            }

            DestinationState[] untried = [.. candidates.Except(tried)];
            if (untried.Length == 0)
            {
                return;
            }

            log.LogDebug("{Server} failed; trying another server.", server.DestinationId);

            // Start over with a clean response. YARP also notes the sticky session in Items; forget
            // that too, so the visitor gets a cookie for the server that answers now.
            context.Response.Clear();
            context.Features.Set<IForwarderErrorFeature>(null);
            foreach (var key in context.Items.Keys.Except(itemsBefore).ToArray())
            {
                context.Items.Remove(key);
            }

            proxy.ProxiedDestination = null;
            proxy.AvailableDestinations = OrAll([.. available.Except(tried)], untried);
        }
    }

    public static IPAddress ClientOf(HttpContext context) =>
        AddressRange.Normalize(context.Connection.RemoteIpAddress ?? IPAddress.None);

    private static IReadOnlyList<DestinationState> OrAll(DestinationState[] preferred, IReadOnlyList<DestinationState> all) =>
        preferred.Length > 0 ? preferred : all;

    private static bool IsSafeToRepeat(HttpContext context)
    {
        if (context.Features.Get<IForwarderErrorFeature>() is not { Error: ForwarderError.Request or ForwarderError.RequestTimedOut } error)
        {
            return false;
        }

        if (Failure.NeverConnected(error.Exception))
        {
            return true;
        }

        // The server hung up without an answer. It may have done the work, so only repeat requests that change nothing.
        return Failure.HungUp(error.Exception) && ChangesNothing(context.Request.Method) && !HasBody(context);
    }

    /// <summary>True for methods that only read, so sending such a request twice does no harm.</summary>
    private static bool ChangesNothing(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method) || HttpMethods.IsConnect(method);

    private static bool HasBody(HttpContext context) => context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;

    private Task RefuseWindowsSignInAsync(HttpContext context) =>
        Stop(context, StatusCodes.Status502BadGateway, TrafficResult.ServerError, "Windows sign-in (NTLM or Kerberos) can't pass through the proxy",
            "Windows sign-in is not supported",
            "This site asks for Windows sign-in (NTLM or Kerberos), which can't pass through this proxy. Please tell the administrator.");

    /// <summary>Works out what happened to a request that was sent to a server.</summary>
    private static void Judge(HttpContext context, RequestNote note, IForwarderErrorFeature? error)
    {
        note.Server = context.Features.Get<IReverseProxyFeature>()?.ProxiedDestination?.DestinationId ?? "";
        if (error is null)
        {
            note.Result = context.RequestAborted.IsCancellationRequested ? TrafficResult.VisitorLeft : TrafficResult.Forwarded;
            return;
        }

        if (Failure.ByVisitor(error.Error) || context.RequestAborted.IsCancellationRequested)
        {
            note.Result = TrafficResult.VisitorLeft;
            return;
        }

        note.Result = TrafficResult.ServerError;
        switch (error.Error)
        {
            case ForwarderError.NoAvailableDestinations:
                note.Detail = "All servers of this site are switched off";
                note.Page = ("Site not available", "This site is switched off at the moment. Please try again later.");
                break;
            case ForwarderError.UpgradeActivityTimeout:
                note.Result = TrafficResult.Forwarded;
                note.Detail = "Closed because no data was sent for as long as the site's timeout";
                break;
            case ForwarderError.RequestTimedOut when !Failure.NeverConnected(error.Exception):
                note.Detail = "The server took too long to answer";
                note.Page = ("The site is taking too long", "The server behind this site did not answer in time. Please try again later.");
                break;
            default:
                note.Detail = Failure.Describe(error.Exception);
                note.Page = ("Site not reachable", "The server behind this site can't be reached at the moment. Please try again later.");
                break;
        }
    }

    private static Task Stop(HttpContext context, int status, TrafficResult result, string detail, string title, string text)
    {
        var note = RequestNote.Of(context);
        (note.Result, note.Detail, note.Page) = (result, detail, (title, text));
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    private void ReportLoop(HttpContext context, SiteConfig site)
    {
        var now = time.GetUtcNow();
        if (now - _lastLoopReport > TimeSpan.FromMinutes(1))
        {
            _lastLoopReport = now;
            log.LogError(AppEvents.RequestLoop,
                "A request for {Host} came back to the proxy. One of the server addresses of site {Site} leads to the proxy itself.",
                context.Request.Host, site.Name);
        }
    }

    private static async Task WritePageAsync(HttpContext context, string title, string text)
    {
        var response = context.Response;
        var html = context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var body = Encoding.UTF8.GetBytes(html
            ? $"""
               <!doctype html>
               <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
               <title>{WebUtility.HtmlEncode(title)}</title>
               <style>body{"{"}font:16px/1.5 "Segoe UI",system-ui,sans-serif;max-width:34rem;margin:15vh auto;padding:0 1.5rem;color:#1c2733;background:#fff{"}"}h1{"{"}font-size:1.4rem{"}"}p{"{"}color:#4a5866{"}"}
               @media(prefers-color-scheme:dark){"{"}body{"{"}color:#e6ebf0;background:#14191f{"}"}p{"{"}color:#a9b4c0{"}"}{"}"}</style></head>
               <body><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p><p>Status {response.StatusCode}</p></body></html>
               """
            : $"{title}. {text}\n");
        response.Headers.CacheControl = "no-store";
        response.ContentType = html ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted);
        }
    }
}
