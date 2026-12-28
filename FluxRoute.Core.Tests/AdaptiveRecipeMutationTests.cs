using FluxRoute.Core.Models;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class AdaptiveRecipeMutationTests
{
    [Fact]
    public void GenerateMutations_ChangesOnlySupportedExistingParameters()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 1,
            Name = "fake + multisplit",
            Arguments =
            [
                "--payload=tls_client_hello",
                "--lua-desync=fake:blob=fake_default_tls:tcp_ts=-1000:repeats=1",
                "--lua-desync=multisplit:pos=1,midsld"
            ]
        };

        var mutations = Zapret2RecipeMutationGenerator.Generate(recipe, 8).ToList();

        Assert.Contains(mutations, x =>
            x.MutationDescription?.StartsWith("fake.repeats=2", StringComparison.Ordinal) == true
            && x.Arguments[1].Contains(":repeats=2", StringComparison.Ordinal)
            && !x.Arguments[1].Contains("::repeats=", StringComparison.Ordinal));
        Assert.Contains(mutations, x =>
            x.MutationDescription?.StartsWith("fake.repeats=3", StringComparison.Ordinal) == true
            && x.Arguments[1].Contains(":repeats=3", StringComparison.Ordinal)
            && !x.Arguments[1].Contains("::repeats=", StringComparison.Ordinal));
        Assert.All(mutations, x =>
            Assert.Equal("--lua-desync=multisplit:pos=1,midsld", x.Arguments[2]));
    }

    [Fact]
    public void GenerateMutations_DoesNotInventParameters()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 2,
            Name = "multisplit",
            Arguments = ["--payload=tls_client_hello", "--lua-desync=multisplit:pos=1,midsld"]
        };

        Assert.Empty(Zapret2RecipeMutationGenerator.Generate(recipe, 8));
    }
}
