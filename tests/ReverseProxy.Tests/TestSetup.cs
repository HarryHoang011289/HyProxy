using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ReverseProxy.Hosting;
using ReverseProxy.Proxying;

namespace ReverseProxy.Tests;

internal static class TestSetup
{
    [ModuleInitializer]
    public static void Initialize()
    {
        // Tests must never inherit a real shared directory from the machine running them.
        Environment.SetEnvironmentVariable("HYPROXY_SYNC_ROLE", null);
        Environment.SetEnvironmentVariable("HYPROXY_SYNC_DIRECTORY", null);
        PortListener.RetryInterval = PortListener.LookInterval = TimeSpan.FromMilliseconds(200);
        ServerHealth.RetryAfter = TimeSpan.FromSeconds(3);
    }
}

/// <summary>
/// Hands out free ports, so tests that run at the same time don't take each other's. The range is below
/// the one from which Windows and Linux pick ports for outgoing connections.
/// </summary>
internal static class TestPorts
{
    private const int BlockSize = 1000;

    /// <summary>Holds the first port of a block. A second test run on this computer then uses another block.</summary>
    private static readonly TcpListener Block = TakeBlock();
    private static int _count;

    public static int Next()
    {
        while (true)
        {
            var port = ((IPEndPoint)Block.LocalEndpoint).Port + 1 + (Interlocked.Increment(ref _count) % (BlockSize - 1));
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, port));
                return port;
            }
            catch (SocketException)
            {
                // Another program uses it.
            }
        }
    }

    private static TcpListener TakeBlock()
    {
        for (var first = 20_000; first < 32_000; first += BlockSize)
        {
            var listener = new TcpListener(IPAddress.Loopback, first);
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException)
            {
                listener.Dispose();
            }
        }

        throw new InvalidOperationException("Too many test runs at the same time.");
    }
}

/// <summary>A clock that only moves when a test says so.</summary>
internal sealed class ManualTime(string start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A folder that is removed after the test.</summary>
internal sealed class TestFolder : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("proxytest-");

    public string Path => _folder.FullName;
    public AppPaths Paths => new(Path);

    public void Dispose() => _folder.Delete(recursive: true);
}
