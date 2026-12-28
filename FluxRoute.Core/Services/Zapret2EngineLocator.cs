using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluxRoute.Core.Services;

/// <summary>
/// Единственная точка поиска Windows-комплекта Zapret2.
/// Намеренно не рассматривает legacy-каталог engine/: в существующих установках
/// он принадлежит Flowseal/Zapret1 и не должен выдаваться за winws2.
/// </summary>
public static class Zapret2EngineLocator
{
    private const string PinnedRepository = "bol-van/zapret-win-bundle";
    private const string PinnedCommit = "6eb463a6758fb48cd101bc55dfd057e6e9d98af1";
    private const string PinnedArchiveUrl =
        "https://codeload.github.com/bol-van/zapret-win-bundle/zip/" + PinnedCommit;
    private const string PinnedArchiveSha256 =
        "5f828239310fed0da587bc09eaa22742615b2a85cf41f55ff28128e22231c6de";
    private const long PinnedArchiveBytes = 19_522_338;

    public static IReadOnlyList<string> PinnedRuntimeFiles { get; } = Array.AsReadOnly(new[]
    {
        "winws2.exe",
        "cygwin1.dll",
        "WinDivert.dll",
        "WinDivert64.sys",
        "lua/zapret-lib.lua",
        "lua/zapret-antidpi.lua"
    });

    public static string GetInstallDirectory(string? localAppDataRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(localAppDataRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataRoot;

        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("Не удалось определить LocalAppData для установки Zapret2.");

        return Path.GetFullPath(Path.Combine(root, "FluxRoute", "engine2"));
    }

    public static IReadOnlyList<string> GetSearchDirectories(
        string? applicationBaseDirectory = null,
        string? localAppDataRoot = null)
    {
        var appBase = string.IsNullOrWhiteSpace(applicationBaseDirectory)
            ? AppContext.BaseDirectory
            : applicationBaseDirectory;

        // Prefer the pinned per-user runtime installed by FluxRoute. Older app-local
        // engine folders remain fallback candidates and are never modified by the installer.
        var candidates = new[]
        {
            GetInstallDirectory(localAppDataRoot),
            Path.Combine(appBase, "engine2"),
            Path.Combine(appBase, "engine", "zapret2")
        };

        return candidates
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string? FindEngineDirectory(
        string? applicationBaseDirectory = null,
        string? localAppDataRoot = null)
    {
        foreach (var directory in GetSearchDirectories(applicationBaseDirectory, localAppDataRoot))
        {
            if (IsCompatibleEngineDirectory(directory))
                return directory;
        }

        return null;
    }

    /// <summary>
    /// Проверяет закреплённый per-user runtime по manifest и SHA-256 всех критичных файлов.
    /// При отсутствии manifest каталог может быть внешней ручной установкой и проверяется как совместимый fallback.
    /// </summary>
    public static bool IsPinnedInstall(string engineDirectory)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory) || !Directory.Exists(engineDirectory))
            return false;

        var root = Path.GetFullPath(engineDirectory);
        var manifestPath = Path.Combine(root, "fluxroute-zapret2-bundle.json");
        if (!File.Exists(manifestPath))
            return false;

        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                return false;

            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var manifest = document.RootElement;
            if (manifest.ValueKind != JsonValueKind.Object
                || !HasString(manifest, "schema", "fluxroute.zapret2.bundle.v1")
                || !HasString(manifest, "repository", PinnedRepository)
                || !HasString(manifest, "commit", PinnedCommit)
                || !HasString(manifest, "archiveUrl", PinnedArchiveUrl)
                || !HasString(manifest, "archiveSha256", PinnedArchiveSha256)
                || !manifest.TryGetProperty("archiveBytes", out var archiveBytes)
                || !archiveBytes.TryGetInt64(out var archiveSize)
                || archiveSize != PinnedArchiveBytes
                || !manifest.TryGetProperty("runtimeFiles", out var runtimeFiles)
                || runtimeFiles.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var relativePath in PinnedRuntimeFiles)
            {
                if (!runtimeFiles.TryGetProperty(relativePath, out var storedHash)
                    || storedHash.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var expectedHash = storedHash.GetString();
                if (!IsSha256Hex(expectedHash))
                    return false;

                var filePath = Path.GetFullPath(Path.Combine(
                    root,
                    relativePath.Replace('/', Path.DirectorySeparatorChar)));

                if (!IsContainedPath(root, filePath)
                    || !File.Exists(filePath)
                    || HasReparsePointBetween(root, filePath))
                {
                    return false;
                }

                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    options: FileOptions.SequentialScan);
                var actualHash = SHA256.HashData(stream);
                if (!CryptographicOperations.FixedTimeEquals(
                    actualHash,
                    Convert.FromHexString(expectedHash!)))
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

    private static bool HasString(JsonElement element, string propertyName, string expected) =>
        element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 }
        && value.All(character =>
            character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');

    private static bool IsContainedPath(string root, string candidate)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePointBetween(string root, string filePath)
    {
        var rootPath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var current = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrWhiteSpace(current)
            && current.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;

            if (string.Equals(current, rootPath, StringComparison.OrdinalIgnoreCase))
                break;

            current = Path.GetDirectoryName(current);
        }

        return (File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0;
    }

    public static string? FindExecutablePath(string engineDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);

        var root = Path.GetFullPath(engineDirectory);
        var candidates = new[]
        {
            Path.Combine(root, "winws2.exe"),
            Path.Combine(root, "bin", "winws2.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static bool IsCompatibleEngineDirectory(string engineDirectory)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory) || !Directory.Exists(engineDirectory))
            return false;

        var root = Path.GetFullPath(engineDirectory);
        var executable = FindExecutablePath(root);
        if (executable is null)
            return false;

        var manifestPath = Path.Combine(root, "fluxroute-zapret2-bundle.json");
        if (File.Exists(manifestPath) && !IsPinnedInstall(root))
            return false;

        var luaDirectory = Path.Combine(root, "lua");
        if (!File.Exists(Path.Combine(luaDirectory, "zapret-lib.lua"))
            || !File.Exists(Path.Combine(luaDirectory, "zapret-antidpi.lua")))
        {
            return false;
        }

        var executableDirectory = Path.GetDirectoryName(executable)!;
        var searchDirectories = new[] { root, executableDirectory }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var hasWinDivertDll = searchDirectories.Any(directory =>
            File.Exists(Path.Combine(directory, "WinDivert.dll"))
            || File.Exists(Path.Combine(directory, "WinDivert64.dll")));
        var hasWinDivertDriver = searchDirectories.Any(directory =>
            File.Exists(Path.Combine(directory, "WinDivert64.sys"))
            || File.Exists(Path.Combine(directory, "WinDivert.sys")));
        var hasCygwinRuntime = searchDirectories.Any(directory =>
            File.Exists(Path.Combine(directory, "cygwin1.dll")));

        return hasWinDivertDll && hasWinDivertDriver && hasCygwinRuntime;
    }
}
