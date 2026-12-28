using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2DiagnosticsServiceTests
{
    [Fact]
    public async Task CollectAsync_DoesNotMarkForeignWinws2AsActiveFluxRouteStrategy()
    {
        using var sandbox = new TemporaryDirectory();
        var profile = Path.Combine(sandbox.Path, "profile.lua");
        await File.WriteAllTextAsync(profile, "-- test");

        var processHost = new Mock<IZapret2ProcessHost>();
        processHost.Setup(x => x.Snapshot())
            .Returns(new Zapret2ProcessSnapshot(
                IsRunning: true,
                ProcessIds: [1234],
                Detail: "Найден внешний процесс winws2."));

        var service = new Zapret2DiagnosticsService(
            processHost.Object,
            Mock.Of<IConnectivityChecker>(),
            trafficMonitor: null,
            logger: Mock.Of<ILogger<Zapret2DiagnosticsService>>());

        var health = await service.CollectAsync(
            sandbox.Path,
            profile,
            logPath: null,
            targets: Array.Empty<TargetEntry>(),
            userStopped: false);

        Assert.True(health.Winws2Running);
        Assert.True(health.Winws2StateKnown);
        Assert.True(health.ProfileLoaded);
        Assert.False(health.StrategyActive);
    }

    [Fact]
    public async Task CollectAsync_DoesNotConfirmProfileForRecoveredOrphanProcess()
    {
        using var sandbox = new TemporaryDirectory();
        var profile = Path.Combine(sandbox.Path, "profile.lua");
        await File.WriteAllTextAsync(profile, "-- test");

        var processHost = new Mock<IZapret2ProcessHost>();
        processHost.Setup(x => x.Snapshot())
            .Returns(new Zapret2ProcessSnapshot(
                IsRunning: true,
                ProcessIds: [1234],
                Detail: "Восстановлен процесс из каталога FluxRoute.")
            {
                OwnedProcessIds = [1234],
                ProfileConfirmedProcessIds = []
            });

        var service = new Zapret2DiagnosticsService(
            processHost.Object,
            Mock.Of<IConnectivityChecker>(),
            trafficMonitor: null,
            logger: Mock.Of<ILogger<Zapret2DiagnosticsService>>());

        var health = await service.CollectAsync(
            sandbox.Path,
            profile,
            logPath: null,
            targets: Array.Empty<TargetEntry>(),
            userStopped: false);

        Assert.True(health.Winws2Running);
        Assert.True(processHost.Object.Snapshot().IsOwnedRunning);
        Assert.False(processHost.Object.Snapshot().IsProfileConfirmed);
        Assert.False(health.StrategyActive);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "FluxRoute-Zapret2DiagnosticsTests-" + Guid.NewGuid().ToString("N"));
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
