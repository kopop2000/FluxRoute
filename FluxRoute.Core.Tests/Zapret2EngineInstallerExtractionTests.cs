using System.IO.Compression;
using System.Text;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2EngineInstallerExtractionTests
{
    private const string ArchiveRoot = "zapret-win-bundle-6eb463a6758fb48cd101bc55dfd057e6e9d98af1";
    private const string EnginePrefix = ArchiveRoot + "/zapret-winws/";

    [Fact]
    public void ExtractEngineDirectory_ExtractsOnlyZapretWinwsFolder()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");

        CreateArchive(archivePath, archive =>
        {
            AddEntry(archive, ArchiveRoot + "/README.md", "outside engine");
            AddEntry(archive, EnginePrefix + "winws2.exe", "engine binary");
            AddEntry(archive, EnginePrefix + "cygwin1.dll", "runtime");
            AddEntry(archive, EnginePrefix + "lua/zapret-lib.lua", "return {}");
            AddEntry(archive, EnginePrefix + "lua/zapret-antidpi.lua", "return {}");
        });

        Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot);

        Assert.Equal("engine binary", File.ReadAllText(Path.Combine(destination, "winws2.exe")));
        Assert.Equal("runtime", File.ReadAllText(Path.Combine(destination, "cygwin1.dll")));
        Assert.True(File.Exists(Path.Combine(destination, "lua", "zapret-lib.lua")));
        Assert.True(File.Exists(Path.Combine(destination, "lua", "zapret-antidpi.lua")));
        Assert.False(File.Exists(Path.Combine(destination, "README.md")));
    }

    [Fact]
    public void ExtractEngineDirectory_RejectsParentDirectoryTraversal()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");

        CreateArchive(archivePath, archive =>
            AddEntry(archive, EnginePrefix + "../escaped.txt", "must not be written"));

        Assert.Throws<InvalidDataException>(() =>
            Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot));

        Assert.False(File.Exists(Path.Combine(sandbox.Path, "escaped.txt")));
    }

    [Fact]
    public void ExtractEngineDirectory_RejectsCaseInsensitiveDuplicatePaths()
    {
        using var sandbox = new TemporaryDirectory();
        var archivePath = Path.Combine(sandbox.Path, "bundle.zip");
        var destination = Path.Combine(sandbox.Path, "staging");

        CreateArchive(archivePath, archive =>
        {
            AddEntry(archive, EnginePrefix + "winws2.exe", "first");
            AddEntry(archive, EnginePrefix + "WINWS2.EXE", "second");
        });

        Assert.Throws<InvalidDataException>(() =>
            Zapret2EngineInstaller.ExtractEngineDirectory(archivePath, destination, ArchiveRoot));
    }

    private static void CreateArchive(string archivePath, Action<ZipArchive> populate)
    {
        using var stream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);
        populate(archive);
    }

    private static void AddEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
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
