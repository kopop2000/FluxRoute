using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Services;

/// <summary>
/// Принимает сообщения Chrome Native Messaging через локальный именованный канал Windows.
/// </summary>
public sealed class ChromeTelemetryPipeService : BackgroundService
{
    public const string PipeName = "FluxRoute.YouTubeTelemetry";
    private const int MaximumMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IYoutubePlaybackTelemetryStore _store;
    private readonly ILogger<ChromeTelemetryPipeService> _logger;

    public ChromeTelemetryPipeService(
        IYoutubePlaybackTelemetryStore store,
        ILogger<ChromeTelemetryPipeService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var connected = false;

            try
            {
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.In,
                    PipeOptions.Asynchronous);

                await pipe.ConnectAsync(1500, stoppingToken).ConfigureAwait(false);
                connected = true;
                _logger.LogInformation("Подключён локальный монитор YouTube из Chrome.");

                await ReadTelemetryAsync(pipe, stoppingToken).ConfigureAwait(false);
                _logger.LogInformation("Соединение с монитором YouTube из Chrome закрыто.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (
                exception is IOException
                or TimeoutException)
            {
                if (connected)
                    _logger.LogWarning(exception, "Соединение с монитором YouTube из Chrome прервано.");
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException
                and not OperationCanceledException)
            {
                // Ошибка одного снимка или обработчика подписчика не должна останавливать
                // фоновый сервис телеметрии и весь FluxRoute. Канал будет переподключён.
                _logger.LogError(exception,
                    "Ошибка приёма телеметрии Chrome; канал будет переподключён.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ReadTelemetryAsync(Stream pipe, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var payload = await ReadFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (payload is null)
                return;

            YoutubePlaybackTelemetry? telemetry;
            try
            {
                telemetry = JsonSerializer.Deserialize<YoutubePlaybackTelemetry>(payload, JsonOptions);
            }
            catch (JsonException exception)
            {
                _logger.LogWarning(exception, "Получен некорректный JSON от расширения YouTube Monitor.");
                continue;
            }

            if (telemetry is null)
                continue;

            if (!_store.TryAccept(telemetry, out var reason))
            {
                _logger.LogWarning("Отклонён снимок YouTube Monitor: {Reason}", reason);
                continue;
            }

            _logger.LogDebug(
                "YouTube: video={VideoId}, buffer={BufferSeconds:F1}s, resolution={Width}x{Height}, stalls={Stalls}.",
                telemetry.VideoId,
                telemetry.BufferedAheadSeconds,
                telemetry.VideoWidth,
                telemetry.VideoHeight,
                telemetry.StallCount);
        }
    }

    private static async Task<byte[]?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        var bytesRead = await stream.ReadAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);

        if (bytesRead == 0)
            return null;

        if (bytesRead < sizeof(int))
            await stream.ReadExactlyAsync(header.AsMemory(bytesRead), cancellationToken).ConfigureAwait(false);

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumMessageBytes)
            throw new InvalidDataException($"Недопустимый размер сообщения: {length} байт.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }
}
