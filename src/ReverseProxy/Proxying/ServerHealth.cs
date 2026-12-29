using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ReverseProxy.Hosting;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;

namespace ReverseProxy.Proxying;

/// <summary>
/// Decides which servers are up. Two sources: a regular check of one page on each server, and
/// real requests, which take a server out of use the moment a connection to it fails.
/// </summary>
internal sealed class ServerHealth(IDestinationHealthUpdater updater, ILogger<ServerHealth> log)
    : IActiveHealthCheckPolicy, IPassiveHealthCheckPolicy
{
    public const string PolicyName = "ServerHealth";

    /// <summary>One failed check can be a hiccup; two in a row are not.</summary>
    private const int FailuresUntilDown = 2;

    /// <summary>How long a server gets no requests after a failed connection. Tests shorten it.</summary>
    internal static TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(10);

    private readonly ConditionalWeakTable<DestinationState, Record> _records = new();

    public string Name => PolicyName;

    /// <summary>Called after each round of checks of one site.</summary>
    public void ProbingCompleted(ClusterState cluster, IReadOnlyList<DestinationProbingResult> probingResults)
    {
        var config = cluster.Model.Config;
        var requireSuccess = HealthProbe.RequireSuccess(config);
        var results = new List<NewActiveDestinationHealth>(probingResults.Count);
        foreach (var result in probingResults)
        {
            if (!HealthProbe.IsCurrent(result.Response, config))
            {
                continue;
            }

            var server = result.Destination;
            var record = _records.GetOrCreateValue(server);
            var changed = !HealthProbe.SamePolicy(record.LastProbe, config);
            record.LastProbe = config;
            var problem = FindProblem(result, requireSuccess);
            if (problem is null)
            {
                record.Failures = 0;
                record.Problem = null;
            }
            else
            {
                record.Failures++;
                record.Problem = problem;
            }

            if (result.Response is { } response && WindowsSignIn.IsRequestedBy(response.Headers))
            {
                record.AsksForWindowsSignIn = true;
            }

            // Believe the first result on startup or when checking a different page, host, headers or policy.
            var down = record.Failures >= FailuresUntilDown
                || (record.Failures > 0 && (changed || server.Health.Active != DestinationHealth.Healthy));
            Report(cluster, server, record, down);
            results.Add(new NewActiveDestinationHealth(server, down ? DestinationHealth.Unhealthy : DestinationHealth.Healthy));
        }

        updater.SetActive(cluster, results);
    }

    /// <summary>Called after each request that was sent to a server.</summary>
    public void RequestProxied(HttpContext context, ClusterState cluster, DestinationState destination)
    {
        var error = context.Features.Get<IForwarderErrorFeature>();
        var record = _records.GetOrCreateValue(destination);
        if (error is not null && Failure.NeverConnected(error.Exception))
        {
            record.Problem = Failure.Describe(error.Exception);
            Report(cluster, destination, record, down: true);
            updater.SetPassive(cluster, destination, DestinationHealth.Unhealthy, RetryAfter);
        }
        else if (error is null && record.IsDown && !IsChecked(cluster))
        {
            // Without regular checks, a request that gets through is the only sign that the server is back.
            record.Problem = null;
            Report(cluster, destination, record, down: false);
        }
    }

    /// <summary>What the admin page shows for one server.</summary>
    public ServerState StateOf(DestinationState server)
    {
        var record = _records.GetOrCreateValue(server);
        var down = server.Health.Active == DestinationHealth.Unhealthy || server.Health.Passive == DestinationHealth.Unhealthy;
        var known = down || server.Health.Active == DestinationHealth.Healthy;
        return new ServerState(down ? "down" : known ? "up" : "unknown", down ? record.Problem : null, server.ConcurrentRequestCount, record.AsksForWindowsSignIn);
    }

    /// <returns>True the first time this is noted for the server.</returns>
    public bool NoteWindowsSignIn(DestinationState server) => !Interlocked.Exchange(ref _records.GetOrCreateValue(server).AsksForWindowsSignIn, true);

    private static bool IsChecked(ClusterState cluster) => cluster.Model.Config.HealthCheck?.Active?.Enabled == true;

    private static string? FindProblem(DestinationProbingResult result, bool requireSuccess)
    {
        if (result.Response is not { } response)
        {
            return result.Exception is OperationCanceledException && !Failure.NeverConnected(result.Exception)
                ? "The check page did not answer in time"
                : Failure.Describe(result.Exception);
        }

        var ok = HealthProbe.IsUp(response, requireSuccess);
        return ok ? null : $"The check page answered with status {(int)response.StatusCode}";
    }

    private void Report(ClusterState cluster, DestinationState server, Record record, bool down)
    {
        lock (record)
        {
            if (record.IsDown == down)
            {
                return;
            }

            record.IsDown = down;
        }

        if (down)
        {
            log.LogWarning(AppEvents.ServerDown, "Server {Server} of site {Site} is down. {Problem}.",
                server.DestinationId, cluster.ClusterId, record.Problem);
        }
        else
        {
            log.LogInformation(AppEvents.ServerUp, "Server {Server} of site {Site} is up again.", server.DestinationId, cluster.ClusterId);
        }
    }

    private sealed class Record
    {
        public int Failures;
        public ClusterConfig? LastProbe;
        public string? Problem;
        public bool IsDown;
        public bool AsksForWindowsSignIn;
    }
}

/// <param name="State">"up", "down" or "unknown".</param>
/// <param name="Active">Requests in progress right now.</param>
public sealed record ServerState(string State, string? Problem, int Active, bool AsksForWindowsSignIn);

/// <summary>Checks the servers of a new or changed site at once, not only after the first interval.</summary>
internal sealed class CheckChangedSites(IActiveHealthCheckMonitor monitor) : IClusterChangeListener
{
    public void OnClusterAdded(ClusterState cluster) => Check(cluster);

    public void OnClusterChanged(ClusterState cluster) => Check(cluster);

    public void OnClusterRemoved(ClusterState cluster)
    {
    }

    private void Check(ClusterState cluster)
    {
        // During the start, YARP checks all sites by itself.
        if (monitor.InitialProbeCompleted)
        {
            _ = monitor.CheckHealthAsync([cluster]);
        }
    }
}
