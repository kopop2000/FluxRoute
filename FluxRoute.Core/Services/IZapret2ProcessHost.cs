using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

public sealed record Zapret2ProcessSnapshot(
    bool IsRunning,
    IReadOnlyList<int> ProcessIds,
    string Detail,
    bool IsKnown = true)
{
    /// <summary>PID, запущенные и удерживаемые handle текущим экземпляром FluxRoute.</summary>
    public IReadOnlyList<int> OwnedProcessIds { get; init; } = Array.Empty<int>();

    /// <summary>Процессы, запущенные этим экземпляром FluxRoute с известным запросом профиля.</summary>
    public IReadOnlyList<int> ProfileConfirmedProcessIds { get; init; } = Array.Empty<int>();

    public bool IsOwnedRunning => OwnedProcessIds.Count > 0;

    public bool IsProfileConfirmed => ProfileConfirmedProcessIds.Count > 0;
}

public interface IZapret2ProcessHost
{
    Zapret2ProcessSnapshot Snapshot();
    Task<Zapret2OperationResult> StartAsync(Zapret2StartRequest request, CancellationToken ct = default);
    Task<Zapret2OperationResult> StopAsync(CancellationToken ct = default);
}