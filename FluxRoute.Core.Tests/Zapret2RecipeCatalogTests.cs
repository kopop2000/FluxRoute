using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2RecipeCatalogTests
{
    [Fact]
    public async Task LoadAsync_PreservesAllRecipesAndMarksActualTlsGuardRequirement()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fluxroute-catalog-{Guid.NewGuid():N}.json");
        const string json = """
        {
          "ProfileRows": [
            {
              "Number": 1,
              "Family": 1,
              "Variant": 1,
              "Name": "stock fake",
              "Processing": "TS",
              "Chain": "fake + multisplit",
              "Args": [
                "--payload=tls_client_hello",
                "--lua-desync=fake:blob=fake_default_tls:tcp_ts=-1000:repeats=1"
              ],
              "NeedsTimestamps": true,
              "StockTlsPattern": true,
              "PrefixOnly": false,
              "RecipeSHA256": "abc"
            },
            {
              "Number": 2,
              "Family": 2,
              "Variant": 1,
              "Name": "actual tls",
              "Processing": "TLS",
              "Chain": "fake + multisplit",
              "Args": [
                "--payload=tls_client_hello",
                "--lua-desync=fake:blob=reasm_data:tls_mod=sni=example.com:repeats=1"
              ],
              "NeedsTimestamps": false,
              "StockTlsPattern": true,
              "PrefixOnly": false,
              "RecipeSHA256": "def"
            }
          ]
        }
        """;

        try
        {
            await File.WriteAllTextAsync(path, json);
            var catalog = new Zapret2RecipeCatalog();

            var recipes = await catalog.LoadAsync(path);

            Assert.Equal(2, recipes.Count);
            Assert.False(recipes[0].RequiresActualTlsGuard);
            Assert.True(recipes[0].NeedsTimestamps);
            Assert.True(recipes[1].RequiresActualTlsGuard);
            Assert.Equal("def", recipes[1].RecipeSha256);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsMissingProfileRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fluxroute-catalog-{Guid.NewGuid():N}.json");

        try
        {
            await File.WriteAllTextAsync(path, """{"NotProfiles":[]}""");
            var catalog = new Zapret2RecipeCatalog();

            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(path));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
