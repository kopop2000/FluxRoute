using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FluxRoute.Services;

internal sealed record AdaptiveDnsResolution(
    IPAddress[] Addresses,
    bool UsedTcpFallback,
    IPAddress? DnsServer,
    SocketError? SystemDnsError)
{
    public string Method => UsedTcpFallback
        ? $"DNS-over-TCP via {DnsServer} (system DNS: {SystemDnsError})"
        : "system DNS";
}

internal sealed class AdaptiveDnsResolutionException : IOException
{
    public AdaptiveDnsResolutionException(
        string host,
        SocketException systemDnsError,
        string fallbackErrors)
        : base(
            $"Системный DNS вернул {systemDnsError.SocketErrorCode} для «{host}»; " +
            $"резервные DNS-over-TCP запросы к 1.1.1.1:53 и 8.8.8.8:53 не удались. " +
            fallbackErrors,
            systemDnsError)
    {
    }
}

/// <summary>
/// Разрешает IPv4-адреса обычным системным DNS. Если DNS вернул HostNotFound/NoData/TryAgain,
/// повторяет A-запросы к Cloudflare и Google DNS по TCP, обходя повреждённый UDP DNS-ответ.
/// </summary>
internal static class AdaptiveDnsResolver
{
    private static readonly IPAddress[] TcpResolvers =
    [
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8")
    ];

    private static readonly TimeSpan ResolverTimeout = TimeSpan.FromSeconds(2);
    private static int _transactionId = Random.Shared.Next(1, ushort.MaxValue);

    internal static async Task<AdaptiveDnsResolution> ResolveAsync(
        string host,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<IPAddress[]>>? systemResolver = null,
        Func<string, IPAddress, CancellationToken, Task<IPAddress[]>>? tcpResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        systemResolver ??= static (name, token) => Dns.GetHostAddressesAsync(name, token);
        tcpResolver ??= QueryAOverTcpAsync;

        SocketException systemDnsError;
        try
        {
            var addresses = FilterIPv4(
                await systemResolver(host, cancellationToken).ConfigureAwait(false));
            if (addresses.Length > 0)
            {
                return new AdaptiveDnsResolution(
                    addresses,
                    UsedTcpFallback: false,
                    DnsServer: null,
                    SystemDnsError: null);
            }

            systemDnsError = new SocketException((int)SocketError.NoData);
        }
        catch (SocketException exception) when (IsNameResolutionError(exception))
        {
            systemDnsError = exception;
        }

        var fallbackErrors = new List<string>(TcpResolvers.Length);
        foreach (var resolver in TcpResolvers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var addresses = FilterIPv4(
                    await tcpResolver(host, resolver, cancellationToken).ConfigureAwait(false));
                if (addresses.Length > 0)
                {
                    return new AdaptiveDnsResolution(
                        addresses,
                        UsedTcpFallback: true,
                        DnsServer: resolver,
                        SystemDnsError: systemDnsError.SocketErrorCode);
                }

                fallbackErrors.Add($"{resolver}: DNS A-ответ не содержит IPv4-адресов.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                fallbackErrors.Add($"{resolver}: истекло время ожидания DNS-over-TCP.");
            }
            catch (Exception exception) when (
                exception is SocketException or IOException or TimeoutException)
            {
                fallbackErrors.Add($"{resolver}: {LimitText(exception.Message, 180)}");
            }
        }

        throw new AdaptiveDnsResolutionException(
            host,
            systemDnsError,
            string.Join("; ", fallbackErrors));
    }

    internal static byte[] BuildQueryPacket(string host, ushort transactionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var asciiHost = new IdnMapping().GetAscii(host.Trim().TrimEnd('.'));
        if (asciiHost.Length is 0 or > 253)
            throw new ArgumentException("DNS-имя имеет недопустимую длину.", nameof(host));

        using var packet = new MemoryStream(12 + asciiHost.Length + 6);
        Span<byte> header = stackalloc byte[12];
        header.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], transactionId);
        header[2] = 0x01; // Recursion Desired
        header[3] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(4, 2), 1); // QDCOUNT
        packet.Write(header);

        foreach (var label in asciiHost.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                throw new ArgumentException("DNS-имя содержит недопустимую метку.", nameof(host));

            packet.WriteByte((byte)bytes.Length);
            packet.Write(bytes);
        }

        packet.WriteByte(0); // End of QNAME
        Span<byte> questionTail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(questionTail[..2], 1); // A
        BinaryPrimitives.WriteUInt16BigEndian(questionTail.Slice(2, 2), 1); // IN
        packet.Write(questionTail);
        return packet.ToArray();
    }

    internal static IPAddress[] ParseAResponse(ReadOnlySpan<byte> response, ushort transactionId)
    {
        if (response.Length < 12)
            throw new InvalidDataException("DNS-over-TCP вернул слишком короткий DNS-пакет.");

        if (BinaryPrimitives.ReadUInt16BigEndian(response[..2]) != transactionId)
            throw new InvalidDataException("ID DNS-ответа не совпадает с ID запроса.");

        var flags = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(2, 2));
        if ((flags & 0x8000) == 0)
            throw new InvalidDataException("Пакет DNS не отмечен как ответ.");
        if ((flags & 0x0200) != 0)
            throw new InvalidDataException("DNS-over-TCP вернул усечённый ответ.");

        var responseCode = flags & 0x000F;
        if (responseCode == 3)
            throw new SocketException((int)SocketError.HostNotFound);
        if (responseCode != 0)
            throw new IOException($"DNS-сервер вернул код ответа {responseCode}.");

        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(4, 2));
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(6, 2));
        var offset = 12;

        for (var index = 0; index < questionCount; index++)
        {
            offset = SkipName(response, offset);
            EnsureRemaining(response, offset, 4);
            offset += 4; // QTYPE + QCLASS
        }

        var addresses = new List<IPAddress>();
        for (var index = 0; index < answerCount; index++)
        {
            offset = SkipName(response, offset);
            EnsureRemaining(response, offset, 10);

            var type = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset, 2));
            var recordClass = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 2, 2));
            var dataLength = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 8, 2));
            offset += 10;
            EnsureRemaining(response, offset, dataLength);

            if (type == 1 && recordClass == 1 && dataLength == 4)
                addresses.Add(new IPAddress(response.Slice(offset, 4)));

            offset += dataLength;
        }

        if (addresses.Count == 0)
            throw new SocketException((int)SocketError.NoData);

        return addresses.Distinct().ToArray();
    }

    private static async Task<IPAddress[]> QueryAOverTcpAsync(
        string host,
        IPAddress resolver,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ResolverTimeout);
        var token = timeoutSource.Token;

        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            await socket.ConnectAsync(new IPEndPoint(resolver, 53), token).ConfigureAwait(false);

            var transactionId = unchecked((ushort)Interlocked.Increment(ref _transactionId));
            var query = BuildQueryPacket(host, transactionId);
            var framedQuery = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framedQuery.AsSpan(0, 2), (ushort)query.Length);
            query.CopyTo(framedQuery, 2);

            await SendAllAsync(socket, framedQuery, token).ConfigureAwait(false);

            var lengthPrefix = new byte[2];
            await ReceiveExactAsync(socket, lengthPrefix, token).ConfigureAwait(false);
            var responseLength = BinaryPrimitives.ReadUInt16BigEndian(lengthPrefix);
            if (responseLength < 12)
                throw new InvalidDataException("DNS-over-TCP вернул недопустимую длину ответа.");

            var response = new byte[responseLength];
            await ReceiveExactAsync(socket, response, token).ConfigureAwait(false);
            return ParseAResponse(response, transactionId);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"DNS-over-TCP к {resolver}:53 не ответил за {ResolverTimeout.TotalSeconds:0} с.", exception);
        }
    }

    private static async Task SendAllAsync(
        Socket socket,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        while (!data.IsEmpty)
        {
            var sent = await socket.SendAsync(data, SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
            if (sent <= 0)
                throw new IOException("DNS TCP-соединение закрылось во время отправки запроса.");

            data = data[sent..];
        }
    }

    private static async Task ReceiveExactAsync(
        Socket socket,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var received = await socket.ReceiveAsync(
                buffer[offset..],
                SocketFlags.None,
                cancellationToken).ConfigureAwait(false);
            if (received <= 0)
                throw new EndOfStreamException("DNS TCP-соединение закрылось до получения полного ответа.");

            offset += received;
        }
    }

    private static int SkipName(ReadOnlySpan<byte> packet, int offset)
    {
        while (true)
        {
            EnsureRemaining(packet, offset, 1);
            var labelLength = packet[offset];

            if ((labelLength & 0xC0) == 0xC0)
            {
                EnsureRemaining(packet, offset, 2);
                var pointer = ((labelLength & 0x3F) << 8) | packet[offset + 1];
                if (pointer >= packet.Length)
                    throw new InvalidDataException("DNS-ответ содержит недопустимый compression pointer.");

                return offset + 2;
            }

            if ((labelLength & 0xC0) != 0)
                throw new InvalidDataException("DNS-ответ содержит недопустимую метку имени.");

            offset++;
            if (labelLength == 0)
                return offset;

            EnsureRemaining(packet, offset, labelLength);
            offset += labelLength;
        }
    }

    private static void EnsureRemaining(ReadOnlySpan<byte> data, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset > data.Length - count)
            throw new InvalidDataException("DNS-ответ содержит неполную запись.");
    }

    private static IPAddress[] FilterIPv4(IEnumerable<IPAddress> addresses) =>
        addresses
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Distinct()
            .ToArray();

    private static bool IsNameResolutionError(SocketException exception) =>
        exception.SocketErrorCode is SocketError.HostNotFound
            or SocketError.NoData
            or SocketError.TryAgain;

    private static string LimitText(string value, int maximumLength)
    {
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength] + "…";
    }
}
