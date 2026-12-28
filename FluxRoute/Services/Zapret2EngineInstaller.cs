using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Services;

public sealed record Zapret2EngineInstallProgress(int Percent, string Stage, string Message);

public sealed record Zapret2EngineInstallResult(
    bool Success,
    bool AlreadyInstalled,
    string InstalledDirectory,
    string Message);

/// <summary>
/// Скачивает закреплённый Windows-комплект Bol-Van, проверяет SHA-256 архива,
/// безопасно извлекает только zapret-winws и атомарно устанавливает его в данные пользователя.
/// Файлы Flowseal/Zapret1 не читаются, не заменяются и не перемещаются.
/// </summary>
public sealed class Zapret2EngineInstaller : IDisposable
{
    private const string Repository = "bol-van/zapret-win-bundle";
    private const string Commit = "6eb463a6758fb48cd101bc55dfd057e6e9d98af1";
    private const string ArchiveRoot = "zapret-win-bundle-" + Commit;
    private const string ArchiveUrl =
        "https://codeload.github.com/bol-van/zapret-win-bundle/zip/" + Commit;
    private const string ExpectedSha256 =
        "5f828239310fed0da587bc09eaa22742615b2a85cf41f55ff28128e22231c6de";
    private const long ExpectedArchiveBytes = 19_522_338;
    private const long MaximumExtractedBytes = 256L * 1024 * 1024;
    private const int MaximumArchiveEntries = 20_000;
    internal static readonly string[] RequiredRuntimeFiles =
    [
        "winws2.exe",
        "cygwin1.dll",
        "WinDivert.dll",
        "WinDivert64.sys",
        "lua/zapret-lib.lua",
        "lua/zapret-antidpi.lua"
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<Zapret2EngineInstaller> _logger;
    private readonly SemaphoreSlim _installGate = new(1, 1);

    public Zapret2EngineInstaller(
        IHttpClientFactory httpClientFactory,
        ILogger<Zapret2EngineInstaller> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string InstallDirectory => Zapret2EngineLocator.GetInstallDirectory();

    public bool IsInstalled => Zapret2EngineLocator.FindEngineDirectory() is not null;

    public async Task<Zapret2EngineInstallResult> InstallAsync(
        IProgress<Zapret2EngineInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Официальный Windows-комплект Zapret2 можно установить только в Windows.");

            if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Для этого комплекта требуется 64-разрядная Windows и 64-разрядный процесс FluxRoute.");

            // Всегда устанавливаем закреплённую версию в пользовательский каталог.
            // Совместимые старые папки приложения остаются нетронутыми как запасной вариант.
            var targetDirectory = InstallDirectory;
            if (Zapret2EngineLocator.IsCompatibleEngineDirectory(targetDirectory)
                && IsPinnedInstall(targetDirectory))
            {
                return new Zapret2EngineInstallResult(
                    true,
                    true,
                    targetDirectory,
                    "Закреплённая версия Zapret2 уже установлена и прошла проверку файлов.");
            }

            EnsureNoWinws2Processes();

            var localRoot = Path.GetDirectoryName(targetDirectory)
                ?? throw new InvalidOperationException("Не удалось определить каталог данных FluxRoute.");
            var downloadDirectory = Path.Combine(localRoot, "downloads");
            Directory.CreateDirectory(downloadDirectory);

            var archivePath = Path.Combine(downloadDirectory, "zapret-win-bundle-" + Commit + ".zip");
            if (!await IsVerifiedArchiveAsync(archivePath, cancellationToken).ConfigureAwait(false))
            {
                if (File.Exists(archivePath))
                    File.Delete(archivePath);

                var partialPath = archivePath + ".partial";
                TryDeleteFile(partialPath);
                try
                {
                    progress?.Report(new Zapret2EngineInstallProgress(0, "download", "Загружаю официальный Windows-комплект Zapret2 (около 19,5 МБ)."));
                    await DownloadArchiveAsync(partialPath, progress, cancellationToken).ConfigureAwait(false);

                    if (!await IsVerifiedArchiveAsync(partialPath, cancellationToken).ConfigureAwait(false))
                        throw new InvalidDataException("Скачанный ZIP не прошёл проверку размера и SHA-256. Установка остановлена.");

                    File.Move(partialPath, archivePath, overwrite: true);
                }
                finally
                {
                    TryDeleteFile(partialPath);
                }
            }
            else
            {
                progress?.Report(new Zapret2EngineInstallProgress(100, "download", "Проверенный архив найден в локальном кеше."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoWinws2Processes();

            var stagingDirectory = Path.Combine(localRoot, ".engine2-staging-" + Guid.NewGuid().ToString("N"));
            var backupDirectory = targetDirectory + ".backup-"
                + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss")
                + "-" + Guid.NewGuid().ToString("N")[..8];
            Directory.CreateDirectory(stagingDirectory);

            try
            {
                progress?.Report(new Zapret2EngineInstallProgress(0, "extract", "Проверяю ZIP и безопасно извлекаю только папку zapret-winws."));
                ExtractEngineDirectory(archivePath, stagingDirectory, ArchiveRoot);

                if (!Zapret2EngineLocator.IsCompatibleEngineDirectory(stagingDirectory))
                {
                    throw new InvalidDataException(
                        "В архиве отсутствует полный комплект winws2, Lua, WinDivert или Cygwin. Распакованная папка не будет установлена.");
                }

                var manifest = new
                {
                    schema = "fluxroute.zapret2.bundle.v1",
                    repository = Repository,
                    commit = Commit,
                    archiveUrl = ArchiveUrl,
                    archiveSha256 = ExpectedSha256,
                    archiveBytes = ExpectedArchiveBytes,
                    installedAtUtc = DateTimeOffset.UtcNow,
                    engineDirectory = targetDirectory,
                    runtimeFiles = ComputeRuntimeFileHashes(stagingDirectory)
                };
                await File.WriteAllTextAsync(
                    Path.Combine(stagingDirectory, "fluxroute-zapret2-bundle.json"),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoWinws2Processes();

                var hadPreviousDirectory = Directory.Exists(targetDirectory);
                if (hadPreviousDirectory)
                {
                    // Сохраняем предыдущий или настроенный вручную комплект как резервную копию.
                    Directory.Move(targetDirectory, backupDirectory);
                    _logger.LogWarning(
                        "Старая папка Zapret2 сохранена как резервная копия: {BackupDirectory}",
                        backupDirectory);
                }

                try
                {
                    Directory.Move(stagingDirectory, targetDirectory);
                }
                catch
                {
                    if (hadPreviousDirectory
                        && Directory.Exists(backupDirectory)
                        && !Directory.Exists(targetDirectory))
                    {
                        Directory.Move(backupDirectory, targetDirectory);
                    }
                    throw;
                }

                progress?.Report(new Zapret2EngineInstallProgress(100, "complete", "Официальный комплект Zapret2 установлен и проверен."));
                _logger.LogInformation(
                    "Установлен официальный Windows bundle {Repository}@{Commit}; SHA256={Sha256}; path={Path}.",
                    Repository, Commit, ExpectedSha256, targetDirectory);

                var message = hadPreviousDirectory
                    ? $"Zapret2 установлен. Предыдущая папка сохранена: {backupDirectory}"
                    : "Официальный комплект Zapret2 успешно установлен.";

                return new Zapret2EngineInstallResult(true, false, targetDirectory, message);
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Установка комплекта Zapret2 отменена пользователем.");
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Не удалось установить официальный комплект Zapret2.");
            throw;
        }
        finally
        {
            _installGate.Release();
        }
    }

    private async Task DownloadArchiveAsync(
        string destination,
        IProgress<Zapret2EngineInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ArchiveUrl);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("FluxRoute", "1.7.2"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/zip"));

        var client = _httpClientFactory.CreateClient();
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is { } contentLength
            && contentLength != ExpectedArchiveBytes)
        {
            throw new InvalidDataException(
                $"Размер архива по HTTP не совпадает с закреплённым значением: {contentLength} вместо {ExpectedArchiveBytes} байт.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[128 * 1024];
        long received = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            received += read;
            if (received > ExpectedArchiveBytes)
                throw new InvalidDataException("Сервер передал больше данных, чем содержит закреплённый архив.");

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            var percent = (int)Math.Clamp(received * 100d / ExpectedArchiveBytes, 0, 100);
            progress?.Report(new Zapret2EngineInstallProgress(
                percent,
                "download",
                $"Загружено {received / 1_048_576d:0.0} / {ExpectedArchiveBytes / 1_048_576d:0.0} МБ."));
        }

        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (received != ExpectedArchiveBytes)
            throw new InvalidDataException(
                $"Загрузка неполная: получено {received} из {ExpectedArchiveBytes} байт.");
    }

    private static async Task<bool> IsVerifiedArchiveAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return false;

        var info = new FileInfo(path);
        if (info.Length != ExpectedArchiveBytes)
            return false;

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(
            digest,
            Convert.FromHexString(ExpectedSha256));
    }

    internal static bool IsPinnedInstall(string engineDirectory)
    {
        var manifestPath = Path.Combine(engineDirectory, "fluxroute-zapret2-bundle.json");
        if (!File.Exists(manifestPath))
            return false;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("schema", out var schema)
                || !string.Equals(schema.GetString(), "fluxroute.zapret2.bundle.v1", StringComparison.Ordinal)
                || !root.TryGetProperty("repository", out var repository)
                || !string.Equals(repository.GetString(), Repository, StringComparison.Ordinal)
                || !root.TryGetProperty("commit", out var commit)
                || !string.Equals(commit.GetString(), Commit, StringComparison.Ordinal)
                || !root.TryGetProperty("archiveUrl", out var archiveUrl)
                || !string.Equals(archiveUrl.GetString(), ArchiveUrl, StringComparison.Ordinal)
                || !root.TryGetProperty("archiveSha256", out var archiveHash)
                || !string.Equals(archiveHash.GetString(), ExpectedSha256, StringComparison.OrdinalIgnoreCase)
                || !root.TryGetProperty("archiveBytes", out var archiveBytes)
                || !archiveBytes.TryGetInt64(out var archiveSize)
                || archiveSize != ExpectedArchiveBytes
                || !root.TryGetProperty("runtimeFiles", out var runtimeFiles)
                || runtimeFiles.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var relativePath in RequiredRuntimeFiles)
            {
                if (!runtimeFiles.TryGetProperty(relativePath, out var storedHash)
                    || storedHash.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var expectedHash = storedHash.GetString();
                if (!IsSha256Hex(expectedHash))
                    return false;

                var filePath = Path.Combine(
                    engineDirectory,
                    relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(filePath)
                    || (File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                var actualHash = ComputeFileSha256(filePath);
                if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expectedHash!),
                    Convert.FromHexString(actualHash)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or FormatException
                or ArgumentException)
        {
            return false;
        }
    }

    private static Dictionary<string, string> ComputeRuntimeFileHashes(string engineDirectory) =>
        RequiredRuntimeFiles.ToDictionary(
            relativePath => relativePath,
            relativePath => ComputeFileSha256(Path.Combine(
                engineDirectory,
                relativePath.Replace('/', Path.DirectorySeparatorChar))),
            StringComparer.Ordinal);

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 }
        && value.All(character =>
            character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');

    internal static void ExtractEngineDirectory(
        string archivePath,
        string destinationDirectory,
        string archiveRoot)
    {
        var prefix = archiveRoot + "/zapret-winws/";
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        var destinationPrefix = destinationRoot.TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > MaximumArchiveEntries)
            throw new InvalidDataException($"В ZIP слишком много записей: {archive.Entries.Count}.");

        var selectedEntries = archive.Entries
            .Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();

        if (selectedEntries.Length == 0)
            throw new InvalidDataException("В ZIP не найдена ожидаемая папка zapret-winws.");

        long extractedBytes = 0;
        foreach (var entry in selectedEntries)
        {
            var name = entry.FullName;
            if (name.Contains('\\'))
                throw new InvalidDataException("В ZIP найден путь с обратным слешем.");

            var relative = name[prefix.Length..];
            if (string.IsNullOrEmpty(relative))
                continue;

            var isDirectory = relative.EndsWith('/');
            var normalized = isDirectory ? relative[..^1] : relative;
            if (string.IsNullOrWhiteSpace(normalized)
                || normalized.Contains(':')
                || Path.IsPathRooted(normalized)
                || normalized.Split('/').Any(part => part is "" or "." or ".."))
            {
                throw new InvalidDataException("В ZIP обнаружен небезопасный путь.");
            }

            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
                throw new InvalidDataException("Символические ссылки в ZIP запрещены.");

            var outputPath = Path.GetFullPath(Path.Combine(
                destinationRoot,
                normalized.Replace('/', Path.DirectorySeparatorChar)));

            if (!outputPath.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Запись ZIP выходит за пределы каталога установки.");

            if (!seenPaths.Add(outputPath))
                throw new InvalidDataException($"В ZIP найден повторяющийся путь: {normalized}");

            if (isDirectory)
            {
                Directory.CreateDirectory(outputPath);
                continue;
            }

            if (entry.Length < 0 || entry.Length > MaximumExtractedBytes - extractedBytes)
                throw new InvalidDataException("Распакованный размер ZIP превышает разрешённый предел.");

            var parent = Path.GetDirectoryName(outputPath)
                ?? throw new InvalidDataException("Не удалось определить папку файла из ZIP.");
            Directory.CreateDirectory(parent);

            using var input = entry.Open();
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            long fileBytesWritten = 0;
            int bytesRead;
            while ((bytesRead = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                fileBytesWritten += bytesRead;
                extractedBytes += bytesRead;

                // Не доверяем распакованному размеру, записанному в центральном каталоге ZIP.
                // Проверяем фактический объём распакованных данных до записи каждого блока.
                if (fileBytesWritten > entry.Length || extractedBytes > MaximumExtractedBytes)
                    throw new InvalidDataException("Фактический распакованный размер ZIP превышает заявленный или разрешённый предел.");

                output.Write(buffer, 0, bytesRead);
            }

            if (fileBytesWritten != entry.Length || output.Length != entry.Length)
                throw new InvalidDataException($"Файл {normalized} распакован не полностью.");
        }
    }

    private static void EnsureNoWinws2Processes()
    {
        var processes = Process.GetProcessesByName("winws2");
        try
        {
            if (processes.Length > 0)
                throw new InvalidOperationException(
                    "Найден запущенный winws2. Сначала остановите Zapret2, затем повторите установку, чтобы не менять файлы работающего движка.");
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    public void Dispose()
    {
        _installGate.Dispose();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
