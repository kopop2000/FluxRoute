namespace FluxRoute.Core.Models;

/// <summary>
/// Один снимок состояния HTML-видеоплеера YouTube, переданный локальным расширением Chrome.
/// Модель не содержит URL страницы, cookies, заголовки запросов или содержимое видео.
/// </summary>
public sealed record YoutubePlaybackTelemetry
{
    public int SchemaVersion { get; init; }
    public string Type { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string VideoId { get; init; } = string.Empty;
    public string VideoTitle { get; init; } = string.Empty;
    public long SampledAtUnixMs { get; init; }
    public int TabId { get; init; } = -1;
    public int FrameId { get; init; } = -1;
    public bool IsTopFrame { get; init; }
    public bool IsVisible { get; init; }
    public bool HasFocus { get; init; }
    public double CurrentTimeSeconds { get; init; }
    public double DurationSeconds { get; init; }
    public double BufferedAheadSeconds { get; init; }
    public int ReadyState { get; init; }
    public int NetworkState { get; init; }
    public bool IsPaused { get; init; }
    public bool IsEnded { get; init; }
    public double PlaybackRate { get; init; }
    public int VideoWidth { get; init; }
    public int VideoHeight { get; init; }
    public double DroppedVideoFrames { get; init; }
    public double TotalVideoFrames { get; init; }
    public int StallCount { get; init; }
    public double RebufferingSeconds { get; init; }
    public double? StartupDelayMilliseconds { get; init; }
    public int PlaybackErrorCount { get; init; }
    public double? SegmentBytesPerSecond { get; init; }
    public int SegmentCount { get; init; }
    public string TransportProtocol { get; init; } = "unknown";
}
