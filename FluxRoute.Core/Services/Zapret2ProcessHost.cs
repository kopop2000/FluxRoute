using System.Diagnostics;
using FluxRoute.Core.Models;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Core.Services;

/// <summary>Ограниченный адаптер процесса winws2 без зависимости UI от System.Diagnostics.</summary>
public sealed class Zapret2ProcessHost : IZapret2ProcessHost, IDisposable
{
    private static readonly string[] ConflictingProcessNames =
        ["winws", "nfqws2", "nfqws", "goodbyedpi"];

    private readonly ILogger<Zapret2ProcessHost> _logger;
    private readonly Func<string, Process[]> _getProcessesByName;
    private readonly Func<int, string?> _processPathResolver;
    private readonly Func<IReadOnlyList<string>> _getKnownEngineExecutables;
    private readonly Dictionary<int, OwnedProcessIdentity> _ownedProcesses = [];
    private readonly object _ownershipGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private volatile bool _disposed;

    public Zapret2ProcessHost(ILogger<Zapret2ProcessHost> logger)
        : this(logger, Process.GetProcessesByName)
    {
    }

    internal Zapret2ProcessHost(
        ILogger<Zapret2ProcessHost> logger,
        Func<string, Process[]> getProcessesByName)
        : this(
            logger,
            getProcessesByName,
            ProcessPathResolver.Resolve,
            GetKnownEngineExecutables)
    {
    }

    internal Zapret2ProcessHost(
        ILogger<Zapret2ProcessHost> logger,
        Func<string, Process[]> getProcessesByName,
        Func<int, string?> processPathResolver,
        Func<IReadOnlyList<string>> getKnownEngineExecutables)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getProcessesByName = getProcessesByName ?? throw new ArgumentNullException(nameof(getProcessesByName));
        _processPathResolver = processPathResolver ?? throw new ArgumentNullException(nameof(processPathResolver));
        _getKnownEngineExecutables = getKnownEngineExecutables ?? throw new ArgumentNullException(nameof(getKnownEngineExecutables));
    }

    public Zapret2ProcessSnapshot Snapshot()
    {
        if (_disposed)
        {
            return new Zapret2ProcessSnapshot(
                false,
                Array.Empty<int>(),
                "Служба управления winws2 уже завершена.",
                IsKnown: false);
        }

        Process[]? processes = null;
        try
        {
            processes = _getProcessesByName("winws2");
            var ids = new List<int>(processes.Length);
            var retainedHandles = new HashSet<Process>();

            // Resolve and validate the installed runtime only if we actually encounter
            // an unowned winws2 process. Normal status polling for an already-owned process
            // must not re-hash the complete pinned runtime on every snapshot.
            HashSet<string>? knownEngineExecutables = null;

            foreach (var process in processes)
            {
                try
                {
                    if (process.HasExited)
                        continue;

                    var processId = process.Id;
                    ids.Add(processId);
                    var startTimeUtcTicks = TryGetStartTimeUtcTicks(process);
                    var existingIdentity = GetLiveOwnedIdentity(processId);

                    if (existingIdentity is not null)
                    {
                        // Уже удерживаем точный Process handle из Process.Start или
                        // предыдущего снимка. Не заменяем его новым handle по одному PID.
                        continue;
                    }

                    knownEngineExecutables ??= _getKnownEngineExecutables()
                        .Select(Path.GetFullPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    string? executablePath;
                    try
                    {
                        executablePath = _processPathResolver(processId);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _logger.LogDebug(exception,
                            "Не удалось получить путь winws2 PID {ProcessId}; процесс останется внешним/неподтверждённым.",
                            processId);
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(executablePath)
                        || !knownEngineExecutables.Contains(Path.GetFullPath(executablePath)))
                    {
                        continue;
                    }

                    // Восстанавливаем владение после аварийного закрытия FluxRoute только
                    // для exe по точному пути одной из папок движка этого приложения.
                    var adopted = new OwnedProcessIdentity(
                        processId,
                        Path.GetFullPath(executablePath),
                        startTimeUtcTicks,
                        ProfileConfirmed: false,
                        process);

                    lock (_ownershipGate)
                    {
                        if (_disposed)
                            continue;

                        if (_ownedProcesses.TryGetValue(processId, out var current)
                            && !current.ProcessHandle.HasExited)
                        {
                            continue;
                        }

                        if (_ownedProcesses.Remove(processId, out var stale))
                            stale.ProcessHandle.Dispose();

                        _ownedProcesses[processId] = adopted;
                        retainedHandles.Add(process);
                    }
                }
                catch (Exception exception) when (
                    exception is ArgumentException or InvalidOperationException
                        or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Процесс завершился или его метаданные недоступны; не принимаем его под владение.
                }
                finally
                {
                    if (!retainedHandles.Contains(process))
                        process.Dispose();
                }
            }

            var distinctIds = ids.Distinct().Order().ToArray();
            int[] ownedIds;
            int[] profileConfirmedIds;
            lock (_ownershipGate)
            {
                var owned = new List<int>(_ownedProcesses.Count);
                foreach (var identity in _ownedProcesses.Values)
                {
                    if (identity.ProcessHandle.HasExited)
                        continue;

                    owned.Add(identity.ProcessId);
                }

                ownedIds = owned
                    .Where(distinctIds.Contains)
                    .Distinct()
                    .Order()
                    .ToArray();
                profileConfirmedIds = _ownedProcesses.Values
                    .Where(identity => !identity.ProcessHandle.HasExited && identity.ProfileConfirmed)
                    .Select(identity => identity.ProcessId)
                    .Where(distinctIds.Contains)
                    .Distinct()
                    .Order()
                    .ToArray();
            }

            return new Zapret2ProcessSnapshot(
                distinctIds.Length > 0,
                distinctIds,
                distinctIds.Length > 0
                    ? $"Найдено процессов winws2: {distinctIds.Length}."
                    : "Процесс winws2 не найден.")
            {
                OwnedProcessIds = ownedIds,
                ProfileConfirmedProcessIds = profileConfirmedIds
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (processes is not null)
            {
                foreach (var process in processes)
                {
                    bool isRetained;
                    lock (_ownershipGate)
                    {
                        isRetained = _ownedProcesses.Values.Any(identity =>
                            ReferenceEquals(identity.ProcessHandle, process));
                    }

                    // Не закрываем handle, уже сохранённый в реестре владения: он нужен
                    // для последующей безопасной остановки даже после неудачного снимка.
                    if (!isRetained)
                        process.Dispose();
                }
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
        ObjectDisposedException.ThrowIf(_disposed, this);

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
            if (_disposed)
                return new(false, "Служба управления winws2 уже завершена.");

            var snapshot = Snapshot();
            if (!snapshot.IsKnown)
                return new(false, snapshot.Detail);

            if (snapshot.IsRunning)
                return new(false, "Процесс winws2 уже запущен.");

            var conflictingProcess = FindConflictingProcess();
            if (conflictingProcess is not null)
                return new(false, conflictingProcess);

            ct.ThrowIfCancellationRequested();
            var process = await Task.Run(() =>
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

            long? startTimeUtcTicks = null;
            try
            {
                startTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Сам handle Process всё равно однозначно ссылается на созданный нами процесс.
                // Не выбрасываем уже запущенный процесс из учёта только из-за недоступных метаданных.
                _logger.LogWarning(exception,
                    "Не удалось получить время старта собственного winws2 (PID {ProcessId}); остановка будет выполняться по сохранённому handle.",
                    process.Id);
            }

            var identity = new OwnedProcessIdentity(
                process.Id,
                executablePath,
                startTimeUtcTicks,
                ProfileConfirmed: true,
                process);

            lock (_ownershipGate)
                _ownedProcesses[identity.ProcessId] = identity;

            _logger.LogInformation(
                "Запущен winws2, PID: {ProcessId}, executable={ExecutablePath}, профиль: {Profile}",
                identity.ProcessId,
                identity.ExecutablePath,
                request.ActiveProfile);

            if (ct.IsCancellationRequested)
            {
                // Отмена могла прийти сразу после Process.Start. Останавливаем именно тот
                // Process handle, который вернул запуск, а не переоткрываем возможный повторный PID.
                var stop = await StopOwnedProcessAsync(identity, CancellationToken.None).ConfigureAwait(false);
                if (stop.SafeToForget)
                    ForgetOwnedProcess(identity.ProcessId);

                return new(false, stop.Stopped
                    ? "Запуск winws2 отменён; созданный процесс остановлен."
                    : "Запуск winws2 отменён; созданный процесс уже завершился.");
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
        ObjectDisposedException.ThrowIf(_disposed, this);

        var gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            if (_disposed)
                return new(false, "Служба управления winws2 уже завершена.");

            // First take a fresh snapshot so a process left behind by a previous
            // FluxRoute instance can be adopted by exact engine path before we capture
            // the list of handles to stop.
            var beforeStop = Snapshot();

            OwnedProcessIdentity[] ownedProcesses;
            lock (_ownershipGate)
                ownedProcesses = _ownedProcesses.Values.ToArray();

            // Even when system-wide enumeration is temporarily unavailable, stop
            // processes for which this host already holds an exact Process handle.
            // If no owned handle exists, unknown state must remain a hard failure.
            if (!beforeStop.IsKnown && ownedProcesses.Length == 0)
                return new(false, beforeStop.Detail);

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

            var remaining = Snapshot();
            if (!remaining.IsKnown)
                return new(false, remaining.Detail);

            if (remaining.IsRunning)
            {
                const string message =
                    "В системе остаётся запущенный winws2, который не принадлежит текущему экземпляру FluxRoute. Чужой процесс оставлен без изменений.";
                _logger.LogWarning(
                    "Остановка winws2 завершена без вмешательства во внешний процесс. PID: {ProcessIds}",
                    remaining.ProcessIds);
                return new(false, message);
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

    private static IReadOnlyList<string> GetKnownEngineExecutables()
    {
        // Only recover orphaned processes from the engine directory that the shared locator
        // has accepted as compatible (including the pinned manifest/hash checks for the
        // FluxRoute-managed per-user runtime). A merely existing winws2.exe is not trusted.
        var engineDirectory = Zapret2EngineLocator.FindEngineDirectory();
        if (engineDirectory is null)
            return Array.Empty<string>();

        var executable = Zapret2EngineLocator.FindExecutablePath(engineDirectory);
        return string.IsNullOrWhiteSpace(executable)
            ? Array.Empty<string>()
            : [Path.GetFullPath(executable)];
    }

    private OwnedProcessIdentity? GetLiveOwnedIdentity(int processId)
    {
        lock (_ownershipGate)
        {
            if (!_ownedProcesses.TryGetValue(processId, out var identity))
                return null;

            if (!identity.ProcessHandle.HasExited)
                return identity;

            if (_ownedProcesses.Remove(processId, out var stale))
                stale.ProcessHandle.Dispose();

            return null;
        }
    }

    private static long? TryGetStartTimeUtcTicks(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private string? FindConflictingProcess()
    {
        foreach (var processName in ConflictingProcessNames)
        {
            Process[] processes;
            try
            {
                processes = _getProcessesByName(processName);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception,
                    "Не удалось проверить конфликтующий процесс {ProcessName}; запуск winws2 запрещён.",
                    processName);
                return $"Не удалось безопасно проверить процессы {processName}. Запуск winws2 запрещён.";
            }

            try
            {
                var processIds = new List<int>(processes.Length);
                foreach (var process in processes)
                {
                    try
                    {
                        if (!process.HasExited)
                            processIds.Add(process.Id);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _logger.LogWarning(exception,
                            "Не удалось проверить процесс {ProcessName}; запуск winws2 запрещён.",
                            processName);
                        return $"Невозможно безопасно проверить процесс {processName}. Запуск winws2 запрещён.";
                    }
                }

                if (processIds.Count > 0)
                    return $"Обнаружен конфликтующий DPI-процесс {processName} (PID: {string.Join(", ", processIds)}). Сначала остановите его.";
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        return null;
    }

    private async Task<OwnedProcessStopResult> StopOwnedProcessAsync(
        OwnedProcessIdentity identity,
        CancellationToken cancellationToken)
    {
        var process = identity.ProcessHandle;
        if (process.HasExited)
            return new(false, true);

        if (identity.StartTimeUtcTicks is { } expectedStartTime)
        {
            var actualStartTime = process.StartTime.ToUniversalTime().Ticks;
            if (actualStartTime != expectedStartTime)
            {
                _logger.LogWarning(
                    "Время старта winws2 (PID {ProcessId}) не совпадает с сохранённым. Процесс не будет остановлен.",
                    identity.ProcessId);
                return new(false, true);
            }
        }

        // ProcessHandle был возвращён непосредственно Process.Start и не переоткрывается по PID.
        // Windows может переиспользовать PID, но сохранённый handle указывает только на исходный процесс.
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new(true, true);
    }

    private void ForgetOwnedProcess(int processId)
    {
        OwnedProcessIdentity? identity = null;
        lock (_ownershipGate)
        {
            if (_ownedProcesses.Remove(processId, out var removed))
                identity = removed;
        }

        identity?.ProcessHandle.Dispose();
    }

    public void Dispose()
    {
        // Wait for an in-flight Start/Stop before closing the retained process handles.
        // Do not dispose SemaphoreSlim itself: callers that were already queued must be
        // able to acquire it, observe _disposed, and return without throwing in finally.
        _operationGate.Wait();
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            lock (_ownershipGate)
            {
                foreach (var identity in _ownedProcesses.Values)
                    identity.ProcessHandle.Dispose();

                _ownedProcesses.Clear();
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private sealed record OwnedProcessIdentity(
        int ProcessId,
        string ExecutablePath,
        long? StartTimeUtcTicks,
        bool ProfileConfirmed,
        Process ProcessHandle);

    private readonly record struct OwnedProcessStopResult(bool Stopped, bool SafeToForget);
}
