using System.IO;
using System.Security.Cryptography;
using System.Text;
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

    // Git blob IDs from the exact pinned upstream commit. These are compiled into FluxRoute,
    // so editing both an installed file and its writable manifest cannot make a replacement trusted.
    private static readonly IReadOnlyDictionary<string, string> PinnedRuntimeFileGitSha1 =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["winws2.exe"] = "8ffd2def2df7dc3e8b1623fdb9a67a94e916fa21",
            ["cygwin1.dll"] = "1bb2e05c6d5458ad7987859a17172b635e87b9c5",
            ["WinDivert.dll"] = "2c55eeb6921351a6cad292a900f4b8d7d41c4bcc",
            ["WinDivert64.sys"] = "218ccaf423ef0a67696226f9ef3a09149e4441d0",
            ["lua/zapret-lib.lua"] = "c954afd0718534f2eb49d67f08a291e325f68cb1",
            ["lua/zapret-antidpi.lua"] = "80f372a63774ca10ce85fd7dcd5d1e95c3f5bfb7"
        };

    public static IReadOnlyList<string> PinnedRuntimeFiles { get; } =
        Array.AsReadOnly(PinnedRuntimeFileGitSha1.Keys.ToArray());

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
            if (IsCompatibleEngineDirectory(directory, localAppDataRoot))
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

                var actualHashes = ComputeFileHashes(filePath);
                if (!CryptographicOperations.FixedTimeEquals(
                    actualHashes.Sha256,
                    Convert.FromHexString(expectedHash!)))
                {
                    return false;
                }

                // Re-check the file against the immutable upstream Git object ID, not only
                // the writable local manifest, to detect replacement of both file and manifest.
                if (!string.Equals(
                    actualHashes.GitBlobSha1,
                    PinnedRuntimeFileGitSha1[relativePath],
                    StringComparison.Ordinal))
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

    private static (byte[] Sha256, string GitBlobSha1) ComputeFileHashes(string path)
    {
        var length = new FileInfo(path).Length;
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var gitSha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        gitSha1.AppendData(Encoding.ASCII.GetBytes($"blob {length}\0"));

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha256.AppendData(buffer, 0, bytesRead);
            gitSha1.AppendData(buffer, 0, bytesRead);
        }

        return (
            sha256.GetHashAndReset(),
            Convert.ToHexString(gitSha1.GetHashAndReset()).ToLowerInvariant());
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

    public static bool IsCompatibleEngineDirectory(
        string engineDirectory,
        string? localAppDataRoot = null)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory) || !Directory.Exists(engineDirectory))
            return false;

        var root = Path.GetFullPath(engineDirectory);
        var executable = FindExecutablePath(root);
        if (executable is null)
            return false;

        var manifestPath = Path.Combine(root, "fluxroute-zapret2-bundle.json");
        var userInstallDirectory = GetInstallDirectory(localAppDataRoot);
        var isFluxRouteManagedInstall = string.Equals(
            root,
            Path.GetFullPath(userInstallDirectory),
            StringComparison.OrdinalIgnoreCase);

        // The per-user directory is exclusively owned by this installer. Removing its
        // manifest must not downgrade it to an unverified manual bundle.
        if (isFluxRouteManagedInstall || File.Exists(manifestPath))
        {
            if (!IsPinnedInstall(root))
                return false;
        }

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
