using System.Security.Cryptography;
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
          "CatalogueInfo": {
            "Schema": "igareck.tls.catalogue.v1",
            "Version": "20261023_public_v1",
            "ProfileCount": 2,
            "FamilyCount": 2
          },
          "FamilyRows": [
            { "Number": 1, "Name": "Family One" },
            { "Number": 2, "Name": "Family Two" }
          ],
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
              "RecipeSHA256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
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
              "RecipeSHA256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            }
          ]
        }
        """;

        try
        {
            await File.WriteAllTextAsync(path, json);
            var expectedHash = ComputeSha256(await File.ReadAllBytesAsync(path));
            var catalog = new Zapret2RecipeCatalog(expectedHash);

            var recipes = await catalog.LoadAsync(path);

            Assert.Equal(2, recipes.Count);
            Assert.False(recipes[0].RequiresActualTlsGuard);
            Assert.True(recipes[0].NeedsTimestamps);
            Assert.True(recipes[1].RequiresActualTlsGuard);
            Assert.Equal(new string('b', 64), recipes[1].RecipeSha256);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsCatalogueWithWrongPinnedHash()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fluxroute-catalog-{Guid.NewGuid():N}.json");

        try
        {
            await File.WriteAllTextAsync(path, """{"tampered":true}""");
            var catalog = new Zapret2RecipeCatalog(new string('0', 64));

            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(path));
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
            var expectedHash = ComputeSha256(await File.ReadAllBytesAsync(path));
            var catalog = new Zapret2RecipeCatalog(expectedHash);

            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(path));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

}
