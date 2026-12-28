using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel
{
    private IZapret2AdaptiveOptimizationService? _youtubeLabService;
    private AdaptiveOptimizationRunResult? _youtubeLabLastRun;
    private AdaptiveOptimizationRunResult? _youtubeLabLastSuccessfulRun;
    private string? _youtubeLabCurrentMessage;
    private Zapret2EngineInstaller? _youtubeLabEngineInstaller;
    private string? _youtubeLabEngineDirectory;
    private readonly object _youtubeLabEngineInstallSync = new();
    private CancellationTokenSource? _youtubeLabEngineInstallCancellation;
    private TaskCompletionSource<bool>? _youtubeLabEngineInstallCompletion;
    private bool _youtubeLabEngineInstallInProgress;
    private int _youtubeLabEngineInstallPercent;
    private string _youtubeLabEngineInstallMessage = "Комплект Zapret2 ещё не проверен.";

    public AdaptiveOptimizationSnapshot YouTubeLabStatus =>
        _youtubeLabService?.Current ?? new AdaptiveOptimizationSnapshot
        {
            Message = "Сервис автономного подбора не зарегистрирован."
        };

    public AdaptiveOptimizationRunResult? YouTubeLabLastRun => _youtubeLabLastRun;
    public string YouTubeLabProgressText =>
        YouTubeLabStatus.TotalSteps > 0
            ? $"{YouTubeLabStatus.CompletedSteps:N0} / {YouTubeLabStatus.TotalSteps:N0}"
            : "—";

    public double YouTubeLabProgressValue =>
        YouTubeLabStatus.TotalSteps > 0
            ? Math.Clamp((double)YouTubeLabStatus.CompletedSteps / YouTubeLabStatus.TotalSteps * 100, 0, 100)
            : 0;

    public string YouTubeLabBestScoreText =>
        _youtubeLabLastSuccessfulRun?.BestCandidate?.Score is { } savedScore
            ? $"{savedScore:0.00} / 100"
            : YouTubeLabStatus.BestScore is { } score
                ? $"{score:0.00} / 100"
                : "Пока нет результата";

    public string YouTubeLabBestRecipeText =>
        _youtubeLabLastSuccessfulRun?.BestCandidate?.Recipe.DisplayName
        ?? YouTubeLabStatus.BestRecipeName
        ?? "Лучшая стратегия ещё не найдена";

    public string YouTubeLabResultText =>
        _youtubeLabCurrentMessage
        ?? _youtubeLabLastRun?.Message
        ?? YouTubeLabStatus.Message;

    public string YouTubeLabLogPath =>
        YouTubeLabStatus.LogFilePath ?? _youtubeLabLastRun?.LogFilePath ?? "—";

    public string YouTubeLabResultDirectory =>
        YouTubeLabStatus.ResultDirectory ?? _youtubeLabLastRun?.ResultDirectory ?? "—";

    public bool YouTubeLabEngineInstalled =>
        !string.IsNullOrWhiteSpace(_youtubeLabEngineDirectory);
    public string YouTubeLabEngineStatusText =>
        YouTubeLabEngineInstalled
            ? $"Zapret2 готов: {_youtubeLabEngineDirectory}"
            : _youtubeLabEngineInstallMessage;
    public string YouTubeLabEngineInstallProgressText =>
        _youtubeLabEngineInstallInProgress
            ? $"{_youtubeLabEngineInstallPercent}% · {_youtubeLabEngineInstallMessage}"
            : _youtubeLabEngineInstallMessage;
    public double YouTubeLabEngineInstallProgressValue => _youtubeLabEngineInstallPercent;
    public bool YouTubeLabCanInstallEngine =>
        _youtubeLabEngineInstaller is not null
        && !_youtubeLabEngineInstallInProgress
        && !YouTubeLabStatus.IsRunning
        && Zapret2Status.Winws2StateKnown
        && !Zapret2Status.Winws2Running;
    public bool YouTubeLabCanCancelEngineInstall =>
        _youtubeLabEngineInstallInProgress && _youtubeLabEngineInstallCancellation is not null;
    public bool YouTubeLabIsRunning => YouTubeLabStatus.IsRunning;
    public bool YouTubeLabCanStart =>
        _youtubeLabService is not null
        && YouTubeLabEngineInstalled
        && !YouTubeLabStatus.IsRunning
        && !_youtubeLabEngineInstallInProgress
        && !IsRunning
        && Zapret2Status.Winws2StateKnown
        && !Zapret2Status.Winws2Running;
    public bool YouTubeLabCanCancel => _youtubeLabService is not null && YouTubeLabStatus.IsRunning;
    public bool YouTubeLabCanApply =>
        _youtubeLabLastSuccessfulRun is { Success: true, BestCandidate: not null }
        && !YouTubeLabStatus.IsRunning
        && !_youtubeLabEngineInstallInProgress
        && !IsRunning
        && Zapret2Status.Winws2StateKnown
        && !Zapret2Status.Winws2Running;
    public bool YouTubeLabHasLogs =>
        (!string.IsNullOrWhiteSpace(YouTubeLabStatus.LogDirectory)
            && Directory.Exists(YouTubeLabStatus.LogDirectory))
        || (!string.IsNullOrWhiteSpace(_youtubeLabLastRun?.LogFilePath)
            && File.Exists(_youtubeLabLastRun.LogFilePath));
    public bool YouTubeLabHasResults =>
        (!string.IsNullOrWhiteSpace(YouTubeLabStatus.ResultDirectory)
            && Directory.Exists(YouTubeLabStatus.ResultDirectory))
        || (!string.IsNullOrWhiteSpace(_youtubeLabLastRun?.ResultDirectory)
            && Directory.Exists(_youtubeLabLastRun.ResultDirectory));

    private void InitializeYouTubeLab(
        IZapret2AdaptiveOptimizationService? service,
        Zapret2EngineInstaller? engineInstaller)
    {
        _youtubeLabEngineInstaller = engineInstaller;
        RefreshYouTubeLabEngineDirectory();
        _youtubeLabService = service;
        _youtubeLabLastRun = service?.LatestRun ?? service?.LastSuccessfulRun;
        _youtubeLabLastSuccessfulRun = service?.LastSuccessfulRun;
        _youtubeLabCurrentMessage = _youtubeLabLastRun?.Message;
        if (_youtubeLabService is not null)
            _youtubeLabService.Updated += OnYouTubeLabUpdated;

        OnPropertyChanged(nameof(YouTubeLabEngineInstalled));
        OnPropertyChanged(nameof(YouTubeLabEngineStatusText));
        InstallZapret2EngineCommand.NotifyCanExecuteChanged();
        StartYouTubeLabCommand.NotifyCanExecuteChanged();
    }

    private void OnYouTubeLabUpdated(AdaptiveOptimizationSnapshot snapshot)
    {
        void Notify()
        {
            OnPropertyChanged(nameof(YouTubeLabStatus));
            OnPropertyChanged(nameof(YouTubeLabEngineInstalled));
            OnPropertyChanged(nameof(YouTubeLabEngineStatusText));
            OnPropertyChanged(nameof(YouTubeLabProgressText));
            OnPropertyChanged(nameof(YouTubeLabProgressValue));
            OnPropertyChanged(nameof(YouTubeLabBestScoreText));
            OnPropertyChanged(nameof(YouTubeLabBestRecipeText));
            OnPropertyChanged(nameof(YouTubeLabResultText));
            OnPropertyChanged(nameof(YouTubeLabLogPath));
            OnPropertyChanged(nameof(YouTubeLabResultDirectory));
            OnPropertyChanged(nameof(YouTubeLabIsRunning));
            OnPropertyChanged(nameof(YouTubeLabCanStart));
            OnPropertyChanged(nameof(YouTubeLabCanCancel));
            OnPropertyChanged(nameof(YouTubeLabCanApply));
            OnPropertyChanged(nameof(YouTubeLabCanInstallEngine));
            OnPropertyChanged(nameof(YouTubeLabCanCancelEngineInstall));
            OnPropertyChanged(nameof(YouTubeLabHasLogs));
            OnPropertyChanged(nameof(YouTubeLabHasResults));
            StartYouTubeLabCommand.NotifyCanExecuteChanged();
            CancelYouTubeLabCommand.NotifyCanExecuteChanged();
            ApplyYouTubeLabBestCommand.NotifyCanExecuteChanged();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Notify();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        _ = dispatcher.BeginInvoke(new Action(Notify), DispatcherPriority.Background);
    }

    private bool CanStartYouTubeLab() => YouTubeLabCanStart;
    private bool CanCancelYouTubeLab() => YouTubeLabCanCancel;
    private bool CanInstallYouTubeLabEngine() => YouTubeLabCanInstallEngine;

    [RelayCommand(CanExecute = nameof(CanInstallYouTubeLabEngine))]
    private async Task InstallZapret2EngineAsync()
    {
        if (_youtubeLabEngineInstaller is null)
            return;

        // CanExecute is a UI convenience; re-check the live service state inside the command
        // so a delayed Dispatcher notification cannot start installation during a probe run.
        if (_youtubeLabService?.Current.IsRunning == true)
        {
            _youtubeLabEngineInstallMessage = "Сначала дождитесь завершения автономного подбора.";
            OnPropertyChanged(nameof(YouTubeLabEngineInstallProgressText));
            Logs.Add("[YouTube Lab] Установка Zapret2 отклонена: автономный подбор ещё выполняется.");
            return;
        }

        using var installCancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_youtubeLabEngineInstallSync)
        {
            if (_youtubeLabEngineInstallInProgress)
                return;

            _youtubeLabEngineInstallCancellation = installCancellation;
            _youtubeLabEngineInstallCompletion = completion;
            _youtubeLabEngineInstallInProgress = true;
        }

        _youtubeLabEngineInstallPercent = 0;
        _youtubeLabEngineInstallMessage = "Подготовка официального комплекта Zapret2…";
        NotifyYouTubeLabEngineInstallState();

        Logs.Add("[YouTube Lab] Начата установка/проверка официального комплекта Zapret2.");
        try
        {
            var progress = new Progress<Zapret2EngineInstallProgress>(item =>
            {
                if (Application.Current?.Dispatcher is not
                    { HasShutdownStarted: false, HasShutdownFinished: false })
                {
                    return;
                }

                _youtubeLabEngineInstallPercent = item.Percent;
                _youtubeLabEngineInstallMessage = item.Message;
                NotifyYouTubeLabEngineInstallState();
            });

            var result = await _youtubeLabEngineInstaller
                .InstallAsync(progress, installCancellation.Token)
                .ConfigureAwait(true);

            _youtubeLabEngineInstallPercent = 100;
            _youtubeLabEngineInstallMessage = result.Message;
            if (result.Success)
                RefreshYouTubeLabEngineDirectory();

            if (result.Success && IsZapret2Selected)
                InitializeZapret2Profiles();

            Logs.Add("[YouTube Lab] " + result.Message);
            AddToRecentLogs(result.Success
                ? "✅ Комплект Zapret2 готов"
                : "⚠️ Комплект Zapret2 не установлен");
        }
        catch (OperationCanceledException) when (installCancellation.IsCancellationRequested)
        {
            _youtubeLabEngineInstallMessage = "Установка Zapret2 отменена.";
            Logs.Add("[YouTube Lab] " + _youtubeLabEngineInstallMessage);
            AddToRecentLogs("⏹ Установка Zapret2 отменена");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _youtubeLabEngineInstallMessage = "Ошибка установки Zapret2: " + exception.Message;
            Logs.Add("[YouTube Lab] ❌ " + _youtubeLabEngineInstallMessage);
            AddToRecentLogs("❌ Ошибка установки Zapret2");
        }
        finally
        {
            lock (_youtubeLabEngineInstallSync)
            {
                if (ReferenceEquals(_youtubeLabEngineInstallCancellation, installCancellation))
                    _youtubeLabEngineInstallCancellation = null;
                if (ReferenceEquals(_youtubeLabEngineInstallCompletion, completion))
                    _youtubeLabEngineInstallCompletion = null;
                _youtubeLabEngineInstallInProgress = false;
            }

            completion.TrySetResult(true);
            if (Application.Current?.Dispatcher is
                { HasShutdownStarted: false, HasShutdownFinished: false })
            {
                NotifyYouTubeLabEngineInstallState();
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelYouTubeLabEngineInstall))]
    private void CancelZapret2EngineInstall()
    {
        lock (_youtubeLabEngineInstallSync)
            _youtubeLabEngineInstallCancellation?.Cancel();

        _youtubeLabEngineInstallMessage = "Отмена загрузки и установки Zapret2…";
        NotifyYouTubeLabEngineInstallState();
    }

    private bool CanCancelYouTubeLabEngineInstall() => YouTubeLabCanCancelEngineInstall;

    private void RefreshYouTubeLabEngineDirectory()
    {
        _youtubeLabEngineDirectory = Zapret2EngineLocator.FindEngineDirectory();
        OnPropertyChanged(nameof(YouTubeLabEngineInstalled));
        OnPropertyChanged(nameof(YouTubeLabEngineStatusText));
        NotifyYouTubeLabAvailability();
    }

    private void NotifyYouTubeLabAvailability()
    {
        OnPropertyChanged(nameof(YouTubeLabCanInstallEngine));
        OnPropertyChanged(nameof(YouTubeLabCanStart));
        OnPropertyChanged(nameof(YouTubeLabCanApply));
        InstallZapret2EngineCommand.NotifyCanExecuteChanged();
        StartYouTubeLabCommand.NotifyCanExecuteChanged();
        ApplyYouTubeLabBestCommand.NotifyCanExecuteChanged();
    }

    private void NotifyYouTubeLabEngineInstallState()
    {
        OnPropertyChanged(nameof(YouTubeLabEngineInstalled));
        OnPropertyChanged(nameof(YouTubeLabEngineStatusText));
        OnPropertyChanged(nameof(YouTubeLabEngineInstallProgressText));
        OnPropertyChanged(nameof(YouTubeLabEngineInstallProgressValue));
        NotifyYouTubeLabAvailability();
        OnPropertyChanged(nameof(YouTubeLabCanCancelEngineInstall));
        CancelZapret2EngineInstallCommand.NotifyCanExecuteChanged();
    }

    private bool CanApplyYouTubeLabBest() => YouTubeLabCanApply;

    [RelayCommand(CanExecute = nameof(CanStartYouTubeLab))]
    private async Task StartYouTubeLabAsync()
    {
        if (_youtubeLabService is null)
            return;

        if (_youtubeLabEngineInstallInProgress)
        {
            _youtubeLabCurrentMessage = "Дождитесь завершения установки Zapret2.";
            OnPropertyChanged(nameof(YouTubeLabResultText));
            return;
        }

        if (!YouTubeLabEngineInstalled)
        {
            _youtubeLabCurrentMessage = "Сначала установите совместимый комплект Zapret2.";
            OnPropertyChanged(nameof(YouTubeLabResultText));
            Logs.Add("[YouTube Lab] Запуск отклонён: winws2 не установлен.");
            return;
        }

        _youtubeLabCurrentMessage = "Запускается автономный подбор Zapret2…";
        OnPropertyChanged(nameof(YouTubeLabResultText));

        Logs.Add("[YouTube Lab] Запуск автономного подбора Zapret2.");
        AddToRecentLogs("🧪 Запущен подбор YouTube / Zapret2");

        try
        {
            var result = await _youtubeLabService.StartAsync(
                new AdaptiveOptimizationOptions(),
                CancellationToken.None).ConfigureAwait(true);

            _youtubeLabLastRun = result;
            if (result.Success)
                _youtubeLabLastSuccessfulRun = result;
            _youtubeLabCurrentMessage = result.Message;
            OnPropertyChanged(nameof(YouTubeLabLastRun));
            OnPropertyChanged(nameof(YouTubeLabResultText));
            OnPropertyChanged(nameof(YouTubeLabBestScoreText));
            OnPropertyChanged(nameof(YouTubeLabBestRecipeText));
            OnPropertyChanged(nameof(YouTubeLabLogPath));
            OnPropertyChanged(nameof(YouTubeLabResultDirectory));
            OnPropertyChanged(nameof(YouTubeLabCanApply));
            OnPropertyChanged(nameof(YouTubeLabHasResults));

            Logs.Add($"[YouTube Lab] {result.Message}");
            if (!string.IsNullOrWhiteSpace(result.LogFilePath))
                Logs.Add($"[YouTube Lab] Журнал: {result.LogFilePath}");
            if (!string.IsNullOrWhiteSpace(result.ResultDirectory))
                Logs.Add($"[YouTube Lab] Результаты: {result.ResultDirectory}");

            AddToRecentLogs(result.Success
                ? "✅ Подбор YouTube / Zapret2 завершён"
                : result.Cancelled ? "⏹ Подбор YouTube / Zapret2 отменён"
                : "⚠️ Подбор YouTube / Zapret2 завершился без результата");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logs.Add($"[YouTube Lab] ❌ Ошибка запуска подбора: {exception.Message}");
            AddToRecentLogs("❌ Ошибка YouTube Adaptive Lab");
        }
        finally
        {
            OnYouTubeLabUpdated(_youtubeLabService.Current);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelYouTubeLab))]
    private async Task CancelYouTubeLabAsync()
    {
        if (_youtubeLabService is null)
            return;

        Logs.Add("[YouTube Lab] Запрошена отмена. Текущая проба будет остановлена и очищена.");
        await _youtubeLabService.CancelAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanApplyYouTubeLabBest))]
    private async Task ApplyYouTubeLabBestAsync()
    {
        var recipe = _youtubeLabLastSuccessfulRun?.BestCandidate?.Recipe;
        if (recipe is null || _youtubeLabStatusService is null || _zapret2StatusService is null)
            return;

        // CanExecute is only a UI convenience. Re-check the active experiment inside the
        // command so a delayed click cannot start a production profile between test probes.
        if (_youtubeLabService?.Current.IsRunning == true || YouTubeLabStatus.IsRunning)
        {
            Logs.Add("[YouTube Lab] Применение запрещено: автономный подбор ещё выполняется.");
            return;
        }

        if (_youtubeLabEngineInstallInProgress)
        {
            Logs.Add("[YouTube Lab] Применение запрещено: выполняется установка Zapret2.");
            return;
        }

        if (IsRunning || !Zapret2Status.Winws2StateKnown || Zapret2Status.Winws2Running)
        {
            Logs.Add("[YouTube Lab] Применение отменено: остановите защиту и дождитесь подтверждённого состояния winws2.");
            return;
        }

        if (!IsZapret2Selected)
            SelectedComponent = "zapret2";

        try
        {
            // Переопределяем старый путь к winws2.exe и ifIndex сохранённой проверкой:
            // они могли измениться после обновления приложения или смены адаптера.
            var request = await _youtubeLabService!.CreateStartRequestAsync(
                recipe,
                CancellationToken.None).ConfigureAwait(true);
            _zapret2UserStopped = false;
            var result = await _zapret2StatusService.StartAsync(request, CancellationToken.None)
                .ConfigureAwait(true);
            Logs.Add("[YouTube Lab] " + result.Message);
            AddToRecentLogs(result.Success
                ? "🚀 Запущена подобранная стратегия Zapret2"
                : "⚠️ Не удалось запустить подобранную стратегию");
            await RefreshZapret2StatusAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logs.Add($"[YouTube Lab] ❌ Ошибка применения результата: {exception.Message}");
        }
    }

    [RelayCommand]
    private void OpenYouTubeLabLogs()
    {
        var path = YouTubeLabStatus.LogDirectory;
        if (string.IsNullOrWhiteSpace(path) && _youtubeLabLastRun?.LogFilePath is { } logFile)
            path = Path.GetDirectoryName(logFile);
        OpenDirectory(path);
    }

    [RelayCommand]
    private void OpenYouTubeLabResults()
    {
        OpenDirectory(YouTubeLabStatus.ResultDirectory ?? _youtubeLabLastRun?.ResultDirectory);
    }

    private static void OpenDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Ошибка открытия каталога не должна влиять на работу сетевого оптимизатора.
        }
    }

    private async Task StopYouTubeLabForShutdownAsync()
    {
        Task? pendingEngineInstall;
        lock (_youtubeLabEngineInstallSync)
        {
            _youtubeLabEngineInstallCancellation?.Cancel();
            pendingEngineInstall = _youtubeLabEngineInstallCompletion?.Task;
        }

        if (pendingEngineInstall is not null)
        {
            try
            {
                await pendingEngineInstall.ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Logs.Add($"[YouTube Lab] Ошибка ожидания отмены установки Zapret2: {exception.Message}");
            }
        }

        if (_youtubeLabService is null)
            return;

        try
        {
            await _youtubeLabService.CancelAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logs.Add($"[YouTube Lab] Ошибка завершения подбора при выходе: {exception.Message}");
        }
    }

    private void DisposeYouTubeLab()
    {
        if (_youtubeLabService is not null)
            _youtubeLabService.Updated -= OnYouTubeLabUpdated;
    }
}
