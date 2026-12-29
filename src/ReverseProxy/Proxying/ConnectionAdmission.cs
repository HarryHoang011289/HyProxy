using System.Net;
using Microsoft.AspNetCore.Connections;
using ReverseProxy.Access;
using ReverseProxy.Config;
using ReverseProxy.Hosting;
using ReverseProxy.Traffic;

namespace ReverseProxy.Proxying;

internal sealed class ConnectionAdmission(ConfigStore store, TrafficMonitor monitor, TrafficLog trafficLog, RefusedClients refused, TimeProvider time)
{
    /// <summary>Drops connections from addresses that are not in the list, before any encryption or HTTP.</summary>
    public Task AdmitAsync(ConnectionContext connection, ConnectionDelegate next, Port port)
    {
        var client = AddressRange.Normalize((connection.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None);
        var snapshot = store.Current;
        if (snapshot.Active.AllowedClients.Contains(client))
        {
            return next(connection);
        }

        if (refused.Add(client) is > 0 and var attempts)
        {
            trafficLog.Add(monitor.Add(new TrafficRecord
            {
                Time = time.GetLocalNow(),
                Client = client.ToString(),
                Scheme = port.Name.ToLowerInvariant(),
                Result = TrafficResult.Refused,
                Detail = attempts == 1 ? "Not in the list of allowed addresses" : $"Not in the list of allowed addresses ({attempts} attempts)",
            }), snapshot.Config.Log.Enabled);
        }

        connection.Abort();
        return Task.CompletedTask;
    }
}
