using System.Diagnostics;
using FluxRoute.Core.Models;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Core.Services;

/// <summary>Ограниченный адаптер процесса winws2 без зависимости UI от System.Diagnostics.</summary>
public sealed class Zapret2ProcessHost : IZapret2ProcessHost
{
    private readonly ILogger<Zapret2ProcessHost> _logger;
    private readonly Func<string, Process[]> _getProcessesByName;
    private readonly Dictionary<int, OwnedProcessIdentity> _ownedProcesses = [];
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
        Process[]? processes = null;
        try
        {
            processes = _getProcessesByName("winws2");
            var ids = new List<int>(processes.Length);

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                        ids.Add(process.Id);
                }
                catch (ArgumentException)
                {
                    // Процесс успел завершиться после перечисления.
                }
                catch (InvalidOperationException)
                {
                    // Процесс успел завершиться между проверкой и чтением PID.
                }
                finally
                {
                    process.Dispose();
                }
            }

            var distinctIds = ids.Distinct().Order().ToArray();
            return new Zapret2ProcessSnapshot(
                distinctIds.Length > 0,
                distinctIds,
                distinctIds.Length > 0
                    ? $"Найдено процессов winws2: {distinctIds.Length}."
                    : "Процесс winws2 не найден.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (processes is not null)
            {
                foreach (var process in processes)
                    process.Dispose();
            }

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

        var executablePath = Path.GetFullPath(request.ExecutablePath);
        var workingDirectory = Path.GetFullPath(request.WorkingDirectory);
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
            using var process = await Task.Run(() =>
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    WorkingDirectory = workingDirectory,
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

            var identity = new OwnedProcessIdentity(
                process.Id,
                executablePath,
                process.StartTime.ToUniversalTime().Ticks);

            lock (_ownershipGate)
                _ownedProcesses[identity.ProcessId] = identity;

            _logger.LogInformation(
                "Запущен winws2, PID: {ProcessId}, профиль: {Profile}",
                identity.ProcessId,
                request.ActiveProfile);

            if (ct.IsCancellationRequested)
            {
                // Отмена могла прийти сразу после Process.Start. Сначала завершаем именно
                // созданный процесс, затем возвращаем управление вызывающему коду.
                var stop = await StopOwnedProcessAsync(identity, CancellationToken.None).ConfigureAwait(false);
                if (stop.SafeToForget)
                    ForgetOwnedProcess(identity.ProcessId);

                return new(false, stop.Stopped
                    ? "Запуск winws2 отменён; созданный процесс остановлен."
                    : "Запуск winws2 отменён; процесс успел завершиться.");
            }

            return new(true, $"winws2 запущен, PID: {identity.ProcessId}.", identity.ProcessId);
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

            OwnedProcessIdentity[] ownedProcesses;
            lock (_ownershipGate)
                ownedProcesses = _ownedProcesses.Values.ToArray();

            var stopped = 0;
            foreach (var identity in ownedProcesses)
            {
                ct.ThrowIfCancellationRequested();
                var result = await StopOwnedProcessAsync(identity, ct).ConfigureAwait(false);
                if (result.Stopped)
                    stopped++;

                if (result.SafeToForget)
                    ForgetOwnedProcess(identity.ProcessId);
            }

            _logger.LogInformation("Остановлено собственных процессов winws2: {Count}.", stopped);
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

    internal static bool MatchesIdentity(
        int expectedProcessId,
        string expectedExecutablePath,
        long expectedStartTimeUtcTicks,
        int actualProcessId,
        string? actualExecutablePath,
        long actualStartTimeUtcTicks)
    {
        if (expectedProcessId <= 0
            || expectedProcessId != actualProcessId
            || expectedStartTimeUtcTicks != actualStartTimeUtcTicks
            || string.IsNullOrWhiteSpace(expectedExecutablePath)
            || string.IsNullOrWhiteSpace(actualExecutablePath))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(expectedExecutablePath),
                Path.GetFullPath(actualExecutablePath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task<OwnedProcessStopResult> StopOwnedProcessAsync(
        OwnedProcessIdentity identity,
        CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(identity.ProcessId);
        }
        catch (ArgumentException)
        {
            // PID больше не существует — запись владения устарела.
            return new(false, true);
        }

        using (process)
        {
            if (process.HasExited)
                return new(false, true);

            var actualStartTime = process.StartTime.ToUniversalTime().Ticks;
            var actualExecutablePath = ProcessPathResolver.Resolve(identity.ProcessId);
            if (string.IsNullOrWhiteSpace(actualExecutablePath))
            {
                throw new InvalidOperationException(
                    $"Не удалось проверить путь процесса winws2 (PID {identity.ProcessId}). Процесс не будет остановлен без подтверждения принадлежности.");
            }

            if (!MatchesIdentity(
                identity.ProcessId,
                identity.ExecutablePath,
                identity.StartTimeUtcTicks,
                process.Id,
                actualExecutablePath,
                actualStartTime))
            {
                _logger.LogWarning(
                    "PID {ProcessId} больше не принадлежит запущенному FluxRoute winws2. Чужой процесс оставлен без изменений.",
                    identity.ProcessId);
                return new(false, true);
            }

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new(true, true);
        }
    }

    private void ForgetOwnedProcess(int processId)
    {
        lock (_ownershipGate)
            _ownedProcesses.Remove(processId);
    }

    private sealed record OwnedProcessIdentity(
        int ProcessId,
        string ExecutablePath,
        long StartTimeUtcTicks);

    private readonly record struct OwnedProcessStopResult(bool Stopped, bool SafeToForget);
}
