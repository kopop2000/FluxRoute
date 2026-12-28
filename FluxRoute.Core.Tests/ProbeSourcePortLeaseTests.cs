using System.Net;
using System.Net.Sockets;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class ProbeSourcePortLeaseTests
{
    [Fact]
    public async Task DisposingHttpStream_DoesNotReleaseLeasedSourcePort()
    {
        using var lease = new Zapret2AdaptiveProbeRunner.ProbeSourcePortLease(8);
        var socket = lease.Rent();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            await socket.ConnectAsync(listener.LocalEndpoint);
            using var accepted = await listener.AcceptSocketAsync();
            var leasedPort = ((IPEndPoint)socket.LocalEndPoint!).Port;

            using (Zapret2AdaptiveProbeRunner.CreateProbeNetworkStream(socket))
            {
                Assert.True(socket.Connected);
            }

            // SocketsHttpHandler can dispose its NetworkStream after a response. The lease
            // must still own the socket so the exact WinDivert source port stays unavailable.
            Assert.True(socket.Connected);
            Assert.Equal(leasedPort, ((IPEndPoint)socket.LocalEndPoint!).Port);

            using var competingSocket = new Socket(
                AddressFamily.InterNetwork,
                SocketType.Stream,
                ProtocolType.Tcp)
            {
                ExclusiveAddressUse = true
            };

            Assert.Throws<SocketException>(() =>
                competingSocket.Bind(new IPEndPoint(IPAddress.Any, leasedPort)));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void LeaseDispose_ReleasesAllOwnedSockets()
    {
        var lease = new Zapret2AdaptiveProbeRunner.ProbeSourcePortLease(8);
        var socket = lease.Rent();

        Assert.IsType<IPEndPoint>(socket.LocalEndPoint);
        lease.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = socket.LocalEndPoint);
    }
}
