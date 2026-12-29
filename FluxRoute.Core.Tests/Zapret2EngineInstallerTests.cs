using System.IO.Compression;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2EngineInstallerTests
{
    private const string ArchiveRoot = "zapret-win-bundle-6eb463a6758fb48cd101bc55dfd057e6e9d98af1";

    [Fact]
    public void ExtractEngineDirectory_ExtractsOnlyZapretWinwsAndPreservesRelativePaths()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");

        CreateArchive(archivePath,
        [
            ($"{ArchiveRoot}/readme.md", "not copied"),
            ($"{ArchiveRoot}/zapret-winws/winws2.exe", "engine binary"),
            ($"{ArchiveRoot}/zapret-winws/lua/zapret-lib.lua", "return {}"),
            ($"{ArchiveRoot}/zapret-winws/files/data.bin", "payload")
        ]);

        Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot);

        Assert.Equal("engine binary", File.ReadAllText(Path.Combine(destination, "winws2.exe")));
        Assert.Equal("return {}", File.ReadAllText(Path.Combine(destination, "lua", "zapret-lib.lua")));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "files", "data.bin")));
        Assert.False(File.Exists(Path.Combine(destination, "readme.md")));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("nested/../../outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("/absolute.txt")]
    public void ExtractEngineDirectory_RejectsPathTraversalAndAbsolutePaths(string relativePath)
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");
        CreateArchive(archivePath,
        [
            ($"{ArchiveRoot}/zapret-winws/{relativePath}", "must not escape")
        ]);

        Assert.Throws<InvalidDataException>(() =>
            Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot));

        Assert.False(File.Exists(Path.Combine(sandbox.Path, "outside.txt")));
    }

    [Fact]
    public void ExtractEngineDirectory_RejectsDuplicatePathsIgnoringCase()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");
        CreateArchive(archivePath,
        [
            ($"{ArchiveRoot}/zapret-winws/winws2.exe", "first"),
            ($"{ArchiveRoot}/zapret-winws/WINWS2.EXE", "second")
        ]);

        Assert.Throws<InvalidDataException>(() =>
            Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot));
    }

    [Fact]
    public void ExtractEngineDirectory_RejectsUnixSymbolicLinks()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");

        using (var stream = File.Create(archivePath))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry($"{ArchiveRoot}/zapret-winws/link");
            entry.ExternalAttributes = unchecked((int)0xA0000000);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("target");
        }

        Assert.Throws<InvalidDataException>(() =>
            Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot));
    }

    [Fact]
    public void IsPinnedInstall_DoesNotTrustSelfDeclaredHashesForNonPinnedRuntimeFiles()
    {
        using var sandbox = new TemporaryDirectory();
        var runtimeFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relativePath in Zapret2EngineInstaller.RequiredRuntimeFiles)
        {
            var fullPath = Path.Combine(sandbox.Path, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "verified " + relativePath);
            runtimeFiles[relativePath] = ComputeSha256(fullPath);
        }

        var manifest = new
        {
            schema = "fluxroute.zapret2.bundle.v1",
            repository = "bol-van/zapret-win-bundle",
            commit = "6eb463a6758fb48cd101bc55dfd057e6e9d98af1",
            archiveUrl = "https://codeload.github.com/bol-van/zapret-win-bundle/zip/6eb463a6758fb48cd101bc55dfd057e6e9d98af1",
            archiveSha256 = "5f828239310fed0da587bc09eaa22742615b2a85cf41f55ff28128e22231c6de",
            archiveBytes = 19_522_338L,
            runtimeFiles
        };
        File.WriteAllText(
            Path.Combine(sandbox.Path, "fluxroute-zapret2-bundle.json"),
            System.Text.Json.JsonSerializer.Serialize(manifest));

        // The manifest is self-consistent, but its files are not the exact files from the pinned
        // upstream Git commit. A writable manifest must not be able to bless replacement binaries.
        Assert.False(Zapret2EngineInstaller.IsPinnedInstall(sandbox.Path));

        File.WriteAllText(Path.Combine(sandbox.Path, "winws2.exe"), "modified executable");

        Assert.False(Zapret2EngineInstaller.IsPinnedInstall(sandbox.Path));
    }

    [Fact]
    public void IsPinnedInstall_RejectsMissingOrMalformedManifest()
    {
        using var sandbox = new TemporaryDirectory();

        Assert.False(Zapret2EngineInstaller.IsPinnedInstall(sandbox.Path));

        File.WriteAllText(
            Path.Combine(sandbox.Path, "fluxroute-zapret2-bundle.json"),
            "{ this is not valid json }");

        Assert.False(Zapret2EngineInstaller.IsPinnedInstall(sandbox.Path));
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void CreateArchive(
        string archivePath,
        IReadOnlyList<(string EntryName, string Content)> entries)
    {
        using var stream = File.Create(archivePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var item in entries)
        {
            var entry = archive.CreateEntry(item.EntryName);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(item.Content);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "FluxRoute-Zapret2InstallerTests-" + Guid.NewGuid().ToString("N"));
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
