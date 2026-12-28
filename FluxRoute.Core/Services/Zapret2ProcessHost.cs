using System.Diagnostics;
using FluxRoute.Core.Models;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Core.Services;

/// <summary>Ограниченный адаптер процесса winws2 без зависимости UI от System.Diagnostics.</summary>
public sealed class Zapret2ProcessHost : IZapret2ProcessHost
{
    private readonly ILogger<Zapret2ProcessHost> _logger;
    private readonly Func<string, Process[]> _getProcessesByName;
    private readonly HashSet<int> _ownedProcessIds = [];
    private readonly object _ownershipGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public Zapret2ProcessHost(ILogger<Zapret2ProcessHost> logger)
        : this(logger, Process.GetProcessesByName)
    {
    }

    internal Zapret2ProcessHost(
        ILogger<Zapret2ProcessHost> logger,
        Func<string, Process[]> getProcessesByName)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getProcessesByName = getProcessesByName ?? throw new ArgumentNullException(nameof(getProcessesByName));
    }

    public Zapret2ProcessSnapshot Snapshot()
    {
        try
        {
            var ids = _getProcessesByName("winws2")
                .Select(process =>
                {
                    try
                    {
                        return process.HasExited ? 0 : process.Id;
                    }
                    catch (ArgumentException)
                    {
                        // Процесс успел завершиться после перечисления.
                        return 0;
                    }
                    catch (InvalidOperationException)
                    {
                        // Процесс успел завершиться между проверкой и чтением PID.
                        return 0;
                    }
                    finally
                    {
                        process.Dispose();
                    }
                })
                .Where(id => id > 0)
                .Distinct()
                .Order()
                .ToArray();

            return new Zapret2ProcessSnapshot(
                ids.Length > 0,
                ids,
                ids.Length > 0
                    ? $"Найдено процессов winws2: {ids.Length}."
                    : "Процесс winws2 не найден.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Не удалось получить состояние процесса winws2; запуск будет заблокирован.");
            return new Zapret2ProcessSnapshot(
                false,
                Array.Empty<int>(),
                "Невозможно безопасно проверить процессы winws2. Повторите проверку с правами администратора.",
                IsKnown: false);
        }
    }

    public async Task<Zapret2OperationResult> StartAsync(
        Zapret2StartRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.ExecutablePath) || !File.Exists(request.ExecutablePath))
            return new(false, $"winws2.exe не найден: {request.ExecutablePath}");

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
            return new(false, $"Рабочая папка Zapret2 не найдена: {request.WorkingDirectory}");

        var gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            var snapshot = Snapshot();
            if (!snapshot.IsKnown)
                return new(false, snapshot.Detail);

            if (snapshot.IsRunning)
                return new(false, "Процесс winws2 уже запущен.");

            ct.ThrowIfCancellationRequested();
            var process = await Task.Run(() =>
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = request.ExecutablePath,
                    WorkingDirectory = request.WorkingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                foreach (var argument in request.Arguments)
                    startInfo.ArgumentList.Add(argument);

                return Process.Start(startInfo);
            }, ct).ConfigureAwait(false);

            if (process is null)
                return new(false, "Не удалось создать процесс winws2.");

            var processId = process.Id;
            process.Dispose();
            lock (_ownershipGate)
                _ownedProcessIds.Add(processId);

            _logger.LogInformation(
                "Запущен winws2, PID: {ProcessId}, профиль: {Profile}",
                processId,
                request.ActiveProfile);

            if (ct.IsCancellationRequested)
            {
                // Отмена могла прийти сразу после Process.Start. PID уже зарегистрирован,
                // поэтому останавливаем именно свой процесс до освобождения operation gate.
                await StopOwnedProcessAsync(processId, CancellationToken.None).ConfigureAwait(false);
                return new(false, "Запуск winws2 отменён.");
            }

            return new(true, $"winws2 запущен, PID: {processId}.", processId);
        }
        catch (OperationCanceledException)
        {
            return new(false, "Запуск winws2 отменён.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Ошибка запуска winws2.");
            return new(false, $"Ошибка запуска winws2: {exception.Message}");
        }
        finally
        {
            if (gateAcquired)
                _operationGate.Release();
        }
    }

    public async Task<Zapret2OperationResult> StopAsync(CancellationToken ct = default)
    {
        var gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            int[] ownedProcessIds;
            lock (_ownershipGate)
                ownedProcessIds = _ownedProcessIds.ToArray();

            var stopped = 0;
            foreach (var processId in ownedProcessIds)
            {
                ct.ThrowIfCancellationRequested();
                if (await StopOwnedProcessAsync(processId, ct).ConfigureAwait(false))
                    stopped++;
            }

            lock (_ownershipGate)
            {
                foreach (var processId in ownedProcessIds)
                    _ownedProcessIds.Remove(processId);
            }

            _logger.LogInformation("Остановлено процессов winws2: {Count}.", stopped);
            return new(
                true,
                stopped == 0
                    ? "Собственные активные процессы winws2 не найдены."
                    : $"Остановлено собственных процессов winws2: {stopped}.");
        }
        catch (OperationCanceledException)
        {
            return new(false, "Остановка winws2 отменена.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Ошибка остановки winws2.");
            return new(false, $"Ошибка остановки winws2: {exception.Message}");
        }
        finally
        {
            if (gateAcquired)
                _operationGate.Release();
        }
    }

    private async Task<bool> StopOwnedProcessAsync(int processId, CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return false;

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException)
        {
            // Процесс уже завершился.
            return false;
        }
        catch (InvalidOperationException)
        {
            // Процесс мог завершиться между проверкой и остановкой.
            return false;
        }
    }
}
