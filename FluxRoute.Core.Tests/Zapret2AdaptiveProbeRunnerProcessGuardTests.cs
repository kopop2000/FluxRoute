using FluxRoute.Core.Models;
using FluxRoute.Services;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2AdaptiveProbeRunnerProcessGuardTests
{
    [Fact]
    public void BuildWinws2ConflictMessage_AllowsKnownStoppedState()
    {
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: false,
            ProcessIds: Array.Empty<int>(),
            Detail: "Процесс winws2 не найден.");

        var message = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            _ => null);

        Assert.Null(message);
    }

    [Fact]
    public void BuildWinws2ConflictMessage_FailsClosedWhenProcessStateIsUnknown()
    {
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: false,
            ProcessIds: Array.Empty<int>(),
            Detail: "Невозможно безопасно проверить процессы winws2.",
            IsKnown: false);

        var message = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            _ => null);

        Assert.NotNull(message);
        Assert.Contains("Не удалось безопасно проверить", message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWinws2ConflictMessage_IdentifiesFluxRouteOwnedConfirmedProfile()
    {
        const int processId = 1234;
        const string executable = @"C:\Users\User\AppData\Local\FluxRoute\engine2\winws2.exe";
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: true,
            ProcessIds: [processId],
            Detail: "Найден один winws2.")
        {
            OwnedProcessIds = [processId],
            ProfileConfirmedProcessIds = [processId]
        };

        var message = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            pid => pid == processId ? executable : null);

        Assert.NotNull(message);
        Assert.Contains("PID 1234", message, StringComparison.Ordinal);
        Assert.Contains("текущим FluxRoute с подтверждённым профилем", message, StringComparison.Ordinal);
        Assert.Contains(executable, message, StringComparison.Ordinal);
        Assert.Contains("FluxRoute не завершал", message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWinws2ConflictMessage_IdentifiesUnconfirmedProcessFromFluxRouteRuntime()
    {
        const int processId = 2345;
        const string executable = @"C:\Users\User\AppData\Local\FluxRoute\engine2\winws2.exe";
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: true,
            ProcessIds: [processId],
            Detail: "Найден один winws2.")
        {
            OwnedProcessIds = [processId]
        };

        var message = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            pid => pid == processId ? executable : null);

        Assert.NotNull(message);
        Assert.Contains("профиль не подтверждён", message, StringComparison.Ordinal);
        Assert.Contains(executable, message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWinws2ConflictMessage_ReportsForeignOrUnidentifiableProcess()
    {
        const int processId = 3456;
        const string foreignExecutable = @"C:\Tools\OtherDpi\winws2.exe";
        var snapshot = new Zapret2ProcessSnapshot(
            IsRunning: true,
            ProcessIds: [processId],
            Detail: "Найден один winws2.");

        var message = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            pid => pid == processId ? foreignExecutable : null);

        Assert.NotNull(message);
        Assert.Contains("внешний процесс или runtime из другого каталога", message, StringComparison.Ordinal);
        Assert.Contains(foreignExecutable, message, StringComparison.Ordinal);

        var unknownPathMessage = Zapret2AdaptiveProbeRunner.BuildWinws2ConflictMessage(
            snapshot,
            _ => null);

        Assert.NotNull(unknownPathMessage);
        Assert.Contains("путь к EXE недоступен", unknownPathMessage, StringComparison.Ordinal);
    }
}
