using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Services;

/// <summary>
/// Полный последовательный цикл автономного подбора: baseline, каталог, повторная проверка,
/// настройка допустимых параметров и финальное подтверждение лучшего рецепта.
/// </summary>
public sealed class Zapret2AdaptiveOptimizationService : IZapret2AdaptiveOptimizationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object _sync = new();
    private readonly IZapret2AdaptiveProbeRunner _probeRunner;
    private readonly Zapret2RecipeCatalog _catalog;
    private readonly ILogger<Zapret2AdaptiveOptimizationService> _logger;
    private AdaptiveOptimizationSnapshot _current = new();
    private CancellationTokenSource? _activeCancellation;
    private Task<AdaptiveOptimizationRunResult>? _activeRunTask;
    private TaskCompletionSource<Task<AdaptiveOptimizationRunResult>>? _activeRunCompletion;
    private AdaptiveOptimizationRunResult? _lastSuccessfulRun;
    private AdaptiveOptimizationRunResult? _latestRun;

    public Zapret2AdaptiveOptimizationService(
        IZapret2AdaptiveProbeRunner probeRunner,
        Zapret2RecipeCatalog catalog,
        ILogger<Zapret2AdaptiveOptimizationService> logger)
    {
        _probeRunner = probeRunner ?? throw new ArgumentNullException(nameof(probeRunner));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _latestRun = LoadLatestRun();
        _lastSuccessfulRun = _latestRun is { Success: true } ? _latestRun : LoadLastSuccessfulRun();
        if (_latestRun is not null)
        {
            _logger.LogInformation(
                "Восстановлен последний запуск YouTube Adaptive Lab {RunId}; success={Success}.",
                _latestRun.RunId,
                _latestRun.Success);
        }
    }

    public event Action<AdaptiveOptimizationSnapshot>? Updated;

    public AdaptiveOptimizationRunResult? LastSuccessfulRun
    {
        get
        {
            lock (_sync)
                return _lastSuccessfulRun;
        }
    }

    public AdaptiveOptimizationRunResult? LatestRun
    {
        get
        {
            lock (_sync)
                return _latestRun;
        }
    }

    public async Task<Zapret2StartRequest> CreateStartRequestAsync(
        Zapret2AdaptiveRecipe recipe,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        await _probeRunner.ValidateEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        if (recipe.NeedsTimestamps)
        {
            var timestampsEnabled = await _probeRunner
                .AreTcpTimestampsEnabledAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!timestampsEnabled)
            {
                throw new InvalidOperationException(
                    "Этот профиль требует TCP timestamps, но сейчас Windows не разрешает их использование. Параметры системы не менялись.");
            }
        }

        var interfaceIndex = await _probeRunner
            .ResolveActiveInterfaceIndexAsync(cancellationToken)
            .ConfigureAwait(false);
        return _probeRunner.CreateProductionStartRequest(
            recipe,
            interfaceIndex,
            logPath: null);
    }

    public AdaptiveOptimizationSnapshot Current
    {
        get
        {
            lock (_sync)
                return _current;
        }
    }

    public async Task<AdaptiveOptimizationRunResult> StartAsync(
        AdaptiveOptimizationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource linked;
        TaskCompletionSource<Task<AdaptiveOptimizationRunResult>> completion;

        lock (_sync)
        {
            if (_activeRunTask is not null || _activeRunCompletion is not null)
            {
                return new AdaptiveOptimizationRunResult
                {
                    Success = false,
                    Message = "Подбор уже выполняется или ещё завершает очистку тестовых процессов."
                };
            }

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            completion = new TaskCompletionSource<Task<AdaptiveOptimizationRunResult>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _activeCancellation = linked;
            _activeRunCompletion = completion;
        }

        var runTask = RunCoreAsync(NormalizeOptions(options), linked.Token);
        lock (_sync)
        {
            _activeRunTask = runTask;
            completion.TrySetResult(runTask);
        }

        try
        {
            return await runTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, linked))
                    _activeCancellation = null;
                if (ReferenceEquals(_activeRunTask, runTask))
                    _activeRunTask = null;
                if (ReferenceEquals(_activeRunCompletion, completion))
                    _activeRunCompletion = null;
            }

            linked.Dispose();
        }
    }

    public async Task CancelAsync()
    {
        CancellationTokenSource? cancellation;
        Task<AdaptiveOptimizationRunResult>? runTask;
        Task<Task<AdaptiveOptimizationRunResult>>? runCompletion;

        lock (_sync)
        {
            cancellation = _activeCancellation;
            runTask = _activeRunTask;
            runCompletion = _activeRunCompletion?.Task;
        }

        if (cancellation is not null && !cancellation.IsCancellationRequested)
            cancellation.Cancel();

        // Если закрытие пришло в узкое окно между созданием CTS и публикацией Task,
        // ждём публикации, а затем — полного завершения finally в ProbeRunner.
        if (runTask is null && runCompletion is not null)
            runTask = await runCompletion.ConfigureAwait(false);

        if (runTask is not null)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Ошибка при ожидании остановки YouTube Adaptive Lab.");
            }
        }
    }

    private async Task<AdaptiveOptimizationRunResult> RunCoreAsync(
        AdaptiveOptimizationOptions options,
        CancellationToken cancellationToken)
    {
        var runId = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss")
            + "_" + Guid.NewGuid().ToString("N")[..8];
        var resultDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-results",
            runId);
        Directory.CreateDirectory(resultDirectory);

        await using var journal = AdaptiveOptimizationJournal.Create(runId);
        var logPath = journal.TextLogPath;
        var latestRunPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-results",
            "latest-run.json");
        AdaptiveProbeMetrics? baseline = null;
        var baselineVerifiedRepetitions = 0;
        var candidatesTested = 0;
        var candidatesSkipped = 0;
        var completedSteps = 0;
        var totalSteps = 3;

        Publish(new AdaptiveOptimizationSnapshot
        {
            IsRunning = true,
            Phase = AdaptiveOptimizationPhase.Preflight,
            PhaseText = "Проверка окружения",
            Message = "Проверяю Zapret2, WinDivert и сетевой интерфейс.",
            RunId = runId,
            LogDirectory = journal.DirectoryPath,
            LogFilePath = logPath,
            ResultDirectory = resultDirectory,
            CompletedSteps = 0,
            TotalSteps = totalSteps
        });

        try
        {
            var latestRunMarker = new AdaptiveOptimizationRunResult
            {
                Success = false,
                RunId = runId,
                ResultDirectory = resultDirectory,
                LogFilePath = logPath,
                Message = "Подбор выполняется или последний запуск не подтвердил профиль."
            };
            await PersistLatestRunAsync(latestRunMarker, latestRunPath, cancellationToken)
                .ConfigureAwait(false);

            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Preflight,
                AdaptiveLogLevel.Information, "RUN_START",
                "Запущен автономный подбор YouTube-стратегии Zapret2.",
                new Dictionary<string, object?>
                {
                    ["options"] = options,
                    ["catalogue"] = "Igareck Golden/Silver 20261023_public_v1",
                    ["isolation"] = "Последовательные пробы через выделенные TCP source ports и точный WinDivert raw filter."
                }, cancellationToken).ConfigureAwait(false);

            await _probeRunner.ValidateEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Preflight,
                AdaptiveLogLevel.Information, "ENGINE_READY",
                "Найден комплект Zapret2/winws2 и проверено отсутствие других DPI-процессов.",
                null, cancellationToken).ConfigureAwait(false);

            var interfaceIndex = await _probeRunner
                .ResolveActiveInterfaceIndexAsync(cancellationToken)
                .ConfigureAwait(false);
            var timestampsEnabled = await _probeRunner
                .AreTcpTimestampsEnabledAsync(cancellationToken)
                .ConfigureAwait(false);

            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Preflight,
                AdaptiveLogLevel.Information, "ENVIRONMENT_READY",
                "Определён сетевой интерфейс; состояние TCP timestamps проверено.",
                new Dictionary<string, object?>
                {
                    ["interfaceIndex"] = interfaceIndex,
                    ["tcpTimestampsEnabled"] = timestampsEnabled,
                    ["note"] = "Системные сетевые настройки Windows автоматически не изменяются."
                }, cancellationToken).ConfigureAwait(false);

            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.CatalogLoading,
                PhaseText = "Загрузка каталога",
                Message = "Загружаю и проверяю 484 готовых Lua-рецепта.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps
            });

            var cataloguePath = Path.Combine(
                AppContext.BaseDirectory,
                "Resources",
                "Zapret2",
                "igareck-catalogue.json");
            var catalogue = await _catalog.LoadAsync(cataloguePath, cancellationToken)
                .ConfigureAwait(false);
            var scanSeed = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var scanOrder = catalogue.ToArray();
            var scanRandom = new Random(scanSeed);
            for (var index = scanOrder.Length - 1; index > 0; index--)
            {
                var swapIndex = scanRandom.Next(index + 1);
                (scanOrder[index], scanOrder[swapIndex]) = (scanOrder[swapIndex], scanOrder[index]);
            }

            var recipes = scanOrder
                .Take(options.MaximumCatalogCandidates)
                .ToArray();
            scanOrder = recipes;

            totalSteps = 3 + recipes.Length;

            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.CatalogLoading,
                AdaptiveLogLevel.Information, "CATALOG_LOADED",
                "Каталог загружен; рецепты с неподдерживаемыми дополнительными Lua-модулями исключены.",
                new Dictionary<string, object?>
                {
                    ["cataloguePath"] = cataloguePath,
                    ["availableRecipes"] = catalogue.Count,
                    ["scheduledRecipes"] = recipes.Length,
                    ["scanOrder"] = "Seeded Fisher-Yates shuffle",
                    ["scanSeed"] = scanSeed,
                    ["timestampDependentRecipes"] = recipes.Count(recipe => recipe.NeedsTimestamps),
                    ["unsupportedRecipesSkipped"] = 484 - catalogue.Count
                }, cancellationToken).ConfigureAwait(false);

            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.Baseline,
                PhaseText = "Исходное соединение",
                Message = "Измеряю YouTube без тестовой стратегии.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps
            });

            var baselineTrials = new List<AdaptiveProbeMetrics>(3);
            string? baselineVideoId = null;
            for (var baselineIndex = 0; baselineIndex < 3; baselineIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var trial = await _probeRunner.MeasureAsync(
                    recipe: null,
                    fixedVideoId: baselineVideoId,
                    runDirectory: resultDirectory,
                    interfaceIndex,
                    options.SourcePortCount,
                    options.RequestTimeout,
                    cancellationToken).ConfigureAwait(false);

                baselineTrials.Add(trial);
                if (string.IsNullOrWhiteSpace(baselineVideoId)
                    && !string.IsNullOrWhiteSpace(trial.VideoId))
                {
                    baselineVideoId = trial.VideoId;
                }

                completedSteps++;

                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Baseline,
                    trial.VideoSegmentSucceeded ? AdaptiveLogLevel.Information : AdaptiveLogLevel.Warning,
                    "BASELINE_REPETITION",
                    $"Исходный замер {baselineIndex + 1}/3 завершён.",
                    MetricsDetails(trial), cancellationToken).ConfigureAwait(false);

                if (string.Equals(trial.FailureStage, "CompetingEngine", StringComparison.Ordinal)
                    || string.Equals(trial.FailureStage, "EngineMissing", StringComparison.Ordinal)
                    || string.Equals(trial.FailureStage, "DnsResolution", StringComparison.Ordinal))
                    break;

                Publish(new AdaptiveOptimizationSnapshot
                {
                    IsRunning = true,
                    Phase = AdaptiveOptimizationPhase.Baseline,
                    PhaseText = "Исходное соединение",
                    Message = $"Исходные измерения: {baselineTrials.Count}/3.",
                    RunId = runId,
                    LogDirectory = journal.DirectoryPath,
                    LogFilePath = logPath,
                    ResultDirectory = resultDirectory,
                    CompletedSteps = completedSteps,
                    TotalSteps = totalSteps
                });
            }

            baselineVerifiedRepetitions = baselineTrials.Count(IsVerifiedVideoTrial);
            baseline = AggregateMetrics(baselineTrials);
            if (baselineVerifiedRepetitions < 2)
            {
                baseline = baseline with
                {
                    VideoSegmentSucceeded = false,
                    VideoSegmentBytesPerSecond = null
                };
            }

            var baselineEnvironmentFailure = baselineTrials.FirstOrDefault(trial =>
                string.Equals(trial.FailureStage, "CompetingEngine", StringComparison.Ordinal)
                || string.Equals(trial.FailureStage, "EngineMissing", StringComparison.Ordinal));

            if (baselineEnvironmentFailure is not null)
            {
                var environmentError = baselineEnvironmentFailure.FailureReason
                    ?? "Не удалось подготовить безопасную изолированную проверку.";
                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Baseline,
                    AdaptiveLogLevel.Error, "BASELINE_ABORTED",
                    environmentError, MetricsDetails(baselineEnvironmentFailure), CancellationToken.None).ConfigureAwait(false);
                PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                    AdaptiveOptimizationPhase.Failed, environmentError, error: environmentError);
                var failedEnvironmentRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                    candidatesTested, candidatesSkipped, environmentError);
                await PersistLatestRunAsync(failedEnvironmentRun, latestRunPath, CancellationToken.None)
                    .ConfigureAwait(false);
                return failedEnvironmentRun;
            }

            var baselineDnsFailure = baselineTrials.FirstOrDefault(trial =>
                string.Equals(trial.FailureStage, "DnsResolution", StringComparison.Ordinal));
            if (baselineDnsFailure is not null)
            {
                var dnsError =
                    "Не удалось разрешить www.youtube.com через системный DNS. Проверьте DNS и сетевое подключение; " +
                    "подбор стратегий остановлен до запуска кандидатов. Детали: " +
                    (baselineDnsFailure.FailureReason ?? "DNS resolution failed.");

                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Baseline,
                    AdaptiveLogLevel.Error, "BASELINE_DNS_FAILED",
                    dnsError, MetricsDetails(baselineDnsFailure), CancellationToken.None).ConfigureAwait(false);
                PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                    AdaptiveOptimizationPhase.Failed, dnsError, error: dnsError);

                var failedDnsRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                    candidatesTested, candidatesSkipped, dnsError);
                await PersistLatestRunAsync(failedDnsRun, latestRunPath, CancellationToken.None)
                    .ConfigureAwait(false);
                return failedDnsRun;
            }

            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Baseline,
                baseline.VideoSegmentSucceeded ? AdaptiveLogLevel.Information : AdaptiveLogLevel.Warning,
                "BASELINE_RESULT",
                baseline.VideoSegmentSucceeded
                    ? "Три исходных замера завершены; медианные показатели используются для сравнения кандидатов."
                    : "Исходная проверка не смогла стабильно загрузить видеосегмент; кандидаты всё равно будут проверены.",
                new Dictionary<string, object?>
                {
                    ["repetitions"] = baselineTrials.Count,
                    ["videoVerifiedRepetitions"] = baselineVerifiedRepetitions,
                    ["metrics"] = MetricsDetails(baseline)
                }, cancellationToken).ConfigureAwait(false);

            var screening = new List<AdaptiveCandidateEvaluation>(recipes.Length);
            var chosenVideoId = baseline.VideoId;

            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.CandidateScreening,
                PhaseText = "Первичный отбор",
                Message = $"Проверяю готовые стратегии: 0/{recipes.Length}.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps
            });

            foreach (var recipe in scanOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (recipe.NeedsTimestamps && !timestampsEnabled)
                {
                    candidatesSkipped++;
                    completedSteps++;
                    await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.CandidateScreening,
                        AdaptiveLogLevel.Warning, "CANDIDATE_SKIPPED",
                        "Рецепт требует TCP timestamps, но этот параметр Windows не включён. Системные настройки не менялись.",
                        RecipeDetails(recipe), cancellationToken).ConfigureAwait(false);

                    PublishProgress(runId, journal, resultDirectory, logPath,
                        AdaptiveOptimizationPhase.CandidateScreening,
                        $"Пропущен рецепт #{recipe.Number}: нужны TCP timestamps.",
                        completedSteps, totalSteps, screening);
                    continue;
                }

                var metrics = await _probeRunner.MeasureAsync(
                    recipe,
                    chosenVideoId,
                    resultDirectory,
                    interfaceIndex,
                    options.SourcePortCount,
                    options.RequestTimeout,
                    cancellationToken).ConfigureAwait(false);

                candidatesTested++;
                completedSteps++;

                if (string.IsNullOrWhiteSpace(chosenVideoId) && !string.IsNullOrWhiteSpace(metrics.VideoId))
                    chosenVideoId = metrics.VideoId;

                var score = Score(metrics, baseline);
                var videoVerified = IsVerifiedVideoTrial(metrics);
                var evaluation = new AdaptiveCandidateEvaluation
                {
                    Recipe = recipe,
                    Metrics = metrics,
                    Score = score,
                    IsVideoVerified = videoVerified,
                    Repetitions = 1,
                    SuccessfulRepetitions = videoVerified ? 1 : 0,
                    Stability = videoVerified ? 1 : 0
                };

                if (evaluation.IsVideoVerified)
                    screening.Add(evaluation);

                await WriteCandidateLogAsync(
                    journal,
                    runId,
                    AdaptiveOptimizationPhase.CandidateScreening,
                    "CANDIDATE_RESULT",
                    evaluation,
                    cancellationToken).ConfigureAwait(false);

                var bestScreening = screening.OrderByDescending(item => item.Score).FirstOrDefault();
                Publish(new AdaptiveOptimizationSnapshot
                {
                    IsRunning = true,
                    Phase = AdaptiveOptimizationPhase.CandidateScreening,
                    PhaseText = "Первичный отбор",
                    Message = $"Проверено {completedSteps - 3}/{recipes.Length}; рабочие видеопотоки: {screening.Count}.",
                    RunId = runId,
                    LogDirectory = journal.DirectoryPath,
                    LogFilePath = logPath,
                    ResultDirectory = resultDirectory,
                    CompletedSteps = completedSteps,
                    TotalSteps = totalSteps,
                    BestScore = bestScreening?.Score,
                    BestRecipeName = bestScreening?.Recipe.DisplayName
                });
            }

            if (screening.Count == 0)
            {
                const string reason = "Ни один рецепт из проверенного каталога не обеспечил подтверждённую загрузку видеосегмента YouTube. Лучший профиль не создавался.";
                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.CandidateScreening,
                    AdaptiveLogLevel.Error, "NO_VIDEO_VERIFIED_CANDIDATE",
                    reason,
                    new Dictionary<string, object?>
                    {
                        ["candidatesTested"] = candidatesTested,
                        ["candidatesSkipped"] = candidatesSkipped,
                        ["baseline"] = baseline
                    }, CancellationToken.None).ConfigureAwait(false);

                PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                    AdaptiveOptimizationPhase.Failed, reason, error: reason);

                var failedRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                    candidatesTested, candidatesSkipped, reason);
                await PersistLatestRunAsync(failedRun, latestRunPath, CancellationToken.None)
                    .ConfigureAwait(false);
                return failedRun;
            }

            var finalists = screening
                .OrderByDescending(item => item.Score)
                .Take(options.FinalistCount)
                .ToList();

            totalSteps = completedSteps
                + finalists.Count * Math.Max(0, options.FinalistRepetitions - 1)
                + finalists.Count * options.MaximumParameterMutationsPerFinalist
                + options.FinalistCount * options.FinalistRepetitions;

            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.FinalistValidation,
                PhaseText = "Повторная проверка лидеров",
                Message = $"Повторно проверяю {finalists.Count} лучших рецептов.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps,
                BestScore = finalists[0].Score,
                BestRecipeName = finalists[0].Recipe.DisplayName
            });

            var validatedFinalists = new List<AdaptiveCandidateEvaluation>(finalists.Count);
            foreach (var finalist in finalists)
            {
                var trials = new List<AdaptiveProbeMetrics> { finalist.Metrics };
                for (var repetition = 1; repetition < options.FinalistRepetitions; repetition++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var metrics = await _probeRunner.MeasureAsync(
                        finalist.Recipe,
                        chosenVideoId,
                        resultDirectory,
                        interfaceIndex,
                        options.SourcePortCount,
                        options.RequestTimeout,
                        cancellationToken).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(chosenVideoId) && !string.IsNullOrWhiteSpace(metrics.VideoId))
                        chosenVideoId = metrics.VideoId;

                    trials.Add(metrics);
                    completedSteps++;
                    await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.FinalistValidation,
                        metrics.VideoSegmentSucceeded ? AdaptiveLogLevel.Information : AdaptiveLogLevel.Warning,
                        "FINALIST_REPETITION",
                        $"Повторная проверка рецепта #{finalist.Recipe.Number}: попытка {repetition + 1}/{options.FinalistRepetitions}.",
                        new Dictionary<string, object?>
                        {
                            ["recipe"] = RecipeDetails(finalist.Recipe),
                            ["repetition"] = repetition + 1,
                            ["metrics"] = metrics
                        }, cancellationToken).ConfigureAwait(false);
                }

                var aggregated = AggregateEvaluation(finalist.Recipe, trials, baseline);
                validatedFinalists.Add(aggregated);
                await WriteCandidateLogAsync(journal, runId,
                    AdaptiveOptimizationPhase.FinalistValidation,
                    "FINALIST_VALIDATED",
                    aggregated,
                    cancellationToken).ConfigureAwait(false);
            }

            var mutationPool = validatedFinalists
                .Where(item => item.Stability >= 0.66)
                .OrderByDescending(item => item.Score)
                .Take(Math.Min(3, validatedFinalists.Count))
                .ToArray();

            var tunedCandidates = new List<AdaptiveCandidateEvaluation>();
            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.ParameterTuning,
                PhaseText = "Тонкая настройка параметров",
                Message = "Проверяю допустимые изменения repeats и seqovl у лучших рецептов.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps,
                BestScore = validatedFinalists.Max(item => item.Score),
                BestRecipeName = validatedFinalists.OrderByDescending(item => item.Score).First().Recipe.DisplayName
            });

            foreach (var finalist in mutationPool)
            {
                var mutations = Zapret2RecipeMutationGenerator
                    .Generate(finalist.Recipe, options.MaximumParameterMutationsPerFinalist)
                    .ToArray();

                if (mutations.Length == 0)
                {
                    await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.ParameterTuning,
                        AdaptiveLogLevel.Information, "NO_MUTABLE_PARAMETERS",
                        $"Для рецепта #{finalist.Recipe.Number} не найдено параметров из безопасного списка настройки.",
                        RecipeDetails(finalist.Recipe), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                foreach (var mutation in mutations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var metrics = await _probeRunner.MeasureAsync(
                        mutation,
                        chosenVideoId,
                        resultDirectory,
                        interfaceIndex,
                        options.SourcePortCount,
                        options.RequestTimeout,
                        cancellationToken).ConfigureAwait(false);

                    candidatesTested++;
                    completedSteps++;
                    var videoVerified = IsVerifiedVideoTrial(metrics);
                    var tuned = new AdaptiveCandidateEvaluation
                    {
                        Recipe = mutation,
                        Metrics = metrics,
                        Score = Score(metrics, baseline),
                        IsVideoVerified = videoVerified,
                        Repetitions = 1,
                        SuccessfulRepetitions = videoVerified ? 1 : 0,
                        Stability = videoVerified ? 1 : 0
                    };

                    if (tuned.IsVideoVerified)
                        tunedCandidates.Add(tuned);

                    await WriteCandidateLogAsync(journal, runId,
                        AdaptiveOptimizationPhase.ParameterTuning,
                        "PARAMETER_MUTATION_RESULT",
                        tuned,
                        cancellationToken).ConfigureAwait(false);

                    var bestNow = validatedFinalists.Concat(tunedCandidates)
                        .OrderByDescending(item => item.Score)
                        .FirstOrDefault();

                    Publish(new AdaptiveOptimizationSnapshot
                    {
                        IsRunning = true,
                        Phase = AdaptiveOptimizationPhase.ParameterTuning,
                        PhaseText = "Тонкая настройка параметров",
                        Message = $"Проверяю {mutation.MutationDescription}.",
                        RunId = runId,
                        LogDirectory = journal.DirectoryPath,
                        LogFilePath = logPath,
                        ResultDirectory = resultDirectory,
                        CompletedSteps = completedSteps,
                        TotalSteps = totalSteps,
                        BestScore = bestNow?.Score,
                        BestRecipeName = bestNow?.Recipe.DisplayName
                    });
                }
            }

            var finalistsForConfirmation = validatedFinalists
                .Concat(tunedCandidates)
                .Where(item => item.IsVideoVerified)
                .OrderByDescending(item => item.Score)
                .Take(options.FinalistCount)
                .ToArray();

            // К этому моменту число испытаний известно точно: первичный отбор,
            // фактические мутации и только реально выбранные финальные кандидаты.
            totalSteps = completedSteps + finalistsForConfirmation.Length * options.FinalistRepetitions;

            var confirmed = new List<AdaptiveCandidateEvaluation>(finalistsForConfirmation.Length);
            Publish(new AdaptiveOptimizationSnapshot
            {
                IsRunning = true,
                Phase = AdaptiveOptimizationPhase.Finalizing,
                PhaseText = "Финальное подтверждение",
                Message = $"Повторно проверяю финальных кандидатов: 0/{finalistsForConfirmation.Length}.",
                RunId = runId,
                LogDirectory = journal.DirectoryPath,
                LogFilePath = logPath,
                ResultDirectory = resultDirectory,
                CompletedSteps = completedSteps,
                TotalSteps = totalSteps
            });

            foreach (var finalist in finalistsForConfirmation)
            {
                var trials = new List<AdaptiveProbeMetrics>();
                for (var repetition = 0; repetition < options.FinalistRepetitions; repetition++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var metrics = await _probeRunner.MeasureAsync(
                        finalist.Recipe,
                        chosenVideoId,
                        resultDirectory,
                        interfaceIndex,
                        options.SourcePortCount,
                        options.RequestTimeout,
                        cancellationToken).ConfigureAwait(false);

                    trials.Add(metrics);
                    completedSteps++;
                    await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Finalizing,
                        metrics.VideoSegmentSucceeded ? AdaptiveLogLevel.Information : AdaptiveLogLevel.Warning,
                        "FINAL_CONFIRMATION_TRIAL",
                        $"Финальная проверка {finalist.Recipe.DisplayName}: {repetition + 1}/{options.FinalistRepetitions}.",
                        new Dictionary<string, object?>
                        {
                            ["recipe"] = RecipeDetails(finalist.Recipe),
                            ["repetition"] = repetition + 1,
                            ["metrics"] = metrics
                        }, cancellationToken).ConfigureAwait(false);
                }

                var aggregated = AggregateEvaluation(finalist.Recipe, trials, baseline);
                confirmed.Add(aggregated);

                Publish(new AdaptiveOptimizationSnapshot
                {
                    IsRunning = true,
                    Phase = AdaptiveOptimizationPhase.Finalizing,
                    PhaseText = "Финальное подтверждение",
                    Message = $"Подтверждён кандидат {confirmed.Count}/{finalistsForConfirmation.Length}.",
                    RunId = runId,
                    LogDirectory = journal.DirectoryPath,
                    LogFilePath = logPath,
                    ResultDirectory = resultDirectory,
                    CompletedSteps = completedSteps,
                    TotalSteps = totalSteps,
                    BestScore = confirmed.Max(item => item.Score),
                    BestRecipeName = confirmed.OrderByDescending(item => item.Score).First().Recipe.DisplayName
                });
            }

            var bestCandidate = confirmed
                .Where(item => item.IsVideoVerified && item.Stability >= 0.66)
                .OrderByDescending(item => item.Score)
                .FirstOrDefault();

            if (bestCandidate is null)
            {
                const string reason = "Кандидаты проходили отдельные испытания, но ни один не подтвердил стабильную загрузку видеосегмента в повторных испытаниях. Профиль не выбран.";
                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Finalizing,
                    AdaptiveLogLevel.Error, "FINAL_CONFIRMATION_FAILED",
                    reason,
                    new Dictionary<string, object?>
                    {
                        ["confirmedCandidates"] = confirmed,
                        ["baseline"] = baseline
                    }, CancellationToken.None).ConfigureAwait(false);

                PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                    AdaptiveOptimizationPhase.Failed, reason, error: reason);

                var failedRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                    candidatesTested, candidatesSkipped, reason, confirmed);
                await PersistLatestRunAsync(failedRun, latestRunPath, CancellationToken.None)
                    .ConfigureAwait(false);
                return failedRun;
            }

            if (baselineVerifiedRepetitions >= 2
                && baseline.VideoSegmentSucceeded
                && baseline.VideoSegmentBytesPerSecond is > 0
                && bestCandidate.Metrics.VideoSegmentBytesPerSecond is { } candidateRate
                && candidateRate < baseline.VideoSegmentBytesPerSecond.Value * 0.90)
            {
                const string reason = "Исходное соединение без Zapret2 оказалось быстрее лучшего проверенного рецепта более чем на 10%. Программа не будет применять более медленный профиль.";
                var baselineReport = new StringBuilder()
                    .AppendLine("FluxRoute — итог автономного подбора YouTube / Zapret2")
                    .AppendLine($"Run ID: {runId}")
                    .AppendLine("Решение: оставить текущее соединение без дополнительной стратегии.")
                    .AppendLine($"Тестовое видео: {bestCandidate.Metrics.VideoId ?? baseline.VideoId ?? "не определено"}")
                    .AppendLine($"Разрешение проверенного потока: {bestCandidate.Metrics.SelectedVideoHeight?.ToString() ?? "не определено"}p")
                    .AppendLine($"Исходная скорость видеосегмента: {FormatRate(baseline.VideoSegmentBytesPerSecond)}")
                    .AppendLine($"Лучший рецепт #{bestCandidate.Recipe.Number}: {FormatRate(bestCandidate.Metrics.VideoSegmentBytesPerSecond)}")
                    .AppendLine($"Стабильность рецепта: {bestCandidate.Stability:P0}")
                    .AppendLine()
                    .AppendLine(reason)
                    .AppendLine()
                    .AppendLine("Все подробности — в run.log, events.jsonl и probe-файлах этой папки.")
                    .ToString();

                var baselineReportPath = Path.Combine(resultDirectory, "RESULT.txt");
                await File.WriteAllTextAsync(
                    baselineReportPath,
                    baselineReport,
                    new UTF8Encoding(false),
                    cancellationToken).ConfigureAwait(false);

                await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Completed,
                    AdaptiveLogLevel.Information, "BASELINE_OUTPERFORMS_ALL_STRATEGIES",
                    reason,
                    new Dictionary<string, object?>
                    {
                        ["baselineVideoBytesPerSecond"] = baseline.VideoSegmentBytesPerSecond,
                        ["bestRecipe"] = RecipeDetails(bestCandidate.Recipe),
                        ["bestRecipeScore"] = bestCandidate.Score,
                        ["bestRecipeVideoBytesPerSecond"] = candidateRate,
                        ["requiredMinimumRatio"] = 0.90,
                        ["resultFile"] = baselineReportPath
                    }, cancellationToken).ConfigureAwait(false);

                PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                    AdaptiveOptimizationPhase.Completed, reason, bestCandidate);

                var noOptimizationRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                    candidatesTested, candidatesSkipped, reason, confirmed);
                await PersistLatestRunAsync(noOptimizationRun, latestRunPath, CancellationToken.None)
                    .ConfigureAwait(false);
                return noOptimizationRun;
            }

            var winwsLogPath = Path.Combine(resultDirectory, "best-profile-winws2.log");
            var startRequest = _probeRunner.CreateProductionStartRequest(
                bestCandidate.Recipe,
                interfaceIndex,
                winwsLogPath);

            var bestRecipePath = Path.Combine(resultDirectory, "best-recipe.json");
            var bestArgumentsPath = Path.Combine(resultDirectory, "best-profile.args.txt");
            var bestArguments = new List<string>
            {
                "# FluxRoute Adaptive Lab — готовые аргументы winws2",
                "# Одна строка соответствует одному аргументу ProcessStartInfo.ArgumentList.",
                "# Применяйте профиль через FluxRoute; не вставляйте строки по одной в CMD.",
                $"# Executable: {startRequest.ExecutablePath}",
                $"# WorkingDirectory: {startRequest.WorkingDirectory}",
                $"# Catalogue recipe SHA-256: {bestCandidate.Recipe.RecipeSha256}",
                $"# Effective recipe SHA-256: {bestCandidate.Recipe.MutationSha256 ?? bestCandidate.Recipe.RecipeSha256}"
            };
            bestArguments.AddRange(startRequest.Arguments);
            await File.WriteAllLinesAsync(
                bestArgumentsPath,
                bestArguments,
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);

            var successMessage = "Подбор завершён. Найден и повторно подтверждён лучший рецепт по загрузке YouTube-видеосегментов.";
            var successfulRun = new AdaptiveOptimizationRunResult
            {
                Success = true,
                Engine = "Zapret2 / winws2",
                InterfaceIndex = interfaceIndex,
                CreatedAt = DateTimeOffset.UtcNow,
                RunId = runId,
                ResultDirectory = resultDirectory,
                LogFilePath = logPath,
                BestRecipePath = bestRecipePath,
                BestArgumentsPath = bestArgumentsPath,
                BaselineMetrics = baseline,
                BestCandidate = bestCandidate,
                BestStartRequest = startRequest,
                Finalists = confirmed,
                CandidatesTested = candidatesTested,
                CandidatesSkipped = candidatesSkipped,
                Message = successMessage
            };

            await File.WriteAllTextAsync(
                bestRecipePath,
                JsonSerializer.Serialize(successfulRun, JsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            await PersistLatestRunAsync(successfulRun, latestRunPath, cancellationToken)
                .ConfigureAwait(false);

            var summaryPath = Path.Combine(resultDirectory, "RESULT.txt");
            await File.WriteAllTextAsync(
                summaryPath,
                BuildHumanSummary(runId, baseline, bestCandidate, confirmed, candidatesTested, candidatesSkipped, logPath),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);

            await WriteLogAsync(journal, runId, AdaptiveOptimizationPhase.Completed,
                AdaptiveLogLevel.Information, "BEST_RECIPE_SAVED",
                "Лучший подтверждённый рецепт сохранён; его можно применить из FluxRoute.",
                new Dictionary<string, object?>
                {
                    ["bestRecipePath"] = bestRecipePath,
                    ["bestArgumentsPath"] = bestArgumentsPath,
                    ["summaryPath"] = summaryPath,
                    ["bestScore"] = bestCandidate.Score,
                    ["bestRecipe"] = RecipeDetails(bestCandidate.Recipe),
                    ["metrics"] = bestCandidate.Metrics,
                    ["stability"] = bestCandidate.Stability,
                    ["startArguments"] = startRequest.Arguments
                }, cancellationToken).ConfigureAwait(false);

            PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                AdaptiveOptimizationPhase.Completed, successMessage, bestCandidate);

            return successfulRun;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            const string message = "Подбор отменён. Все тестовые процессы останавливаются, промежуточные логи сохранены.";
            await WriteLogAsync(journal, runId, Current.Phase,
                AdaptiveLogLevel.Warning, "RUN_CANCELLED", message,
                new Dictionary<string, object?>
                {
                    ["candidatesTested"] = candidatesTested,
                    ["candidatesSkipped"] = candidatesSkipped,
                    ["completedSteps"] = completedSteps
                }, CancellationToken.None).ConfigureAwait(false);

            PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                AdaptiveOptimizationPhase.Cancelled, message);

            var cancelledRun = new AdaptiveOptimizationRunResult
            {
                Success = false,
                Cancelled = true,
                RunId = runId,
                ResultDirectory = resultDirectory,
                LogFilePath = logPath,
                BaselineMetrics = baseline,
                CandidatesTested = candidatesTested,
                CandidatesSkipped = candidatesSkipped,
                Message = message
            };
            await PersistLatestRunAsync(cancelledRun, latestRunPath, CancellationToken.None)
                .ConfigureAwait(false);
            return cancelledRun;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Автономный подбор Zapret2 завершился ошибкой. RunId={RunId}", runId);
            await WriteLogAsync(journal, runId, Current.Phase,
                AdaptiveLogLevel.Error, "RUN_FAILED", exception.Message,
                new Dictionary<string, object?>
                {
                    ["exceptionType"] = exception.GetType().FullName,
                    ["stackTrace"] = exception.ToString(),
                    ["candidatesTested"] = candidatesTested,
                    ["candidatesSkipped"] = candidatesSkipped
                }, CancellationToken.None).ConfigureAwait(false);

            PublishTerminal(runId, journal, resultDirectory, completedSteps, totalSteps,
                AdaptiveOptimizationPhase.Failed, "Подбор завершился с ошибкой. Открой run.log и events.jsonl.",
                error: exception.Message);

            var failedRun = CreateFailedResult(runId, resultDirectory, logPath, baseline,
                candidatesTested, candidatesSkipped, exception.Message);
            await PersistLatestRunAsync(failedRun, latestRunPath, CancellationToken.None)
                .ConfigureAwait(false);
            return failedRun;
        }
    }

    private async Task PersistLatestRunAsync(
        AdaptiveOptimizationRunResult run,
        string latestRunPath,
        CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(
            latestRunPath,
            JsonSerializer.Serialize(run, JsonOptions),
            new UTF8Encoding(false),
            cancellationToken).ConfigureAwait(false);

        lock (_sync)
        {
            _latestRun = run;
            if (run.Success)
                _lastSuccessfulRun = run;
        }
    }

    private AdaptiveOptimizationRunResult? LoadLatestRun()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-results");

        if (!Directory.Exists(root))
            return null;

        var latestPath = Path.Combine(root, "latest-run.json");
        if (File.Exists(latestPath))
        {
            try
            {
                var latestJson = File.ReadAllText(latestPath);
                var latest = JsonSerializer.Deserialize<AdaptiveOptimizationRunResult>(latestJson, JsonOptions);
                if (latest is not null && Directory.Exists(latest.ResultDirectory))
                    return latest;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(exception, "Не удалось восстановить последний результат из {Path}; будет выполнен поиск по архиву успешных запусков.", latestPath);
            }
        }

        // Совместимость с предыдущими версиями, которые сохраняли только best-recipe.json.
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "best-recipe.json", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    var result = JsonSerializer.Deserialize<AdaptiveOptimizationRunResult>(json, JsonOptions);
                    if (result is { Success: true, BestStartRequest: not null, BestCandidate: not null }
                        && Directory.Exists(result.ResultDirectory))
                    {
                        return result;
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    _logger.LogWarning(exception, "Не удалось восстановить результат подбора из {Path}.", path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Не удалось просмотреть каталог прошлых результатов YouTube Adaptive Lab.");
        }

        return null;
    }

    private AdaptiveOptimizationRunResult? LoadLastSuccessfulRun()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-results");

        if (!Directory.Exists(root))
            return null;

        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "best-recipe.json", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    var result = JsonSerializer.Deserialize<AdaptiveOptimizationRunResult>(json, JsonOptions);
                    if (result is { Success: true, BestStartRequest: not null, BestCandidate: not null }
                        && Directory.Exists(result.ResultDirectory))
                    {
                        return result;
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    _logger.LogWarning(exception,
                        "Не удалось восстановить предыдущий успешный профиль из {Path}.", path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception,
                "Не удалось просмотреть историю успешных результатов YouTube Adaptive Lab.");
        }

        return null;
    }

    internal static AdaptiveOptimizationOptions NormalizeOptions(AdaptiveOptimizationOptions? options)
    {
        options ??= new AdaptiveOptimizationOptions();
        return new AdaptiveOptimizationOptions
        {
            MaximumCatalogCandidates = Math.Clamp(options.MaximumCatalogCandidates, 1, 484),
            FinalistCount = Math.Clamp(options.FinalistCount, 1, 10),
            FinalistRepetitions = Math.Clamp(options.FinalistRepetitions, 3, 5),
            MaximumParameterMutationsPerFinalist = Math.Clamp(options.MaximumParameterMutationsPerFinalist, 0, 20),
            SourcePortCount = Math.Clamp(options.SourcePortCount, 8, 64),
            RequestTimeout = TimeSpan.FromSeconds(Math.Clamp(options.RequestTimeout.TotalSeconds, 5, 60))
        };
    }

    internal static AdaptiveCandidateEvaluation AggregateEvaluation(
        Zapret2AdaptiveRecipe recipe,
        IReadOnlyList<AdaptiveProbeMetrics> trials,
        AdaptiveProbeMetrics baseline)
    {
        var successes = trials.Count(IsVerifiedVideoTrial);
        var scores = trials.Select(metrics => Score(metrics, baseline)).ToArray();
        var successfulScores = scores.Where(score => score > 0).ToArray();
        var stability = trials.Count == 0 ? 0 : (double)successes / trials.Count;
        var score = successfulScores.Length == 0 ? 0 : successfulScores.Average() * stability;
        var metrics = AggregateMetrics(trials);

        return new AdaptiveCandidateEvaluation
        {
            Recipe = recipe,
            Metrics = metrics,
            Score = score,
            IsVideoVerified = HasStrictMajority(successes, trials.Count),
            Repetitions = trials.Count,
            SuccessfulRepetitions = successes,
            Stability = stability
        };
    }

    private static AdaptiveProbeMetrics AggregateMetrics(IReadOnlyList<AdaptiveProbeMetrics> trials)
    {
        if (trials.Count == 0)
            return new AdaptiveProbeMetrics();

        var successful = trials.Where(IsVerifiedVideoTrial).ToArray();
        var preferred = successful.Length > 0 ? successful : trials.ToArray();

        return new AdaptiveProbeMetrics
        {
            VideoId = preferred.Select(item => item.VideoId).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            YoutubePageSucceeded = HasStrictMajority(
                trials.Count(item => item.YoutubePageSucceeded), trials.Count),
            YoutubeHttpStatus = Mode(trials.Select(item => item.YoutubeHttpStatus)),
            YoutubeResponseHeadersMilliseconds = Median(trials.Select(item => item.YoutubeResponseHeadersMilliseconds)),
            YoutubePageBytes = (long)Median(trials.Select(item => (double?)item.YoutubePageBytes)).GetValueOrDefault(),
            VideoMetadataSucceeded = HasStrictMajority(
                trials.Count(item => item.VideoMetadataSucceeded), trials.Count),
            VideoSegmentSucceeded = HasStrictMajority(successful.Length, trials.Count),
            VideoSegmentHttpStatus = Mode(trials.Select(item => item.VideoSegmentHttpStatus)),
            VideoSegmentBytes = (long)Median(preferred.Select(item => (double?)item.VideoSegmentBytes)).GetValueOrDefault(),
            VideoSegmentDurationMilliseconds = Median(preferred.Select(item => item.VideoSegmentDurationMilliseconds)),
            VideoSegmentBytesPerSecond = Median(preferred.Select(item => item.VideoSegmentBytesPerSecond)),
            SelectedVideoHeight = Mode(trials.Select(item => item.SelectedVideoHeight)),
            DnsMilliseconds = Median(trials.Select(item => item.DnsMilliseconds)),
            DnsResolutionMethod = Mode(trials.Select(item => item.DnsResolutionMethod)),
            TcpConnectMilliseconds = Median(trials.Select(item => item.TcpConnectMilliseconds)),
            PingMilliseconds = Median(trials.Select(item => item.PingMilliseconds)),
            TransportProtocol = Mode(trials.Select(item => item.TransportProtocol)),
            FailureStage = successful.Length == 0
                ? trials.Select(item => item.FailureStage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                : null,
            FailureReason = successful.Length == 0
                ? trials.Select(item => item.FailureReason).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                : null
        };
    }

    private static bool IsVerifiedVideoTrial(AdaptiveProbeMetrics metrics) =>
        metrics.YoutubePageSucceeded
        && metrics.VideoMetadataSucceeded
        && metrics.VideoSegmentSucceeded;

    private static bool HasStrictMajority(int successes, int total) =>
        total > 0 && successes > total / 2;

    internal static double Score(AdaptiveProbeMetrics metrics, AdaptiveProbeMetrics baseline)
    {
        if (!metrics.VideoSegmentSucceeded || !metrics.VideoMetadataSucceeded || !metrics.YoutubePageSucceeded)
            return 0;

        var baselineRate = baseline.VideoSegmentBytesPerSecond is > 0
            ? baseline.VideoSegmentBytesPerSecond.Value
            : GetTargetVideoRate(metrics.SelectedVideoHeight);
        var candidateRate = metrics.VideoSegmentBytesPerSecond.GetValueOrDefault();
        var targetRate = baseline.VideoSegmentBytesPerSecond is > 0
            ? baselineRate * 1.5
            : baselineRate;
        var throughputScore = 35 * Math.Clamp(candidateRate / Math.Max(1, targetRate), 0, 1);

        var responseHeaders = metrics.YoutubeResponseHeadersMilliseconds.GetValueOrDefault(5000);
        var responseHeadersScore = 10 * Math.Clamp(1 - responseHeaders / 5000, 0, 1);

        var dns = metrics.DnsMilliseconds.GetValueOrDefault(1000);
        var dnsScore = 5 * Math.Clamp(1 - dns / 1000, 0, 1);

        var tcp = metrics.TcpConnectMilliseconds.GetValueOrDefault(1000);
        var tcpScore = 5 * Math.Clamp(1 - tcp / 1000, 0, 1);

        var height = metrics.SelectedVideoHeight.GetValueOrDefault();
        var qualityScore = 5 * Math.Clamp(height / 1080d, 0, 1);

        // Доступность страницы (10), метаданных видео (5) и самого сегмента (25)
        // учитывается отдельно от скорости, чтобы быстрый, но неполный ответ не победил.
        return Math.Round(
            10 + 5 + 25 + throughputScore + responseHeadersScore + dnsScore + tcpScore + qualityScore,
            2);
    }

    private static double GetTargetVideoRate(int? height) => height switch
    {
        null or <= 0 => 1024 * 1024d,
        <= 360 => 256 * 1024d,
        <= 480 => 512 * 1024d,
        <= 720 => 1024 * 1024d,
        <= 1080 => 2 * 1024 * 1024d,
        <= 1440 => 4 * 1024 * 1024d,
        _ => 6 * 1024 * 1024d
    };

    private async Task WriteCandidateLogAsync(
        AdaptiveOptimizationJournal journal,
        string runId,
        AdaptiveOptimizationPhase phase,
        string eventName,
        AdaptiveCandidateEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        var level = evaluation.IsVideoVerified ? AdaptiveLogLevel.Information : AdaptiveLogLevel.Warning;
        await WriteLogAsync(journal, runId, phase, level, eventName,
            evaluation.IsVideoVerified
                ? $"Рецепт #{evaluation.Recipe.Number}: видеосегмент загружен, оценка {evaluation.Score:0.00}/100."
                : $"Рецепт #{evaluation.Recipe.Number}: реальный видеосегмент не подтверждён.",
            new Dictionary<string, object?>
            {
                ["recipe"] = RecipeDetails(evaluation.Recipe),
                ["score"] = evaluation.Score,
                ["videoVerified"] = evaluation.IsVideoVerified,
                ["repetitions"] = evaluation.Repetitions,
                ["successfulRepetitions"] = evaluation.SuccessfulRepetitions,
                ["stability"] = evaluation.Stability,
                ["metrics"] = evaluation.Metrics
            }, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyDictionary<string, object?> RecipeDetails(Zapret2AdaptiveRecipe recipe) =>
        new Dictionary<string, object?>
        {
            ["number"] = recipe.Number,
            ["family"] = recipe.Family,
            ["variant"] = recipe.Variant,
            ["name"] = recipe.DisplayName,
            ["chain"] = recipe.Chain,
            ["processing"] = recipe.Processing,
            ["catalogueRecipeSha256"] = recipe.RecipeSha256,
            ["effectiveRecipeSha256"] = recipe.MutationSha256 ?? recipe.RecipeSha256,
            ["init"] = recipe.Init,
            ["arguments"] = recipe.Arguments,
            ["needsTimestamps"] = recipe.NeedsTimestamps,
            ["mutation"] = recipe.MutationDescription
        };

    private static IReadOnlyDictionary<string, object?> MetricsDetails(AdaptiveProbeMetrics metrics) =>
        new Dictionary<string, object?>
        {
            ["videoId"] = metrics.VideoId,
            ["youtubePageSucceeded"] = metrics.YoutubePageSucceeded,
            ["youtubeHttpStatus"] = metrics.YoutubeHttpStatus,
            ["youtubeResponseHeadersMs"] = metrics.YoutubeResponseHeadersMilliseconds,
            ["youtubePageBytes"] = metrics.YoutubePageBytes,
            ["videoMetadataSucceeded"] = metrics.VideoMetadataSucceeded,
            ["videoSegmentSucceeded"] = metrics.VideoSegmentSucceeded,
            ["videoSegmentHttpStatus"] = metrics.VideoSegmentHttpStatus,
            ["videoSegmentBytes"] = metrics.VideoSegmentBytes,
            ["videoSegmentDurationMs"] = metrics.VideoSegmentDurationMilliseconds,
            ["videoSegmentBytesPerSecond"] = metrics.VideoSegmentBytesPerSecond,
            ["videoHeight"] = metrics.SelectedVideoHeight,
            ["dnsMs"] = metrics.DnsMilliseconds,
            ["dnsResolutionMethod"] = metrics.DnsResolutionMethod,
            ["tcpConnectMs"] = metrics.TcpConnectMilliseconds,
            ["pingMs"] = metrics.PingMilliseconds,
            ["httpVersion"] = metrics.TransportProtocol,
            ["failureStage"] = metrics.FailureStage,
            ["failureReason"] = metrics.FailureReason
        };

    private async Task WriteLogAsync(
        AdaptiveOptimizationJournal journal,
        string runId,
        AdaptiveOptimizationPhase phase,
        AdaptiveLogLevel level,
        string eventName,
        string message,
        IReadOnlyDictionary<string, object?>? details,
        CancellationToken cancellationToken)
    {
        await journal.WriteAsync(runId, phase, level, eventName, message, details, cancellationToken)
            .ConfigureAwait(false);
    }

    private void PublishProgress(
        string runId,
        AdaptiveOptimizationJournal journal,
        string resultDirectory,
        string logPath,
        AdaptiveOptimizationPhase phase,
        string message,
        int completedSteps,
        int totalSteps,
        IReadOnlyList<AdaptiveCandidateEvaluation> evaluations)
    {
        var best = evaluations.OrderByDescending(item => item.Score).FirstOrDefault();
        Publish(new AdaptiveOptimizationSnapshot
        {
            IsRunning = true,
            Phase = phase,
            PhaseText = PhaseText(phase),
            Message = message,
            RunId = runId,
            LogDirectory = journal.DirectoryPath,
            LogFilePath = logPath,
            ResultDirectory = resultDirectory,
            CompletedSteps = completedSteps,
            TotalSteps = totalSteps,
            BestScore = best?.Score,
            BestRecipeName = best?.Recipe.DisplayName
        });
    }

    private void PublishTerminal(
        string runId,
        AdaptiveOptimizationJournal journal,
        string resultDirectory,
        int completedSteps,
        int totalSteps,
        AdaptiveOptimizationPhase phase,
        string message,
        AdaptiveCandidateEvaluation? bestCandidate = null,
        string? error = null)
    {
        Publish(new AdaptiveOptimizationSnapshot
        {
            IsRunning = false,
            Phase = phase,
            PhaseText = PhaseText(phase),
            Message = message,
            RunId = runId,
            LogDirectory = journal.DirectoryPath,
            LogFilePath = journal.TextLogPath,
            ResultDirectory = resultDirectory,
            CompletedSteps = completedSteps,
            TotalSteps = totalSteps,
            BestScore = bestCandidate?.Score,
            BestRecipeName = bestCandidate?.Recipe.DisplayName,
            Error = error
        });
    }

    private void Publish(AdaptiveOptimizationSnapshot snapshot)
    {
        lock (_sync)
            _current = snapshot with { UpdatedAt = DateTimeOffset.UtcNow };

        try
        {
            Updated?.Invoke(Current);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Не удалось обновить подписчиков прогресса Adaptive Optimizer.");
        }
    }

    private static AdaptiveOptimizationRunResult CreateFailedResult(
        string runId,
        string resultDirectory,
        string logPath,
        AdaptiveProbeMetrics? baseline,
        int candidatesTested,
        int candidatesSkipped,
        string message,
        IReadOnlyList<AdaptiveCandidateEvaluation>? finalists = null) =>
        new()
        {
            Success = false,
            RunId = runId,
            ResultDirectory = resultDirectory,
            LogFilePath = logPath,
            BaselineMetrics = baseline,
            Finalists = finalists ?? Array.Empty<AdaptiveCandidateEvaluation>(),
            CandidatesTested = candidatesTested,
            CandidatesSkipped = candidatesSkipped,
            Message = message
        };

    private static string BuildHumanSummary(
        string runId,
        AdaptiveProbeMetrics baseline,
        AdaptiveCandidateEvaluation best,
        IReadOnlyList<AdaptiveCandidateEvaluation> finalists,
        int candidatesTested,
        int candidatesSkipped,
        string logPath)
    {
        var output = new StringBuilder();
        output.AppendLine("FluxRoute — итог автономного подбора YouTube / Zapret2");
        output.AppendLine($"Run ID: {runId}");
        output.AppendLine($"Дата: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        output.AppendLine();
        output.AppendLine($"Тестовое видео: {best.Metrics.VideoId ?? baseline.VideoId ?? "не определено"}");
        output.AppendLine($"Лучшая стратегия: #{best.Recipe.Number} — {best.Recipe.DisplayName}");
        output.AppendLine($"Оценка: {best.Score:0.00}/100");
        output.AppendLine($"Стабильность: {best.SuccessfulRepetitions}/{best.Repetitions} ({best.Stability:P0})");
        output.AppendLine($"Скорость видеосегмента: {FormatRate(best.Metrics.VideoSegmentBytesPerSecond)}");
        output.AppendLine($"Разрешение тестового потока: {best.Metrics.SelectedVideoHeight?.ToString() ?? "не определено"}p");
        output.AppendLine($"Время до HTTP-заголовков (DNS/TCP/TLS включены): {best.Metrics.YoutubeResponseHeadersMilliseconds?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "нет данных"} мс");
        output.AppendLine($"DNS: {best.Metrics.DnsMilliseconds?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "нет данных"} мс");
        output.AppendLine($"TCP connect: {best.Metrics.TcpConnectMilliseconds?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "нет данных"} мс");
        output.AppendLine($"Исходный ICMP ping (не изменяется TCP/Lua-рецептом): {baseline.PingMilliseconds?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "ICMP-ответа нет"} мс");
        output.AppendLine();
        output.AppendLine($"Исходная скорость видеосегмента: {FormatRate(baseline.VideoSegmentBytesPerSecond)}");
        output.AppendLine($"Проверено рецептов и параметрических вариантов: {candidatesTested}");
        output.AppendLine($"Пропущено по требованиям совместимости: {candidatesSkipped}");
        output.AppendLine();
        output.AppendLine("Аргументы рецепта:");
        foreach (var argument in best.Recipe.Arguments)
            output.AppendLine(argument);

        if (!string.IsNullOrWhiteSpace(best.Recipe.Init))
            output.AppendLine("--lua-init=" + best.Recipe.Init);

        output.AppendLine();
        output.AppendLine("Финалисты:");
        foreach (var finalist in finalists.OrderByDescending(item => item.Score))
        {
            output.AppendLine(
                $"{finalist.Score:0.00}/100 | {finalist.Stability:P0} | #{finalist.Recipe.Number} | {finalist.Recipe.DisplayName}");
        }

        output.AppendLine();
        output.AppendLine("Важно: тест измеряет получение реального HTTP-видеосегмента googlevideo по TCP/HTTP/1.1.");
        output.AppendLine("Он не заменяет длительное воспроизведение в Chrome и не является измерением HTTP/3/QUIC.");
        output.AppendLine("Log: " + logPath);
        output.AppendLine();
        return output.ToString();
    }

    private static string FormatRate(double? bytesPerSecond)
    {
        if (bytesPerSecond is null || !double.IsFinite(bytesPerSecond.Value))
            return "нет данных";

        var megabits = bytesPerSecond.Value * 8 / 1_000_000;
        return $"{megabits:0.0} Мбит/с";
    }

    private static double? Median(IEnumerable<double?> values)
    {
        var sorted = values.Where(value => value.HasValue && double.IsFinite(value.Value))
            .Select(value => value!.Value)
            .Order()
            .ToArray();

        if (sorted.Length == 0)
            return null;

        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }

    private static int? Mode(IEnumerable<int?> values) =>
        values.Where(value => value.HasValue)
            .GroupBy(value => value!.Value)
            .OrderByDescending(group => group.Count())
            .Select(group => (int?)group.Key)
            .FirstOrDefault();

    private static string? Mode(IEnumerable<string?> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
            .GroupBy(value => value!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .FirstOrDefault();

    private static string PhaseText(AdaptiveOptimizationPhase phase) => phase switch
    {
        AdaptiveOptimizationPhase.Preflight => "Проверка окружения",
        AdaptiveOptimizationPhase.Baseline => "Исходное соединение",
        AdaptiveOptimizationPhase.CatalogLoading => "Загрузка каталога",
        AdaptiveOptimizationPhase.CandidateScreening => "Первичный отбор",
        AdaptiveOptimizationPhase.FinalistValidation => "Повторная проверка",
        AdaptiveOptimizationPhase.ParameterTuning => "Тонкая настройка",
        AdaptiveOptimizationPhase.Finalizing => "Финальное подтверждение",
        AdaptiveOptimizationPhase.Completed => "Завершено",
        AdaptiveOptimizationPhase.Cancelled => "Отменено",
        AdaptiveOptimizationPhase.Failed => "Ошибка",
        _ => "Ожидание"
    };
}
