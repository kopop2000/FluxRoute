using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel
{
    private IYoutubePlaybackTelemetryStore? _youtubePlaybackTelemetryStore;
    private DispatcherTimer? _youtubeTelemetryTimer;

    /// <summary>
    /// Сводка реального воспроизведения любого YouTube-видео, открытого в подключённом Chrome.
    /// </summary>
    public string YouTubeTelemetrySummary
    {
        get
        {
            var store = _youtubePlaybackTelemetryStore;
            var telemetry = store?.Current;
            var receivedAt = store?.LastReceivedAt;

            if (telemetry is null || receivedAt is null)
                return "YouTube · ожидание данных из Chrome";

            var age = DateTimeOffset.UtcNow - receivedAt.Value;
            if (age > TimeSpan.FromSeconds(6))
                return $"YouTube · нет свежих данных ({age.TotalSeconds.ToString("0", CultureInfo.CurrentCulture)} с)";

            var state = telemetry.IsPaused ? "пауза"
                : telemetry.IsEnded ? "завершено"
                : "воспроизведение";

            var resolution = telemetry.VideoWidth > 0 && telemetry.VideoHeight > 0
                ? $"{telemetry.VideoWidth}×{telemetry.VideoHeight}"
                : "качество определяется";

            var buffer = telemetry.BufferedAheadSeconds.ToString("0.0", CultureInfo.CurrentCulture);
            var stalls = telemetry.StallCount.ToString(CultureInfo.CurrentCulture);
            var rebuffering = telemetry.RebufferingSeconds.ToString("0.0", CultureInfo.CurrentCulture);
            var startup = telemetry.StartupDelayMilliseconds is { } startupMilliseconds
                ? $" · старт {(startupMilliseconds / 1000).ToString("0.0", CultureInfo.CurrentCulture)} с"
                : string.Empty;
            var frames = telemetry.TotalVideoFrames > 0
                ? $" · пропущено {telemetry.DroppedVideoFrames.ToString("0", CultureInfo.CurrentCulture)}/{telemetry.TotalVideoFrames.ToString("0", CultureInfo.CurrentCulture)} кадров"
                : string.Empty;
            var throughput = telemetry.SegmentBytesPerSecond is { } bytesPerSecond
                ? $" · сегменты {TrafficSpeedFormatter.Format(bytesPerSecond)}"
                : telemetry.SegmentCount > 0
                    ? " · размер сегментов скрыт браузером"
                    : " · новых сегментов нет";
            var protocol = !string.IsNullOrWhiteSpace(telemetry.TransportProtocol)
                && !string.Equals(telemetry.TransportProtocol, "unknown", StringComparison.OrdinalIgnoreCase)
                ? $" · {telemetry.TransportProtocol}"
                : string.Empty;
            var title = string.IsNullOrWhiteSpace(telemetry.VideoTitle)
                ? string.Empty
                : $" · {telemetry.VideoTitle}";

            return $"YouTube{title} · {state} · {resolution} · буфер {buffer} с · зависания {stalls} · повторная загрузка {rebuffering} с{startup}{frames}{throughput}{protocol}";
        }
    }

    private void InitializeYoutubeTelemetry(IYoutubePlaybackTelemetryStore? store)
    {
        if (store is null)
            return;

        _youtubePlaybackTelemetryStore = store;
        _youtubePlaybackTelemetryStore.Updated += OnYoutubeTelemetryUpdated;

        _youtubeTelemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _youtubeTelemetryTimer.Tick += OnYoutubeTelemetryTimerTick;
        _youtubeTelemetryTimer.Start();
    }

    private void OnYoutubeTelemetryUpdated(YoutubePlaybackTelemetry telemetry)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(YouTubeTelemetrySummary));
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        _ = dispatcher.BeginInvoke(
            new Action(() => OnPropertyChanged(nameof(YouTubeTelemetrySummary))),
            DispatcherPriority.Background);
    }

    private void OnYoutubeTelemetryTimerTick(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(YouTubeTelemetrySummary));

    /// <summary>Останавливает обновление сводки и освобождает подписку при завершении FluxRoute.</summary>
    private void DisposeYoutubeTelemetry()
    {
        if (_youtubePlaybackTelemetryStore is not null)
            _youtubePlaybackTelemetryStore.Updated -= OnYoutubeTelemetryUpdated;

        if (_youtubeTelemetryTimer is null)
            return;

        _youtubeTelemetryTimer.Stop();
        _youtubeTelemetryTimer.Tick -= OnYoutubeTelemetryTimerTick;
        _youtubeTelemetryTimer = null;
    }
}
