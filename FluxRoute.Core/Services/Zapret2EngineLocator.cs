using System.IO;

namespace FluxRoute.Core.Services;

/// <summary>
/// Единственная точка поиска Windows-комплекта Zapret2.
/// Намеренно не рассматривает legacy-каталог engine/: в существующих установках
/// он принадлежит Flowseal/Zapret1 и не должен выдаваться за winws2.
/// </summary>
public static class Zapret2EngineLocator
{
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
