namespace FluxRoute.Core.Services;

/// <summary>Сведения о процессе движка для проверки принадлежности FluxRoute.</summary>
/// <param name="Pid">Идентификатор процесса.</param>
/// <param name="ProcessName">Имя образа без расширения (winws, winws2).</param>
/// <param name="ExecutablePath">Полный путь к исполняемому файлу, если его удалось получить.</param>
public sealed record EngineProcessInfo(
    int Pid,
    string ProcessName,
    string? ExecutablePath,
    long? StartTimeUtcTicks = null);

/// <summary>
/// Правила принадлежности процессов движка FluxRoute (ревью 4).
///
/// Приложение и обновлятор работают только со <b>своими</b> процессами: чужие <c>winws.exe</c>
/// (zapret, GoodbyeDPI, другой экземпляр FluxRoute из другого каталога) не завершаются.
/// Принадлежность определяется по пути исполняемого файла внутри каталога движка FluxRoute —
/// с проверкой границы каталога, чтобы <c>engine\bin-other\winws.exe</c> не считался своим.
/// </summary>
public static class OwnedProcessPolicy
{
    /// <summary>Имена процессов движка, которые могут запускаться FluxRoute.</summary>
    public static readonly IReadOnlyList<string> EngineProcessNames = ["winws", "winws2"];

    /// <summary>Каталог движка по каталогу установки приложения.</summary>
    public static string GetEngineDirectory(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        return Path.Combine(applicationDirectory, "engine");
    }

    /// <summary>
    /// Лежит ли файл внутри каталога (с учётом границы каталога: <c>engine\bin</c> не совпадает
    /// с <c>engine\bin-other</c>).
    /// </summary>
    public static bool IsInsideDirectory(string? filePath, string? directory)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directory))
            return false;

        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string normalizedFile;
        try
        {
            normalizedFile = Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }

        var prefix = normalizedDirectory + Path.DirectorySeparatorChar;
        return normalizedFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Перечисляет процессы движка с путями исполняемых файлов (pathResolver подменяется в тестах).
    /// </summary>
    public static IReadOnlyList<EngineProcessInfo> EnumerateEngineProcesses(Func<int, string?> pathResolver)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        return EnumerateEngineProcessesCore(
            pathResolver,
            System.Diagnostics.Process.GetProcessesByName).Processes;
    }

    private static (IReadOnlyList<EngineProcessInfo> Processes, bool EnumerationFailed)
        EnumerateEngineProcessesCore(
            Func<int, string?> pathResolver,
            Func<string, System.Diagnostics.Process[]> processEnumerator)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(processEnumerator);

        List<EngineProcessInfo> result = [];
        var enumerationFailed = false;

        foreach (var name in EngineProcessNames)
        {
            System.Diagnostics.Process[] processes;
            try
            {
                processes = processEnumerator(name);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Нельзя считать сбой системного API подтверждением отсутствия процессов.
                enumerationFailed = true;
                continue;
            }

            foreach (var process in processes)
            {
                try
                {
                    var processId = process.Id;
                    long? startTimeUtcTicks = null;
                    try
                    {
                        startTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // Без времени старта процесс можно учитывать, но нельзя безопасно завершать по PID.
                    }

                    string? executablePath;
                    try
                    {
                        executablePath = pathResolver(processId);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // Процесс найден, но путь не прочитан — классификатор пометит его Unknown.
                        executablePath = null;
                    }

                    result.Add(new EngineProcessInfo(processId, name, executablePath, startTimeUtcTicks));
                }
                catch (Exception exception) when (
                    exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Процесс завершился во время перечисления; повторно проверим состояние при следующем снимке.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return (result, enumerationFailed);
    }

    /// <summary>Перечисляет только свои процессы движка (по каталогу движка).</summary>
    public static IReadOnlyList<EngineProcessInfo> EnumerateOwned(
        string engineDirectory,
        Func<int, string?>? pathResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        return SelectOwned(EnumerateEngineProcesses(pathResolver ?? ProcessPathResolver.Resolve), engineDirectory);
    }

    /// <summary>Есть ли запущенные свои процессы движка.</summary>
    public static bool AnyOwnedRunning(string engineDirectory, Func<int, string?>? pathResolver = null) =>
        EnumerateOwned(engineDirectory, pathResolver).Count > 0;

    /// <summary>
    /// Завершает только свои процессы движка. Возвращает число завершённых.
    /// Чужие <c>winws.exe</c> не трогаются.
    /// </summary>
    public static int KillOwned(
        string engineDirectory,
        Func<int, string?>? pathResolver = null,
        Action<string>? onProgress = null)
    {
        var owned = EnumerateOwned(engineDirectory, pathResolver);
        var killed = 0;

        foreach (var process in owned)
        {
            try
            {
                if (process.StartTimeUtcTicks is null)
                {
                    onProgress?.Invoke(
                        $"⚠️ Не удалось подтвердить время старта {process.ProcessName} (PID {process.Pid}); процесс оставлен без изменений.");
                    continue;
                }

                using var handle = System.Diagnostics.Process.GetProcessById(process.Pid);
                if (handle.HasExited || !MatchesProcessIdentity(process, handle))
                {
                    onProgress?.Invoke(
                        $"⚠️ PID {process.Pid} больше не принадлежит исходному процессу {process.ProcessName}; новый процесс не затронут.");
                    continue;
                }

                handle.Kill(entireProcessTree: true);
                if (!handle.WaitForExit(5000))
                {
                    onProgress?.Invoke(
                        $"⚠️ Процесс {process.ProcessName} (PID {process.Pid}) не завершился за отведённое время.");
                    continue;
                }

                killed++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                onProgress?.Invoke($"⚠️ Не удалось завершить свой процесс {process.ProcessName} (PID {process.Pid}): {ex.Message}");
            }
        }

        if (killed > 0)
            onProgress?.Invoke($"⏹ Завершено своих процессов движка: {killed}");

        return killed;
    }

    /// <summary>
    /// Итог проверки процессов движка: сколько принадлежит FluxRoute и сколько имеют недоступный путь.
    /// Недоступный путь означает, что процесс может оказаться своим, поэтому освобождать единственный
    /// экземпляр нельзя, пока это не выяснено (ревью 16).
    /// </summary>
    public readonly record struct EngineProcessOwnership(
        int Owned,
        int Unknown,
        bool EnumerationFailed = false)
    {
        /// <summary>
        /// Возможен ли свой процесс: подтверждён, его путь недоступен для чтения
        /// или Windows не позволила завершить полное перечисление процессов.
        /// </summary>
        public bool MayBeOwned => Owned > 0 || Unknown > 0 || EnumerationFailed;
    }

    /// <summary>
    /// Классифицирует процессы с указанным именем по каталогам движка: строгая граница каталога
    /// (<c>engine-other</c> не принадлежит <c>engine</c>), а процесс с недоступным путём помечается как
    /// «неизвестный». Пути берутся без <c>MainModule</c> (в production — <c>QueryFullProcessImageName</c>),
    /// поэтому проверка не блокирует поток и не падает на чужих процессах с правами выше (ревью 16).
    /// </summary>
    public static EngineProcessOwnership ClassifyOwnership(
        IEnumerable<EngineProcessInfo> processes,
        IReadOnlyList<string> engineDirectories,
        string processName,
        bool enumerationFailed = false)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(engineDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);

        var owned = 0;
        var unknown = 0;

        foreach (var process in processes)
        {
            if (!string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.IsNullOrWhiteSpace(process.ExecutablePath))
            {
                unknown++;
                continue;
            }

            if (engineDirectories.Any(directory => IsInsideDirectory(process.ExecutablePath, directory)))
                owned++;
        }

        return new EngineProcessOwnership(owned, unknown, enumerationFailed);
    }

    /// <summary>Проверяет реальные процессы системы (путь получается без <c>MainModule</c>).</summary>
    public static EngineProcessOwnership CheckOwnership(
        IReadOnlyList<string> engineDirectories,
        string processName,
        Func<int, string?>? pathResolver = null)
    {
        ArgumentNullException.ThrowIfNull(engineDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);

        return CheckOwnershipCore(
            engineDirectories,
            processName,
            pathResolver ?? ProcessPathResolver.Resolve,
            System.Diagnostics.Process.GetProcessesByName);
    }

    internal static EngineProcessOwnership CheckOwnership(
        IReadOnlyList<string> engineDirectories,
        string processName,
        Func<int, string?> pathResolver,
        Func<string, System.Diagnostics.Process[]> processEnumerator)
    {
        ArgumentNullException.ThrowIfNull(engineDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(processEnumerator);

        return CheckOwnershipCore(engineDirectories, processName, pathResolver, processEnumerator);
    }

    private static EngineProcessOwnership CheckOwnershipCore(
        IReadOnlyList<string> engineDirectories,
        string processName,
        Func<int, string?> pathResolver,
        Func<string, System.Diagnostics.Process[]> processEnumerator)
    {
        var enumeration = EnumerateEngineProcessesCore(pathResolver, processEnumerator);
        return ClassifyOwnership(
            enumeration.Processes,
            engineDirectories,
            processName,
            enumeration.EnumerationFailed);
    }

    /// <summary>
    /// Проверяет, что открытый handle всё ещё относится к процессу, который был обнаружен ранее.
    /// Сверяются PID, время старта и полный путь, чтобы повторное использование PID не затронуло другой процесс.
    /// </summary>
    public static bool MatchesProcessIdentity(EngineProcessInfo expected, System.Diagnostics.Process actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.Pid <= 0
            || expected.StartTimeUtcTicks is null
            || string.IsNullOrWhiteSpace(expected.ExecutablePath))
        {
            return false;
        }

        try
        {
            if (actual.HasExited
                || actual.Id != expected.Pid
                || actual.StartTime.ToUniversalTime().Ticks != expected.StartTimeUtcTicks.Value)
            {
                return false;
            }

            var actualPath = ProcessPathResolver.Resolve(actual.Id);
            return !string.IsNullOrWhiteSpace(actualPath)
                && string.Equals(
                    Path.GetFullPath(actualPath),
                    Path.GetFullPath(expected.ExecutablePath),
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>Принадлежит ли процесс FluxRoute по пути исполняемого файла.</summary>
    public static bool IsOwned(EngineProcessInfo process, string engineDirectory)
    {
        ArgumentNullException.ThrowIfNull(process);
        return IsInsideDirectory(process.ExecutablePath, engineDirectory);
    }

    /// <summary>Отбирает только свои процессы из перечня процессов движка.</summary>
    public static IReadOnlyList<EngineProcessInfo> SelectOwned(
        IEnumerable<EngineProcessInfo> processes,
        string engineDirectory)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);

        return processes.Where(p => IsOwned(p, engineDirectory)).ToList();
    }

    /// <summary>
    /// PowerShell-команда для BAT обновлятора: завершает только процессы движка из каталога установки.
    /// Никаких глобальных <c>taskkill /IM winws.exe</c>.
    /// </summary>
    public static string BuildOwnedKillPowerShellCommand(string engineDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineDirectory));
        var escaped = directory
            .Replace("%", "%%", StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal);
        var names = string.Join(',', EngineProcessNames);

        return $"Get-Process {names} -ErrorAction SilentlyContinue | "
            + $"Where-Object {{ $_.Path -and $_.Path.StartsWith('{escaped}\\', [System.StringComparison]::OrdinalIgnoreCase) }} | "
            + "Stop-Process -Force -ErrorAction SilentlyContinue";
    }

    /// <summary>
    /// PowerShell-команда для BAT обновлятора: проверяет, остались ли свои процессы движка.
    /// Код выхода 1 — процессы есть, 0 — нет.
    /// </summary>
    public static string BuildOwnedRunningCheckPowerShellCommand(string engineDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineDirectory));
        var escaped = directory
            .Replace("%", "%%", StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal);
        var names = string.Join(',', EngineProcessNames);

        return $"if (Get-Process {names} -ErrorAction SilentlyContinue | "
            + $"Where-Object {{ $_.Path -and $_.Path.StartsWith('{escaped}\\', [System.StringComparison]::OrdinalIgnoreCase) }}) "
            + "{ exit 1 } else { exit 0 }";
    }
}
