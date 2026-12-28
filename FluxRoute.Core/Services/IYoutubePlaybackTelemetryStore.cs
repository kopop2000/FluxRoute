using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

/// <summary>
/// Хранит последний проверенный снимок воспроизведения YouTube.
/// </summary>
public interface IYoutubePlaybackTelemetryStore
{
    YoutubePlaybackTelemetry? Current { get; }
    DateTimeOffset? LastReceivedAt { get; }

    event Action<YoutubePlaybackTelemetry>? Updated;

    bool TryAccept(YoutubePlaybackTelemetry telemetry, out string rejectionReason);
}
