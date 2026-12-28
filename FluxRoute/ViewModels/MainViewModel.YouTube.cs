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
            var throughput = telemetry.SegmentBytesPerSecond is { } bytesPerSecond
                ? $" · сегменты {TrafficSpeedFormatter.Format(bytesPerSecond)}"
                : " · скорость сегментов скрыта браузером";

            return $"YouTube · {state} · {resolution} · буфер {buffer} с · зависания {stalls}{throughput}";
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
