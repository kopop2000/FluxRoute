using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel
{
    private IZapret2AdaptiveOptimizationService? _youtubeLabService;
    private AdaptiveOptimizationRunResult? _youtubeLabLastRun;
    private string? _youtubeLabCurrentMessage;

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
        YouTubeLabSavedRunMatchesCurrent
            && _youtubeLabLastRun?.BestCandidate?.Score is { } savedScore
                ? $"{savedScore:0.00} / 100"
                : YouTubeLabStatus.BestScore is { } score
                    ? $"{score:0.00} / 100"
                    : "Пока нет результата";

    public string YouTubeLabBestRecipeText =>
        (YouTubeLabSavedRunMatchesCurrent ? _youtubeLabLastRun?.BestCandidate?.Recipe.DisplayName : null)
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

    public bool YouTubeLabIsRunning => YouTubeLabStatus.IsRunning;
    public bool YouTubeLabCanStart => _youtubeLabService is not null && !YouTubeLabStatus.IsRunning;
    public bool YouTubeLabCanCancel => _youtubeLabService is not null && YouTubeLabStatus.IsRunning;
    private bool YouTubeLabSavedRunMatchesCurrent =>
        _youtubeLabLastRun is not null
        && (YouTubeLabStatus.RunId is null
            || string.Equals(YouTubeLabStatus.RunId, _youtubeLabLastRun.RunId, StringComparison.Ordinal));

    public bool YouTubeLabCanApply =>
        _youtubeLabLastRun is { Success: true, BestCandidate: not null }
        && YouTubeLabSavedRunMatchesCurrent
        && !YouTubeLabStatus.IsRunning;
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

    private void InitializeYouTubeLab(IZapret2AdaptiveOptimizationService? service)
    {
        if (service is null)
            return;

        _youtubeLabService = service;
        _youtubeLabLastRun = service.LatestRun ?? service.LastSuccessfulRun;
        _youtubeLabCurrentMessage = _youtubeLabLastRun?.Message;
        _youtubeLabService.Updated += OnYouTubeLabUpdated;
    }

    private void OnYouTubeLabUpdated(AdaptiveOptimizationSnapshot snapshot)
    {
        void Notify()
        {
            OnPropertyChanged(nameof(YouTubeLabStatus));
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
    private bool CanApplyYouTubeLabBest() => YouTubeLabCanApply;

    [RelayCommand(CanExecute = nameof(CanStartYouTubeLab))]
    private async Task StartYouTubeLabAsync()
    {
        if (_youtubeLabService is null)
            return;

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
        var recipe = _youtubeLabLastRun?.BestCandidate?.Recipe;
        if (recipe is null || _youtubeLabStatusService is null || _zapret2StatusService is null)
            return;

        if (IsRunning || Zapret2Status.Winws2Running)
        {
            Logs.Add("[YouTube Lab] Применение отменено: сначала остановите уже работающую защиту.");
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
