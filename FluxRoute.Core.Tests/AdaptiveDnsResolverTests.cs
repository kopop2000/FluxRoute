using System.Net;
using System.Net.Sockets;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class AdaptiveDnsResolverTests
{
    [Fact]
    public async Task ResolveAsync_UsesSystemDns_WhenItReturnsIpv4Addresses()
    {
        var systemAddress = IPAddress.Parse("142.251.156.4");
        var tcpCalled = false;

        var result = await AdaptiveDnsResolver.ResolveAsync(
            "www.youtube.com",
            CancellationToken.None,
            systemResolver: (_, _) => Task.FromResult(new[] { systemAddress }),
            tcpResolver: (_, _, _) =>
            {
                tcpCalled = true;
                return Task.FromResult(Array.Empty<IPAddress>());
            });

        Assert.Equal(new[] { systemAddress }, result.Addresses);
        Assert.False(result.UsedTcpFallback);
        Assert.Null(result.DnsServer);
        Assert.Equal("system DNS", result.Method);
        Assert.False(tcpCalled);
    }

    [Fact]
    public async Task ResolveAsync_UsesTcpFallback_WhenSystemDnsReturnsNxDomain()
    {
        var systemError = new SocketException((int)SocketError.HostNotFound);
        var tcpCalls = new List<IPAddress>();
        var expectedAddress = IPAddress.Parse("142.251.156.4");

        var result = await AdaptiveDnsResolver.ResolveAsync(
            "www.youtube.com",
            CancellationToken.None,
            systemResolver: (_, _) => Task.FromException<IPAddress[]>(systemError),
            tcpResolver: (_, server, _) =>
            {
                tcpCalls.Add(server);
                return server.Equals(IPAddress.Parse("1.1.1.1"))
                    ? Task.FromResult(new[] { expectedAddress })
                    : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TimedOut));
            });

        Assert.Equal(new[] { IPAddress.Parse("1.1.1.1") }, tcpCalls);
        Assert.Equal(new[] { expectedAddress }, result.Addresses);
        Assert.True(result.UsedTcpFallback);
        Assert.Equal(IPAddress.Parse("1.1.1.1"), result.DnsServer);
        Assert.Equal(SocketError.HostNotFound, result.SystemDnsError);
        Assert.Contains("DNS-over-TCP", result.Method);
    }

    [Fact]
    public async Task ResolveAsync_ReportsSystemAndFallbackFailures_WhenNoResolverCanAnswer()
    {
        var systemError = new SocketException((int)SocketError.HostNotFound);

        var exception = await Assert.ThrowsAsync<AdaptiveDnsResolutionException>(() =>
            AdaptiveDnsResolver.ResolveAsync(
                "www.youtube.com",
                CancellationToken.None,
                systemResolver: (_, _) => Task.FromException<IPAddress[]>(systemError),
                tcpResolver: (_, _, _) =>
                    Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TimedOut))));

        Assert.Same(systemError, exception.InnerException);
        Assert.Contains("HostNotFound", exception.Message);
        Assert.Contains("1.1.1.1", exception.Message);
        Assert.Contains("8.8.8.8", exception.Message);
    }

    [Fact]
    public void ParseAResponse_ReturnsIpv4Address_FromValidDnsTcpResponse()
    {
        const ushort transactionId = 0x1234;
        var query = AdaptiveDnsResolver.BuildQueryPacket("www.youtube.com", transactionId);
        var response = new byte[query.Length + 16];
        query.CopyTo(response, 0);

        response[2] = 0x81; // QR + RD + RA
        response[3] = 0x80; // NOERROR
        response[6] = 0x00;
        response[7] = 0x01; // one answer

        var offset = query.Length;
        response[offset++] = 0xC0; // compressed pointer to QNAME
        response[offset++] = 0x0C;
        response[offset++] = 0x00;
        response[offset++] = 0x01; // A
        response[offset++] = 0x00;
        response[offset++] = 0x01; // IN
        response[offset++] = 0x00;
        response[offset++] = 0x00;
        response[offset++] = 0x00;
        response[offset++] = 0x3C; // TTL 60
        response[offset++] = 0x00;
        response[offset++] = 0x04; // RDLENGTH
        response[offset++] = 142;
        response[offset++] = 251;
        response[offset++] = 156;
        response[offset] = 4;

        var addresses = AdaptiveDnsResolver.ParseAResponse(response, transactionId);

        Assert.Equal(new[] { IPAddress.Parse("142.251.156.4") }, addresses);
    }

    [Fact]
    public void ParseAResponse_RejectsResponseWithMismatchedTransactionId()
    {
        const ushort transactionId = 0x1234;
        var query = AdaptiveDnsResolver.BuildQueryPacket("www.youtube.com", transactionId);
        var response = new byte[query.Length];
        query.CopyTo(response, 0);
        response[2] = 0x81;
        response[3] = 0x80;

        var exception = Assert.Throws<InvalidDataException>(() =>
            AdaptiveDnsResolver.ParseAResponse(response, 0x4321));

        Assert.Contains("ID DNS-ответа", exception.Message);
    }
}
