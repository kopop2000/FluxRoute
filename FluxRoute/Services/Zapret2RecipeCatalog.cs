using System.Text.Json;
using FluxRoute.Core.Models;

namespace FluxRoute.Services;

/// <summary>
/// Загружает и проверяет встроенный каталог Lua-рецептов Zapret2.
/// </summary>
public sealed class Zapret2RecipeCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<Zapret2AdaptiveRecipe>> LoadAsync(
        string cataloguePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cataloguePath) || !File.Exists(cataloguePath))
            throw new FileNotFoundException("Не найден каталог стратегий Zapret2.", cataloguePath);

        await using var stream = new FileStream(
            cataloguePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var document = await JsonDocument.ParseAsync(
            stream,
            new JsonDocumentOptions { MaxDepth = 32 },
            cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("ProfileRows", out var rows)
            || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Каталог Zapret2 не содержит массива ProfileRows.");
        }

        var recipes = JsonSerializer.Deserialize<List<CatalogueRow>>(
            rows.GetRawText(),
            JsonOptions);

        if (recipes is null || recipes.Count == 0)
            throw new InvalidDataException("Каталог Zapret2 пуст.");

        var valid = new List<Zapret2AdaptiveRecipe>(recipes.Count);
        foreach (var row in recipes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (row.Number <= 0
                || string.IsNullOrWhiteSpace(row.Name)
                || row.Args is null
                || row.Args.Count == 0
                || row.Args.Any(argument => string.IsNullOrWhiteSpace(argument)))
            {
                continue;
            }

            var requiresActualTlsGuard = row.Args.Any(argument =>
                argument.Contains("blob=reasm_data", StringComparison.OrdinalIgnoreCase)
                && argument.Contains("tls_mod=", StringComparison.OrdinalIgnoreCase));

            valid.Add(new Zapret2AdaptiveRecipe
            {
                Number = row.Number,
                Family = row.Family,
                Variant = row.Variant,
                Name = row.Name,
                Processing = row.Processing ?? string.Empty,
                Chain = row.Chain ?? string.Empty,
                Arguments = row.Args.ToArray(),
                Init = row.Init,
                NeedsTimestamps = row.NeedsTimestamps,
                StockTlsPattern = row.StockTlsPattern,
                RequiresActualTlsGuard = requiresActualTlsGuard,
                PrefixOnly = row.PrefixOnly,
                RecipeSha256 = row.RecipeSha256 ?? string.Empty
            });
        }

        if (valid.Count == 0)
            throw new InvalidDataException("В каталоге нет совместимых TLS-рецептов для автоматической проверки.");

        return valid
            .OrderBy(recipe => recipe.Number)
            .ToArray();
    }

    private sealed class CatalogueRow
    {
        public int Number { get; init; }
        public int Family { get; init; }
        public int Variant { get; init; }
        public string Name { get; init; } = string.Empty;
        public string? Processing { get; init; }
        public string? Chain { get; init; }
        public List<string>? Args { get; init; }
        public string? Init { get; init; }
        public bool NeedsTimestamps { get; init; }
        public bool StockTlsPattern { get; init; }
        public bool PrefixOnly { get; init; }
        public string? RecipeSHA256 { get; init; }
    }
}
