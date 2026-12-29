using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

/// <summary>
/// Оркестрирует автономный подбор, валидацию и тонкую настройку рецептов Zapret2.
/// </summary>
public interface IZapret2AdaptiveOptimizationService
{
    AdaptiveOptimizationSnapshot Current { get; }
    AdaptiveOptimizationRunResult? LastSuccessfulRun { get; }
    AdaptiveOptimizationRunResult? LatestRun { get; }
    Task<Zapret2StartRequest> CreateStartRequestAsync(
        Zapret2AdaptiveRecipe recipe,
        CancellationToken cancellationToken = default);
    event Action<AdaptiveOptimizationSnapshot>? Updated;

    Task<AdaptiveOptimizationRunResult> StartAsync(
        AdaptiveOptimizationOptions? options = null,
        CancellationToken cancellationToken = default);

    Task CancelAsync();
}
