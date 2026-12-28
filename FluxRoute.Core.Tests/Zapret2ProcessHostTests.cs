using System.ComponentModel;
using System.Diagnostics;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2ProcessHostTests
{
    [Fact]
    public void Snapshot_ReturnsKnownStoppedState_WhenNoProcessExists()
    {
        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => Array.Empty<Process>());

        var snapshot = host.Snapshot();

        Assert.True(snapshot.IsKnown);
        Assert.False(snapshot.IsRunning);
        Assert.Empty(snapshot.ProcessIds);
    }

    [Fact]
    public void Snapshot_ReturnsUnknownState_AfterHostIsDisposed()
    {
        var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => Array.Empty<Process>());

        host.Dispose();

        var snapshot = host.Snapshot();

        Assert.False(snapshot.IsKnown);
        Assert.False(snapshot.IsRunning);
        Assert.Contains("служба управления winws2 уже завершена", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Snapshot_ReturnsRunningState_WhenProcessIsEnumerated()
    {
        using var currentProcess = Process.GetCurrentProcess();
        var expectedProcessId = currentProcess.Id;
        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => [Process.GetCurrentProcess()]);

        var snapshot = host.Snapshot();

        Assert.True(snapshot.IsKnown);
        Assert.True(snapshot.IsRunning);
        Assert.Contains(expectedProcessId, snapshot.ProcessIds);
        Assert.Empty(snapshot.OwnedProcessIds);
        Assert.False(snapshot.IsOwnedRunning);
    }

    [Fact]
    public void Snapshot_DoesNotConfirmProfile_WhenMultipleWinws2ProcessesExist()
    {
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: true,
            ProcessIds: [1234, 5678],
            Detail: "Найдено два процесса winws2.")
        {
            OwnedProcessIds = [1234],
            ProfileConfirmedProcessIds = [1234]
        };

        Assert.True(snapshot.IsOwnedRunning);
        Assert.False(snapshot.IsProfileConfirmed);
    }

    [Fact]
    public void Snapshot_AdoptsExistingProcess_WhenExactFluxRouteEnginePathMatches()
    {
        using var sandbox = new TemporaryDirectory();
        var executable = Path.Combine(sandbox.Path, "winws2.exe");
        File.WriteAllText(executable, "runtime marker");
        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => [Process.GetCurrentProcess()],
            _ => executable,
            () => [executable]);

        var snapshot = host.Snapshot();

        Assert.True(snapshot.IsKnown);
        Assert.True(snapshot.IsRunning);
        Assert.True(snapshot.IsOwnedRunning);
        Assert.Contains(Process.GetCurrentProcess().Id, snapshot.OwnedProcessIds);
        Assert.False(snapshot.IsProfileConfirmed);
        Assert.Empty(snapshot.ProfileConfirmedProcessIds);
    }

    [Fact]
    public async Task StopAsync_AdoptsAndStopsOrphanedProcessFromKnownEnginePath()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            return;

        using var sandbox = new TemporaryDirectory();
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Start-Sleep -Seconds 30"
            }
        }) ?? throw new InvalidOperationException("Не удалось запустить тестовый процесс PowerShell.");

        Assert.False(child.WaitForExit(1000), "Тестовый процесс PowerShell завершился до проверки владения.");
        var childId = child.Id;
        var childPath = ProcessPathResolver.Resolve(childId);
        Assert.False(string.IsNullOrWhiteSpace(childPath));

        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            name => string.Equals(name, "winws2", StringComparison.OrdinalIgnoreCase)
                && !child.HasExited
                    ? [Process.GetProcessById(childId)]
                    : Array.Empty<Process>(),
            ProcessPathResolver.Resolve,
            () => [childPath!]);

        try
        {
            var result = await host.StopAsync();

            Assert.True(result.Success, result.Message);
            Assert.True(child.WaitForExit(5000));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
    }

    [Fact]
    public void Snapshot_ReturnsUnknownState_WhenWindowsProcessEnumerationFails()
    {
        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => throw new Win32Exception("Access denied"));

        var snapshot = host.Snapshot();

        Assert.False(snapshot.IsKnown);
        Assert.False(snapshot.IsRunning);
        Assert.Empty(snapshot.ProcessIds);
        Assert.Contains("Невозможно безопасно проверить", snapshot.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_RefusesToLaunch_WhenLegacyWinwsIsActive()
    {
        using var sandbox = new TemporaryDirectory();
        var executable = Path.Combine(sandbox.Path, "winws2.exe");
        await File.WriteAllTextAsync(executable, "not an executable");

        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            name => string.Equals(name, "winws", StringComparison.OrdinalIgnoreCase)
                ? [Process.GetCurrentProcess()]
                : Array.Empty<Process>());

        var result = await host.StartAsync(new Zapret2StartRequest(
            executable,
            sandbox.Path,
            Array.Empty<string>(),
            "test"));

        Assert.False(result.Success);
        Assert.Contains("конфликтующий DPI-процесс winws", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StopAsync_DoesNotReportSuccess_WhenOnlyForeignProcessRemains()
    {
        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => [Process.GetCurrentProcess()]);

        var result = await host.StopAsync();

        Assert.False(result.Success);
        Assert.Contains("не принадлежит текущему экземпляру", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartAsync_RefusesToLaunch_WhenProcessStateIsUnknown()
    {
        using var sandbox = new TemporaryDirectory();
        var executable = Path.Combine(sandbox.Path, "winws2.exe");
        await File.WriteAllTextAsync(executable, "not an executable");

        using var host = new Zapret2ProcessHost(
            Mock.Of<ILogger<Zapret2ProcessHost>>(),
            _ => throw new Win32Exception("Access denied"));

        var result = await host.StartAsync(new Zapret2StartRequest(
            executable,
            sandbox.Path,
            Array.Empty<string>(),
            "test"));

        Assert.False(result.Success);
        Assert.Contains("Невозможно безопасно проверить", result.Message, StringComparison.Ordinal);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "FluxRoute-Zapret2ProcessHostTests-" + Guid.NewGuid().ToString("N"));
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
