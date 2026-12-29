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

        if (refused.Add(client, out var country) is > 0 and var attempts)
        {
            trafficLog.Add(monitor.Add(new TrafficRecord
            {
                Time = time.GetLocalNow(),
                Client = client.ToString(),
                Country = country,
                Scheme = port.Name.ToLowerInvariant(),
                Result = TrafficResult.Refused,
                DenialReason = TrafficDenial.AddressList,
                Detail = attempts == 1 ? "Not in the list of allowed addresses" : $"Not in the list of allowed addresses ({attempts} attempts)",
            }), snapshot.Config.Log.Enabled);
        }
        else
        {
            // Repeated refusals share one log entry per minute, but every attempt counts in the country totals.
            monitor.CountUnloggedRefusal(country);
        }

        connection.Abort();
        return Task.CompletedTask;
    }
}
