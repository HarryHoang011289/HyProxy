using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class TrafficReloadCollection
{
    internal static int Seconds => int.TryParse(Environment.GetEnvironmentVariable("HYPROXY_LOAD_SECONDS"), out var value)
        ? Math.Clamp(value, 3, 300) : 3;

    // A generic 503 (for instance, an unavailable backend) must fail both load tests.
    internal static async Task VerifyReloadAsync(HttpResponseMessage response, CancellationToken token)
    {
        Assert.Equal("Site settings changed. Please try again.\n", await response.Content.ReadAsStringAsync(token));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    internal static double Percentile(int[] latency, int successes, double fraction)
    {
        var remaining = (int)Math.Ceiling(successes * fraction);
        for (var i = 0; i < latency.Length; i++)
        {
            remaining -= latency[i];
            if (remaining <= 0) return i / 10.0;
        }

        throw new InvalidOperationException("Incomplete latency histogram.");
    }
}

[Collection<TrafficReloadCollection>]
public sealed class TrafficReloadTests(ITestOutputHelper output)
{
    // Include the client, proxy, backend and test host in the measurement. Avoid retaining every request.
    [Fact]
    public async Task Sustained_requests_keep_one_policy_during_repeated_reloads()
    {
        var token = TestContext.Current.CancellationToken;
        var seconds = TrafficReloadCollection.Seconds;
        await using var backend = await TestBackend.StartAsync(handler: context =>
            context.Response.WriteAsync(context.Request.Headers["X-Generation"].ToString()));
        backend.RecordRequests = false;
        SiteConfig Site(int generation) => TestProxy.Site("intranet", backend.Address) with
        {
            HealthCheck = new() { Enabled = false },
            RequestHeaders = new Dictionary<string, string> { ["X-Generation"] = generation.ToString() },
            ResponseHeaders = new Dictionary<string, string> { ["X-Generation"] = generation.ToString() },
        };
        await using var proxy = await TestProxy.StartAsync(TestProxy.LoopbackConfig(Site(0)) with
        {
            Log = new() { Enabled = false },
        });
        using var client = proxy.Client();
        var url = proxy.Url("intranet.example.com");
        Assert.Equal("0", await client.GetStringAsync(url, token));
        var latency = new int[10001]; // Tenths of a millisecond, capped at one second.
        var successes = 0;
        var reloading = 0;
        var lastSeen = 0;
        var startMemory = Environment.WorkingSet;
        var peakMemory = startMemory;
        var timer = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource();
        async Task SendAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                using var response = await client.GetAsync(url, token);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    // The route and config may be published a moment apart. No request may mix their headers.
                    await TrafficReloadCollection.VerifyReloadAsync(response, token);
                    Interlocked.Increment(ref reloading);
                    continue;
                }

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync(token);
                Assert.Equal(body, Assert.Single(response.Headers.GetValues("X-Generation")));
                Volatile.Write(ref lastSeen, int.Parse(body));
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Interlocked.Increment(ref latency[Math.Min((int)Math.Ceiling(elapsed * 10), latency.Length - 1)]);
                Interlocked.Increment(ref successes);
            }
        }

        var workers = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync()));
        var generation = 0;
        try
        {
            do
            {
                await Task.Delay(250, token);
                generation++;
                proxy.Change(config => config with { Sites = [Site(generation)] });
                await Eventually.TrueAsync(() => Volatile.Read(ref lastSeen) == generation);
                peakMemory = Math.Max(peakMemory, Environment.WorkingSet);
            } while (timer.Elapsed.TotalSeconds < seconds || generation < 3);
        }
        finally
        {
            await stop.CancelAsync();
            await workers;
        }

        timer.Stop();
        double Percentile(double fraction) => TrafficReloadCollection.Percentile(latency, successes, fraction);

        output.WriteLine($"Loopback: {successes} OK, {reloading} reload responses, {generation} edits, " +
            $"{successes / timer.Elapsed.TotalSeconds:F0} OK/s, p50 {Percentile(.5):F1} ms, p95 {Percentile(.95):F1} ms, " +
            $"test process working set {startMemory / 1048576} MiB at start, {peakMemory / 1048576} MiB sampled peak.");
        Assert.True(successes >= generation);
    }
}
