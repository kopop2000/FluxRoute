using FluxRoute.Core.Models;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

public sealed class YoutubePlaybackTelemetryStoreTests
{
    [Fact]
    public void TryAccept_ValidSnapshot_StoresCurrentTelemetry()
    {
        var store = new YoutubePlaybackTelemetryStore();

        var accepted = store.TryAccept(CreateTelemetry(), out var reason);

        Assert.True(accepted);
        Assert.Empty(reason);
        Assert.NotNull(store.Current);
        Assert.Equal("abcdefghijk", store.Current!.VideoId);
        Assert.NotNull(store.LastReceivedAt);
    }

    [Fact]
    public void TryAccept_UnsupportedSchema_RejectsSnapshot()
    {
        var store = new YoutubePlaybackTelemetryStore();
        var telemetry = CreateTelemetry() with { SchemaVersion = 99 };

        var accepted = store.TryAccept(telemetry, out var reason);

        Assert.False(accepted);
        Assert.Contains("схемы", reason);
        Assert.Null(store.Current);
    }

    [Fact]
    public void TryAccept_NonFiniteBuffer_RejectsSnapshot()
    {
        var store = new YoutubePlaybackTelemetryStore();
        var telemetry = CreateTelemetry() with { BufferedAheadSeconds = double.NaN };

        var accepted = store.TryAccept(telemetry, out var reason);

        Assert.False(accepted);
        Assert.Contains("Числовые", reason);
    }

    [Fact]
    public void TryAccept_OutOfOrderSnapshotForSameFrame_IsRejected()
    {
        var store = new YoutubePlaybackTelemetryStore();
        var first = CreateTelemetry();
        var older = first with { SampledAtUnixMs = first.SampledAtUnixMs - 1 };

        Assert.True(store.TryAccept(first, out _));
        Assert.False(store.TryAccept(older, out var reason));
        Assert.Contains("старее", reason);
    }

    [Fact]
    public void TryAccept_BackgroundTabDoesNotReplaceVisibleFocusedTab()
    {
        var store = new YoutubePlaybackTelemetryStore();
        var focusedTab = CreateTelemetry() with
        {
            TabId = 10,
            FrameId = 0,
            IsTopFrame = true,
            IsVisible = true,
            HasFocus = true
        };
        var backgroundTab = CreateTelemetry() with
        {
            TabId = 11,
            FrameId = 0,
            IsTopFrame = true,
            IsVisible = false,
            HasFocus = false,
            SampledAtUnixMs = focusedTab.SampledAtUnixMs + 1
        };

        Assert.True(store.TryAccept(focusedTab, out _));
        Assert.True(store.TryAccept(backgroundTab, out _));

        Assert.Equal(focusedTab.SessionId, store.Current!.SessionId);
    }

    [Fact]
    public void TryAccept_NewFocusedVisibleTabBecomesCurrent()
    {
        var store = new YoutubePlaybackTelemetryStore();
        var backgroundTab = CreateTelemetry() with
        {
            TabId = 20,
            FrameId = 0,
            IsTopFrame = true,
            IsVisible = false,
            HasFocus = false
        };
        var focusedTab = CreateTelemetry() with
        {
            TabId = 21,
            FrameId = 0,
            IsTopFrame = true,
            IsVisible = true,
            HasFocus = true,
            SampledAtUnixMs = backgroundTab.SampledAtUnixMs + 1
        };

        Assert.True(store.TryAccept(backgroundTab, out _));
        Assert.True(store.TryAccept(focusedTab, out _));

        Assert.Equal(focusedTab.SessionId, store.Current!.SessionId);
    }

    [Fact]
    public void TryAccept_RaisesUpdatedEvent()
    {
        var store = new YoutubePlaybackTelemetryStore();
        YoutubePlaybackTelemetry? received = null;
        store.Updated += telemetry => received = telemetry;
        var expected = CreateTelemetry();

        var accepted = store.TryAccept(expected, out _);

        Assert.True(accepted);
        Assert.Same(expected, received);
    }

    private static YoutubePlaybackTelemetry CreateTelemetry() => new()
    {
        SchemaVersion = 1,
        Type = "youtube.telemetry",
        SessionId = Guid.NewGuid().ToString(),
        VideoId = "abcdefghijk",
        VideoTitle = "Тестовое видео",
        SampledAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        TabId = 1,
        FrameId = 0,
        IsTopFrame = true,
        IsVisible = true,
        HasFocus = true,
        CurrentTimeSeconds = 12.5,
        DurationSeconds = 300,
        BufferedAheadSeconds = 18.2,
        ReadyState = 4,
        NetworkState = 2,
        IsPaused = false,
        IsEnded = false,
        PlaybackRate = 1,
        VideoWidth = 1920,
        VideoHeight = 1080,
        DroppedVideoFrames = 3,
        TotalVideoFrames = 750,
        StallCount = 0,
        RebufferingSeconds = 0,
        StartupDelayMilliseconds = 1300,
        PlaybackErrorCount = 0,
        SegmentBytesPerSecond = 2_400_000,
        SegmentCount = 4,
        TransportProtocol = "h3"
    };
}
