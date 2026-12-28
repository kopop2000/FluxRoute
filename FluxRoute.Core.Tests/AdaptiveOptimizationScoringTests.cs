using FluxRoute.Core.Models;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class AdaptiveOptimizationScoringTests
{
    [Fact]
    public void NormalizeOptions_RequiresAtLeastThreeFinalistRepetitions()
    {
        var normalized = Zapret2AdaptiveOptimizationService.NormalizeOptions(
            new AdaptiveOptimizationOptions
            {
                FinalistRepetitions = 1
            });

        Assert.Equal(3, normalized.FinalistRepetitions);
    }

    [Fact]
    public void NormalizeOptions_ClampsFinalistRepetitionsToSupportedMaximum()
    {
        var normalized = Zapret2AdaptiveOptimizationService.NormalizeOptions(
            new AdaptiveOptimizationOptions
            {
                FinalistRepetitions = 99
            });

        Assert.Equal(5, normalized.FinalistRepetitions);
    }

    [Fact]
    public void Score_RejectsVideoSegment_WhenPageOrMetadataWasNotVerified()
    {
        var baseline = VerifiedMetrics(1_000_000);
        var pageNotVerified = VerifiedMetrics(2_000_000) with
        {
            YoutubePageSucceeded = false
        };
        var metadataNotVerified = VerifiedMetrics(2_000_000) with
        {
            VideoMetadataSucceeded = false
        };

        Assert.Equal(0, Zapret2AdaptiveOptimizationService.Score(pageNotVerified, baseline));
        Assert.Equal(0, Zapret2AdaptiveOptimizationService.Score(metadataNotVerified, baseline));
    }

    [Fact]
    public void AggregateEvaluation_DoesNotMarkOneOfThreeTrialsAsVerified()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 8,
            Name = "unstable recipe",
            Arguments = ["--lua-desync=multisplit:pos=1,midsld"]
        };
        var baseline = VerifiedMetrics(1_000_000);
        var trials = new[]
        {
            VerifiedMetrics(1_000_000),
            VerifiedMetrics(1_000_000) with { VideoSegmentSucceeded = false },
            VerifiedMetrics(1_000_000) with { YoutubePageSucceeded = false }
        };

        var evaluation = Zapret2AdaptiveOptimizationService.AggregateEvaluation(
            recipe,
            trials,
            baseline);

        Assert.Equal(3, evaluation.Repetitions);
        Assert.Equal(1, evaluation.SuccessfulRepetitions);
        Assert.Equal(1d / 3d, evaluation.Stability, precision: 5);
        Assert.False(evaluation.IsVideoVerified);
        Assert.False(evaluation.Metrics.VideoSegmentSucceeded);
        Assert.True(evaluation.Score > 0);
        Assert.True(evaluation.Score < Zapret2AdaptiveOptimizationService.Score(VerifiedMetrics(1_000_000), baseline));
    }

    [Fact]
    public void AggregateEvaluation_StabilityCountsOnlyCompleteVideoTrials()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 7,
            Name = "test recipe",
            Arguments = ["--lua-desync=fake:repeats=1"]
        };
        var baseline = VerifiedMetrics(1_000_000);
        var trials = new[]
        {
            VerifiedMetrics(1_000_000),
            VerifiedMetrics(1_100_000),
            VerifiedMetrics(5_000_000) with { YoutubePageSucceeded = false }
        };

        var evaluation = Zapret2AdaptiveOptimizationService.AggregateEvaluation(
            recipe,
            trials,
            baseline);

        Assert.Equal(3, evaluation.Repetitions);
        Assert.Equal(2, evaluation.SuccessfulRepetitions);
        Assert.Equal(2d / 3d, evaluation.Stability, precision: 5);
        Assert.True(evaluation.IsVideoVerified);
        Assert.True(evaluation.Metrics.VideoSegmentSucceeded);
        Assert.True(evaluation.Score > 0);
    }

    private static AdaptiveProbeMetrics VerifiedMetrics(double bytesPerSecond) =>
        new()
        {
            VideoId = "M7lc1UVf-VE",
            YoutubePageSucceeded = true,
            YoutubeHttpStatus = 200,
            YoutubeResponseHeadersMilliseconds = 250,
            VideoMetadataSucceeded = true,
            VideoSegmentSucceeded = true,
            VideoSegmentHttpStatus = 206,
            VideoSegmentBytes = 512 * 1024,
            VideoSegmentDurationMilliseconds = 512 * 1024d / bytesPerSecond * 1000,
            VideoSegmentBytesPerSecond = bytesPerSecond,
            SelectedVideoHeight = 1080,
            DnsMilliseconds = 20,
            TcpConnectMilliseconds = 30,
            TransportProtocol = "1.1"
        };
}
