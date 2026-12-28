using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

public sealed class OwnedProcessPolicyFailClosedTests
{
    [Fact]
    public void ClassifyOwnership_MarksProcessAsUnknown_WhenExecutablePathIsUnavailable()
    {
        using var sandbox = new TemporaryDirectory();
        var engineDirectory = Path.Combine(sandbox.Path, "engine", "bin");
        Directory.CreateDirectory(engineDirectory);

        var result = OwnedProcessPolicy.ClassifyOwnership(
            [new EngineProcessInfo(1234, "winws", null)],
            [engineDirectory],
            "winws");

        Assert.Equal(0, result.Owned);
        Assert.Equal(1, result.Unknown);
        Assert.False(result.EnumerationFailed);
        Assert.True(result.MayBeOwned);
    }

    [Fact]
    public void ClassifyOwnership_FailsClosed_WhenProcessEnumerationFails()
    {
        using var sandbox = new TemporaryDirectory();
        var engineDirectory = Path.Combine(sandbox.Path, "engine", "bin");
        Directory.CreateDirectory(engineDirectory);

        var result = OwnedProcessPolicy.ClassifyOwnership(
            Array.Empty<EngineProcessInfo>(),
            [engineDirectory],
            "winws",
            enumerationFailed: true);

        Assert.Equal(0, result.Owned);
        Assert.Equal(0, result.Unknown);
        Assert.True(result.EnumerationFailed);
        Assert.True(result.MayBeOwned);
    }

    [Fact]
    public void ClassifyOwnership_DoesNotClaimForeignEngineProcess()
    {
        using var sandbox = new TemporaryDirectory();
        var ownedDirectory = Path.Combine(sandbox.Path, "FluxRoute", "engine", "bin");
        var foreignDirectory = Path.Combine(sandbox.Path, "OtherApp", "engine", "bin");
        Directory.CreateDirectory(ownedDirectory);
        Directory.CreateDirectory(foreignDirectory);

        var result = OwnedProcessPolicy.ClassifyOwnership(
            [
                new EngineProcessInfo(
                    1234,
                    "winws",
                    Path.Combine(foreignDirectory, "winws.exe"))
            ],
            [ownedDirectory],
            "winws");

        Assert.Equal(0, result.Owned);
        Assert.Equal(0, result.Unknown);
        Assert.False(result.MayBeOwned);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "FluxRoute-OwnedProcessPolicyTests-" + Guid.NewGuid().ToString("N"));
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
