namespace FluxRoute.Core.Models;

public enum AdaptiveOptimizationPhase
{
    Idle,
    Preflight,
    Baseline,
    CatalogLoading,
    CandidateScreening,
    FinalistValidation,
    ParameterTuning,
    Finalizing,
    Completed,
    Cancelled,
    Failed
}

public enum AdaptiveLogLevel
{
    Trace,
    Information,
    Warning,
    Error
}

public sealed record Zapret2AdaptiveRecipe
{
    public int Number { get; init; }
    public int Family { get; init; }
    public int Variant { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Processing { get; init; } = string.Empty;
    public string Chain { get; init; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public string? Init { get; init; }
    public bool NeedsTimestamps { get; init; }
    public bool StockTlsPattern { get; init; }
    public bool RequiresActualTlsGuard { get; init; }
    public bool PrefixOnly { get; init; }
    /// <summary>SHA-256 исходной записи в закреплённом каталоге.</summary>
    public string RecipeSha256 { get; init; } = string.Empty;

    /// <summary>
    /// SHA-256 фактически проверенных Init + ordered Arguments для параметрической мутации.
    /// Использует каноническую схему fluxroute-zapret2-mutation-v1.
    /// </summary>
    public string? MutationSha256 { get; init; }

    public bool IsParameterMutation { get; init; }
    public string? MutationDescription { get; init; }

    public string DisplayName => IsParameterMutation
        ? $"{Name} · {MutationDescription}"
        : Name;
}

public sealed record AdaptiveProbeMetrics
{
    public string? VideoId { get; init; }
    public bool YoutubePageSucceeded { get; init; }
    public int? YoutubeHttpStatus { get; init; }
    public double? YoutubeResponseHeadersMilliseconds { get; init; }
    public long YoutubePageBytes { get; init; }
    public bool VideoMetadataSucceeded { get; init; }
    public bool VideoSegmentSucceeded { get; init; }
    public int? VideoSegmentHttpStatus { get; init; }
    public long VideoSegmentBytes { get; init; }
    public double? VideoSegmentDurationMilliseconds { get; init; }
    public double? VideoSegmentBytesPerSecond { get; init; }
    public int? SelectedVideoHeight { get; init; }
    public double? DnsMilliseconds { get; init; }
    public string? DnsResolutionMethod { get; init; }
    public double? TcpConnectMilliseconds { get; init; }
    public double? PingMilliseconds { get; init; }
    public string? TransportProtocol { get; init; }
    public string? FailureStage { get; init; }
    public string? FailureReason { get; init; }
    public string? DiagnosticFilePath { get; init; }
    public string? PreflightLogPath { get; init; }
    public string? EngineLogPath { get; init; }
    public DateTimeOffset CompletedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AdaptiveCandidateEvaluation
{
    public Zapret2AdaptiveRecipe Recipe { get; init; } = new();
    public AdaptiveProbeMetrics Metrics { get; init; } = new();
    public double Score { get; init; }
    public bool IsVideoVerified { get; init; }
    public int Repetitions { get; init; } = 1;
    public int SuccessfulRepetitions { get; init; }
    public double Stability { get; init; }
}

public sealed record AdaptiveOptimizationOptions
{
    public int MaximumCatalogCandidates { get; init; } = 484;
    public int FinalistCount { get; init; } = 5;
    public int FinalistRepetitions { get; init; } = 3;
    public int MaximumParameterMutationsPerFinalist { get; init; } = 8;
    public int SourcePortCount { get; init; } = 32;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(12);
}

public sealed record AdaptiveOptimizationSnapshot
{
    public bool IsRunning { get; init; }
    public AdaptiveOptimizationPhase Phase { get; init; } = AdaptiveOptimizationPhase.Idle;
    public string PhaseText { get; init; } = "Ожидание";
    public string Message { get; init; } = "Подбор ещё не запускался.";
    public int CompletedSteps { get; init; }
    public int TotalSteps { get; init; }
    public string? RunId { get; init; }
    public string? LogDirectory { get; init; }
    public string? LogFilePath { get; init; }
    public double? BestScore { get; init; }
    public string? BestRecipeName { get; init; }
    public string? ResultDirectory { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AdaptiveOptimizationRunResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public string Engine { get; init; } = "Zapret2 / winws2";
    public int InterfaceIndex { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string RunId { get; init; } = string.Empty;
    public string? ResultDirectory { get; init; }
    public string? LogFilePath { get; init; }
    public string? BestRecipePath { get; init; }
    public string? BestArgumentsPath { get; init; }
    public AdaptiveProbeMetrics? BaselineMetrics { get; init; }
    public AdaptiveCandidateEvaluation? BestCandidate { get; init; }
    public Zapret2StartRequest? BestStartRequest { get; init; }
    public IReadOnlyList<AdaptiveCandidateEvaluation> Finalists { get; init; } =
        Array.Empty<AdaptiveCandidateEvaluation>();
    public int CandidatesTested { get; init; }
    public int CandidatesSkipped { get; init; }
    public string Message { get; init; } = string.Empty;
}

public interface IZapret2AdaptiveProbeRunner
{
    Task ValidateEnvironmentAsync(CancellationToken cancellationToken = default);
    Task<int> ResolveActiveInterfaceIndexAsync(CancellationToken cancellationToken = default);
    Task<bool> AreTcpTimestampsEnabledAsync(CancellationToken cancellationToken = default);

    Zapret2StartRequest CreateProductionStartRequest(
        Zapret2AdaptiveRecipe recipe,
        int interfaceIndex,
        string? logPath = null);

    Task<AdaptiveProbeMetrics> MeasureAsync(
        Zapret2AdaptiveRecipe? recipe,
        string? fixedVideoId,
        string runDirectory,
        int interfaceIndex,
        int sourcePortCount,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
