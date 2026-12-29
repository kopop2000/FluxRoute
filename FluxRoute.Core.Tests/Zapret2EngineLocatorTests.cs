using FluxRoute.Core.Services;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2EngineLocatorTests
{
    [Fact]
    public void FindsAppLocalZapret2Bundle_WithoutTouchingLegacyFlowsealDirectory()
    {
        using var sandbox = new TemporaryDirectory();
        var applicationDirectory = Path.Combine(sandbox.Path, "application");
        var localAppData = Path.Combine(sandbox.Path, "local");
        Directory.CreateDirectory(Path.Combine(applicationDirectory, "engine", "bin"));

        // An old Flowseal directory must not be accepted, even when it contains similarly named files.
        File.WriteAllText(Path.Combine(applicationDirectory, "engine", "bin", "winws2.exe"), "not-zapret2");

        var expectedEngine = Path.Combine(applicationDirectory, "engine", "zapret2");
        CreateValidEngine(expectedEngine);

        var selected = Zapret2EngineLocator.FindEngineDirectory(applicationDirectory, localAppData);

        Assert.Equal(expectedEngine, selected);
    }

    [Fact]
    public void RejectsUnpinnedPerUserRuntime_WhenManifestWasRemoved()
    {
        using var sandbox = new TemporaryDirectory();
        var localAppData = Path.Combine(sandbox.Path, "local");
        var userInstall = Zapret2EngineLocator.GetInstallDirectory(localAppData);
        CreateValidEngine(userInstall);

        Assert.False(Zapret2EngineLocator.IsCompatibleEngineDirectory(userInstall, localAppData));
        Assert.Null(Zapret2EngineLocator.FindEngineDirectory(
            applicationBaseDirectory: Path.Combine(sandbox.Path, "application"),
            localAppDataRoot: localAppData));
    }

    [Fact]
    public void SearchesPerUserRuntimeFirst_ButRejectsUnpinnedBundle()
    {
        using var sandbox = new TemporaryDirectory();
        var applicationDirectory = Path.Combine(sandbox.Path, "application");
        var localAppData = Path.Combine(sandbox.Path, "local");
        var olderAppLocalBundle = Path.Combine(applicationDirectory, "engine", "zapret2");
        var pinnedUserBundle = Zapret2EngineLocator.GetInstallDirectory(localAppData);

        CreateValidEngine(olderAppLocalBundle);
        CreateValidEngine(pinnedUserBundle);

        var searchDirectories = Zapret2EngineLocator.GetSearchDirectories(applicationDirectory, localAppData);
        Assert.Equal(pinnedUserBundle, searchDirectories[0]);

        var selected = Zapret2EngineLocator.FindEngineDirectory(applicationDirectory, localAppData);

        // A per-user bundle without its pinned manifest is not trusted; the older app-local
        // manual bundle is still a valid fallback and is never modified.
        Assert.Equal(olderAppLocalBundle, selected);
    }

    [Fact]
    public void DoesNotTreatLegacyEngineFolderAsZapret2()
    {
        using var sandbox = new TemporaryDirectory();
        var applicationDirectory = Path.Combine(sandbox.Path, "application");
        var localAppData = Path.Combine(sandbox.Path, "local");
        var legacyEngine = Path.Combine(applicationDirectory, "engine");
        CreateValidEngine(legacyEngine);

        var selected = Zapret2EngineLocator.FindEngineDirectory(applicationDirectory, localAppData);

        Assert.Null(selected);
    }

    [Fact]
    public void RejectsPinnedRuntimeWhenManifestIsPresentButFilesAreNotFromPinnedCommit()
    {
        using var sandbox = new TemporaryDirectory();
        var engine = Path.Combine(sandbox.Path, "engine2");
        CreateValidEngine(engine);

        var manifest = new
        {
            schema = "fluxroute.zapret2.bundle.v1",
            repository = "bol-van/zapret-win-bundle",
            commit = "6eb463a6758fb48cd101bc55dfd057e6e9d98af1",
            archiveUrl = "https://codeload.github.com/bol-van/zapret-win-bundle/zip/6eb463a6758fb48cd101bc55dfd057e6e9d98af1",
            archiveSha256 = "5f828239310fed0da587bc09eaa22742615b2a85cf41f55ff28128e22231c6de",
            archiveBytes = 19_522_338L,
            runtimeFiles = Zapret2EngineInstaller.RequiredRuntimeFiles.ToDictionary(
                relativePath => relativePath,
                relativePath => new string('a', 64))
        };

        File.WriteAllText(
            Path.Combine(engine, "fluxroute-zapret2-bundle.json"),
            System.Text.Json.JsonSerializer.Serialize(manifest));

        Assert.False(Zapret2EngineLocator.IsCompatibleEngineDirectory(engine));
    }

    [Fact]
    public void RejectsIncompleteZapret2Bundle()
    {
        using var sandbox = new TemporaryDirectory();
        var engine = Path.Combine(sandbox.Path, "engine2");
        Directory.CreateDirectory(Path.Combine(engine, "lua"));
        File.WriteAllText(Path.Combine(engine, "winws2.exe"), "placeholder");
        File.WriteAllText(Path.Combine(engine, "lua", "zapret-lib.lua"), "return {}");
        File.WriteAllText(Path.Combine(engine, "lua", "zapret-antidpi.lua"), "return {}");
        File.WriteAllText(Path.Combine(engine, "WinDivert.dll"), "placeholder");
        File.WriteAllText(Path.Combine(engine, "WinDivert64.sys"), "placeholder");

        Assert.False(Zapret2EngineLocator.IsCompatibleEngineDirectory(engine));
    }

    private static void CreateValidEngine(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "lua"));
        File.WriteAllText(Path.Combine(root, "winws2.exe"), "placeholder");
        File.WriteAllText(Path.Combine(root, "cygwin1.dll"), "placeholder");
        File.WriteAllText(Path.Combine(root, "WinDivert.dll"), "placeholder");
        File.WriteAllText(Path.Combine(root, "WinDivert64.sys"), "placeholder");
        File.WriteAllText(Path.Combine(root, "lua", "zapret-lib.lua"), "return {}");
        File.WriteAllText(Path.Combine(root, "lua", "zapret-antidpi.lua"), "return {}");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "FluxRoute-Zapret2LocatorTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
