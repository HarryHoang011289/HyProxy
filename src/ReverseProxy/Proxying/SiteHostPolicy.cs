using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using ReverseProxy.Access;
using Yarp.ReverseProxy.Model;

namespace ReverseProxy.Proxying;

/// <summary>
/// Leaves out the sites whose host name doesn't fit a request. ASP.NET Core can do this itself, but gets nested
/// wildcards wrong: with sites for *.example.com and *.dev.example.com, it may send www.example.com to the second.
/// </summary>
internal sealed class SiteHostPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    /// <summary>The key in a route's metadata that holds its host name.</summary>
    public const string HostKey = "host";

    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => true;

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        var host = HostPattern.CanonicalHost(httpContext.Request.Host.Host);
        for (var i = 0; i < candidates.Count; i++)
        {
            var pattern = candidates[i].Endpoint.Metadata.GetMetadata<RouteModel>()?.Config.Metadata?.GetValueOrDefault(HostKey);
            if (pattern is null || !new HostPattern(pattern).Matches(host))
            {
                candidates.SetValidity(i, false);
            }
        }

        return Task.CompletedTask;
    }
}
