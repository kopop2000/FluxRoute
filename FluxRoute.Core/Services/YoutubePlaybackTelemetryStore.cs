using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

/// <summary>
/// Проверяет входящие сообщения расширения и хранит последнее актуальное состояние плеера.
/// Если YouTube открыт в нескольких вкладках, приоритет получает видимая вкладка с фокусом.
/// </summary>
public sealed class YoutubePlaybackTelemetryStore : IYoutubePlaybackTelemetryStore
{
    private const string ExpectedMessageType = "youtube.telemetry";
    private const int SupportedSchemaVersion = 1;
    private static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SelectionFreshness = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SampleRetention = TimeSpan.FromMinutes(2);

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(int TabId, int FrameId), StoredSample> _latestByFrame = new();
    private YoutubePlaybackTelemetry? _current;
    private DateTimeOffset? _lastReceivedAt;

    private sealed record StoredSample(
        YoutubePlaybackTelemetry Telemetry,
        DateTimeOffset ReceivedAt);

    public YoutubePlaybackTelemetryStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action<YoutubePlaybackTelemetry>? Updated;

    public YoutubePlaybackTelemetry? Current
    {
        get
        {
            lock (_sync)
                return _current;
        }
    }

    public DateTimeOffset? LastReceivedAt
    {
        get
        {
            lock (_sync)
                return _lastReceivedAt;
        }
    }

    public bool TryAccept(YoutubePlaybackTelemetry telemetry, out string rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        rejectionReason = Validate(telemetry);
        if (!string.IsNullOrEmpty(rejectionReason))
            return false;

        var receivedAt = _timeProvider.GetUtcNow();
        YoutubePlaybackTelemetry? notification = null;

        lock (_sync)
        {
            var key = (telemetry.TabId, telemetry.FrameId);
            if (_latestByFrame.TryGetValue(key, out var previous)
                && string.Equals(previous.Telemetry.SessionId, telemetry.SessionId, StringComparison.Ordinal)
                && telemetry.SampledAtUnixMs <= previous.Telemetry.SampledAtUnixMs)
            {
                rejectionReason = "Снимок старее уже принятого состояния этой вкладки.";
                return false;
            }

            _latestByFrame[key] = new StoredSample(telemetry, receivedAt);

            foreach (var expiredKey in _latestByFrame
                .Where(pair => receivedAt - pair.Value.ReceivedAt > SampleRetention)
                .Select(pair => pair.Key)
                .ToArray())
            {
                _latestByFrame.Remove(expiredKey);
            }

            var selected = _latestByFrame.Values
                .Where(sample => receivedAt - sample.ReceivedAt <= SelectionFreshness)
                .OrderByDescending(sample => sample.Telemetry.IsVisible)
                .ThenByDescending(sample => sample.Telemetry.HasFocus)
                .ThenByDescending(sample => sample.Telemetry.IsTopFrame)
                .ThenByDescending(sample => sample.ReceivedAt)
                .FirstOrDefault();

            if (selected is not null
                && (!ReferenceEquals(_current, selected.Telemetry)
                    || _lastReceivedAt != selected.ReceivedAt))
            {
                _current = selected.Telemetry;
                _lastReceivedAt = selected.ReceivedAt;
                notification = selected.Telemetry;
            }
        }

        if (notification is not null)
            Updated?.Invoke(notification);

        return true;
    }

    private string Validate(YoutubePlaybackTelemetry telemetry)
    {
        if (telemetry.SchemaVersion != SupportedSchemaVersion)
            return "Неподдерживаемая версия схемы телеметрии.";

        if (!string.Equals(telemetry.Type, ExpectedMessageType, StringComparison.Ordinal))
            return "Неизвестный тип сообщения.";

        if (!Guid.TryParse(telemetry.SessionId, out _))
            return "Идентификатор сессии имеет неверный формат.";

        if (!IsValidVideoId(telemetry.VideoId))
            return "Идентификатор видео содержит недопустимые символы.";

        if (telemetry.VideoTitle is null || telemetry.VideoTitle.Length > 256)
            return "Название видео слишком длинное или отсутствует.";

        if (telemetry.TabId < -1 || telemetry.FrameId < -1)
            return "Идентификаторы вкладки или фрейма имеют недопустимое значение.";

        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var skew = (long)AllowedClockSkew.TotalMilliseconds;
        if (telemetry.SampledAtUnixMs <= 0
            || telemetry.SampledAtUnixMs < now - skew
            || telemetry.SampledAtUnixMs > now + skew)
        {
            return "Время снимка находится вне допустимого интервала.";
        }

        if (!IsInRange(telemetry.CurrentTimeSeconds, 0, 10_000_000)
            || !IsInRange(telemetry.DurationSeconds, 0, 10_000_000)
            || !IsInRange(telemetry.BufferedAheadSeconds, 0, 900)
            || !IsInRange(telemetry.PlaybackRate, 0, 16)
            || !IsInRange(telemetry.DroppedVideoFrames, 0, 1_000_000_000)
            || !IsInRange(telemetry.TotalVideoFrames, 0, 1_000_000_000)
            || !IsInRange(telemetry.RebufferingSeconds, 0, 86_400))
        {
            return "Числовые показатели телеметрии выходят за допустимые пределы.";
        }

        if (telemetry.ReadyState is < 0 or > 4
            || telemetry.NetworkState is < 0 or > 3
            || telemetry.VideoWidth is < 0 or > 16_384
            || telemetry.VideoHeight is < 0 or > 16_384
            || telemetry.StallCount is < 0 or > 1_000_000
            || telemetry.PlaybackErrorCount is < 0 or > 1_000_000
            || telemetry.SegmentCount is < 0 or > 10_000)
        {
            return "Счётчики или параметры видеоплеера выходят за допустимые пределы.";
        }

        if (telemetry.StartupDelayMilliseconds is { } startup
            && !IsInRange(startup, 0, 600_000))
        {
            return "Задержка старта видео выходит за допустимые пределы.";
        }

        if (telemetry.SegmentBytesPerSecond is { } throughput
            && !IsInRange(throughput, 0, 2_000_000_000))
        {
            return "Оценка скорости сегментов выходит за допустимые пределы.";
        }

        if (telemetry.TransportProtocol is null || telemetry.TransportProtocol.Length > 24)
            return "Название сетевого протокола слишком длинное или отсутствует.";

        return string.Empty;
    }

    private static bool IsValidVideoId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64)
            return false;

        return string.Equals(value, "unknown", StringComparison.Ordinal)
            || value.All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    }

    private static bool IsInRange(double value, double minimum, double maximum) =>
        double.IsFinite(value) && value >= minimum && value <= maximum;
}
