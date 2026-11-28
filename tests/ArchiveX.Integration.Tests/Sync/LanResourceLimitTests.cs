using System.Net.Sockets;
using ArchiveX.Infrastructure.Sync.Lan;
using static ArchiveX.Integration.Tests.Sync.LanTestKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-026): the incoming-connection cap holds under a burst (it is reserved at accept, not counted after registration).
/// Plain TCP clients that never start TLS stand in for a misbehaving device; nothing is sent over a real network.
/// </summary>
[Collection(LanTestGroup.Name)]
public class LanResourceLimitTests
{
    [Fact]
    public async Task A_burst_of_connections_never_holds_more_than_the_cap()
    {
        using var device = await DeviceAsync();
        var endpoint = await ReceiveAsync(device);
        var clients = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
                clients.Add(client);
            }

            var peak = 0;
            for (var i = 0; i < 20; i++)
            {
                peak = Math.Max(peak, device.Lan().IncomingConnections);
                await Task.Delay(25, Ct);
            }

            Assert.InRange(peak, 1, LanSyncService.MaxConnections);
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }

        // Every handler ends (handshake timeout or closed socket) and releases its slot.
        for (var i = 0; i < 200 && device.Lan().IncomingConnections > 0; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal(0, device.Lan().IncomingConnections);

        // Every server-side socket of the session was closed, not just its counter (WSAENOBUFS investigation, Check #2 round 2).
        for (var i = 0; i < 100 && OpenConnectionsOnPort(endpoint.Port) > 0; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal(0, OpenConnectionsOnPort(endpoint.Port));
        await device.Lan().StopReceivingAsync();
    }
}
