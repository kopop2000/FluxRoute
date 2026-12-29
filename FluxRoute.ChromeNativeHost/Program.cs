using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;

internal static class Program
{
    private const string PipeName = "FluxRoute.YouTubeTelemetry";
    private const int MaximumMessageBytes = 64 * 1024;
    private const int QueueCapacity = 120;

    private static async Task<int> Main()
    {
        using var lifetime = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            lifetime.Cancel();
        };

        try
        {
            // Chrome запускает этот процесс от имени текущего пользователя. Канал доступен
            // только тому же пользователю и не открывает сетевой порт на компьютере.
            await using var pipe = new NamedPipeServerStream(
                PipeName,
                PipeDirection.Out,
                maxNumberOfServerInstances: 5,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            var forwardTask = ForwardToFluxRouteAsync(pipe, queue.Reader, lifetime.Token);
            try
            {
                await ReadChromeMessagesAsync(
                    Console.OpenStandardInput(),
                    Console.OpenStandardOutput(),
                    queue.Writer,
                    lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                queue.Writer.TryComplete();
                lifetime.Cancel();
            }

            try
            {
                await forwardTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Штатное закрытие Native Messaging порта.
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"FluxRoute Chrome Native Host: {exception.Message}")
                .ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task ReadChromeMessagesAsync(
        Stream input,
        Stream output,
        ChannelWriter<byte[]> queue,
        CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];

        while (!cancellationToken.IsCancellationRequested)
        {
            var headerBytes = await input.ReadAsync(header.AsMemory(), cancellationToken)
                .ConfigureAwait(false);

            if (headerBytes == 0)
                break;

            if (headerBytes < sizeof(int))
                await input.ReadExactlyAsync(header.AsMemory(headerBytes), cancellationToken)
                    .ConfigureAwait(false);

            var messageLength = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (messageLength is <= 0 or > MaximumMessageBytes)
                throw new InvalidDataException($"Недопустимый размер Native Messaging сообщения: {messageLength}.");

            var payload = new byte[messageLength];
            await input.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);

            if (!IsTelemetryMessage(payload))
            {
                await WriteChromeMessageAsync(output, new
                {
                    type = "rejected",
                    reason = "unsupported_message"
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // При временно выключенном FluxRoute сохраняем ограниченную очередь последних
            // измерений. Старые снимки отбрасываются, чтобы не применять устаревшие состояния.
            if (!queue.TryWrite(payload))
            {
                await WriteChromeMessageAsync(output, new
                {
                    type = "rejected",
                    reason = "queue_unavailable"
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await WriteChromeMessageAsync(output, new { type = "accepted" }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static bool IsTelemetryMessage(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && string.Equals(type.GetString(), "youtube.telemetry", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task ForwardToFluxRouteAsync(
        NamedPipeServerStream pipe,
        ChannelReader<byte[]> queue,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!pipe.IsConnected)
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await foreach (var payload in queue.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    var header = new byte[sizeof(int)];
                    BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                    await pipe.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                    await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                // FluxRoute мог перезапуститься. Сохраняем Native Messaging порт и ждём
                // следующего локального подключения приложения.
                try
                {
                    if (pipe.IsConnected)
                        pipe.Disconnect();
                }
                catch (InvalidOperationException)
                {
                    // Канал уже отключён.
                }
            }
        }
    }

    private static async Task WriteChromeMessageAsync(
        Stream output,
        object message,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
