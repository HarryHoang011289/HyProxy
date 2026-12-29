using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.Model;

namespace ReverseProxy.Proxying;

/// <summary>Picks the first server in the list that is up. The others are standbys.</summary>
internal sealed class FirstAvailablePolicy : ILoadBalancingPolicy
{
    public const string PolicyName = "FirstAvailable";
    public const string PositionKey = "position";

    public string Name => PolicyName;

    public DestinationState? PickDestination(HttpContext context, ClusterState cluster, IReadOnlyList<DestinationState> availableDestinations) =>
        availableDestinations.MinBy(Position);

    private static int Position(DestinationState server) =>
        server.Model.Config.Metadata?.GetValueOrDefault(PositionKey) is { } position ? int.Parse(position) : int.MaxValue;
}
