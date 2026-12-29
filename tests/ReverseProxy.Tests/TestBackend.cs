using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace ReverseProxy.Tests;

/// <summary>A real web server that stands in for a site behind the proxy.</summary>
internal sealed class TestBackend : IAsyncDisposable
{
    private WebApplication _app = null!;
    private readonly RequestDelegate _handler;

    private TestBackend(string name, RequestDelegate? handler)
    {
        Name = name;
        _handler = handler ?? (context => context.Response.WriteAsync(Name));
    }

    public string Name { get; }
    public required int Port { get; init; }
    public string Address => $"http://127.0.0.1:{Port}";

    /// <summary>Requests that visitors made; health checks are counted separately.</summary>
    public ConcurrentQueue<Received> Requests { get; } = new();
    public bool RecordRequests { get; set; } = true;

    public int HealthChecks;
    public ConcurrentQueue<Received> Probes { get; } = new();

    /// <summary>What health checks get to see.</summary>
    public volatile int HealthStatus = 200;

    public static async Task<TestBackend> StartAsync(string name = "backend", RequestDelegate? handler = null)
    {
        var backend = new TestBackend(name, handler) { Port = TestPorts.Next() };
        await backend.RestartAsync();
        return backend;
    }

    public async Task StopAsync()
    {
        using var now = new CancellationTokenSource();
        await now.CancelAsync();
        await _app.StopAsync(now.Token);
        await _app.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Starts it again on the same port after <see cref="StopAsync"/>.</summary>
    public Task RestartAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(IPAddress.Loopback, Port);
        });
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(async context =>
        {
            if (context.Request.Headers.UserAgent.ToString().Contains("Active Health Check"))
            {
                Probes.Enqueue(new Received(context));
                Interlocked.Increment(ref HealthChecks);
                context.Response.StatusCode = HealthStatus;
                return;
            }

            if (RecordRequests)
            {
                Requests.Enqueue(new Received(context));
            }
            await _handler(context);
        });
        return _app.StartAsync();
    }

    internal sealed class Received(HttpContext context)
    {
        public string Method { get; } = context.Request.Method;
        public string Target { get; } = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        public string Host { get; } = context.Request.Host.Value ?? "";
        public Dictionary<string, string> Headers { get; } = context.Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }
}
