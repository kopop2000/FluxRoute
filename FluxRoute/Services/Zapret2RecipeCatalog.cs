using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FluxRoute.Core.Models;

namespace FluxRoute.Services;

/// <summary>
/// Загружает и проверяет встроенный каталог Lua-рецептов Zapret2.
/// </summary>
public sealed class Zapret2RecipeCatalog
{
    private const string ExpectedCatalogueVersion = "20261023_public_v1";
    private const string ExpectedCatalogueSha256 =
        "6790030c69ab74255003e4c7e5a331edb3bb6d5dfac4efaf3bfb004dc358d029";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly byte[] _expectedSha256;

    public Zapret2RecipeCatalog()
        : this(ExpectedCatalogueSha256)
    {
    }

    internal Zapret2RecipeCatalog(string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) || expectedSha256.Length != 64)
            throw new ArgumentException("Ожидаемый SHA-256 каталога должен содержать 64 шестнадцатеричных символа.", nameof(expectedSha256));

        try
        {
            _expectedSha256 = Convert.FromHexString(expectedSha256);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("Ожидаемый SHA-256 каталога имеет неверный формат.", nameof(expectedSha256), exception);
        }
    }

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

        var actualSha256 = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actualSha256, _expectedSha256))
        {
            var expectedHex = Convert.ToHexString(_expectedSha256).ToLowerInvariant();
            var actualHex = Convert.ToHexString(actualSha256).ToLowerInvariant();
            throw new InvalidDataException(
                $"SHA-256 каталога Zapret2 не совпадает с закреплённой версией {ExpectedCatalogueVersion}. " +
                $"Ожидался: {expectedHex}; получен: {actualHex}; размер: {stream.Length} байт; файл: {cataloguePath}. " +
                "Файл мог быть преобразован, повреждён или заменён.");
        }

        stream.Position = 0;
        using var document = await JsonDocument.ParseAsync(
            stream,
            new JsonDocumentOptions { MaxDepth = 32 },
            cancellationToken).ConfigureAwait(false);

        var root = document.RootElement;
        if (!root.TryGetProperty("CatalogueInfo", out var catalogueInfo)
            || catalogueInfo.ValueKind != JsonValueKind.Object
            || !catalogueInfo.TryGetProperty("Schema", out var schema)
            || schema.ValueKind != JsonValueKind.String
            || !string.Equals(schema.GetString(), "igareck.tls.catalogue.v1", StringComparison.Ordinal)
            || !catalogueInfo.TryGetProperty("Version", out var version)
            || version.ValueKind != JsonValueKind.String
            || !string.Equals(version.GetString(), ExpectedCatalogueVersion, StringComparison.Ordinal)
            || !root.TryGetProperty("FamilyRows", out var familyRows)
            || familyRows.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("ProfileRows", out var rows)
            || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Каталог Zapret2 имеет неизвестную схему или версию.");
        }

        if (!catalogueInfo.TryGetProperty("ProfileCount", out var declaredProfileCount)
            || !declaredProfileCount.TryGetInt32(out var profileCount)
            || profileCount != rows.GetArrayLength()
            || !catalogueInfo.TryGetProperty("FamilyCount", out var declaredFamilyCount)
            || !declaredFamilyCount.TryGetInt32(out var familyCount)
            || familyCount != familyRows.GetArrayLength())
        {
            throw new InvalidDataException("Размер каталога Zapret2 не совпадает с CatalogueInfo.");
        }

        var familyNumbers = new HashSet<int>();
        foreach (var family in familyRows.EnumerateArray())
        {
            if (family.ValueKind != JsonValueKind.Object
                || !family.TryGetProperty("Number", out var familyNumberElement)
                || !familyNumberElement.TryGetInt32(out var familyNumber)
                || familyNumber <= 0
                || !family.TryGetProperty("Name", out var familyName)
                || familyName.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(familyName.GetString())
                || !familyNumbers.Add(familyNumber))
            {
                throw new InvalidDataException("В каталоге Zapret2 найдена некорректная или повторяющаяся группа.");
            }
        }

        var recipes = JsonSerializer.Deserialize<List<CatalogueRow>>(
            rows.GetRawText(),
            JsonOptions);

        if (recipes is null || recipes.Count == 0)
            throw new InvalidDataException("Каталог Zapret2 пуст.");

        var valid = new List<Zapret2AdaptiveRecipe>(recipes.Count);
        for (var index = 0; index < recipes.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = recipes[index];

            if (row.Number != index + 1
                || !familyNumbers.Contains(row.Family)
                || string.IsNullOrWhiteSpace(row.Name)
                || !IsSha256(row.RecipeSha256)
                || row.Args is null
                || row.Args.Count == 0
                || row.Args.Any(argument => string.IsNullOrWhiteSpace(argument)))
            {
                throw new InvalidDataException(
                    $"Рецепт #{index + 1} имеет неверный номер, группу, SHA-256 или набор Lua-аргументов.");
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

    private static bool IsSha256(string? value) =>
        value is { Length: 64 }
        && value.All(character =>
            character is >= '0' and <= '9'
            or >= 'a' and <= 'f');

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
        public string? RecipeSha256 { get; init; }
    }
}
