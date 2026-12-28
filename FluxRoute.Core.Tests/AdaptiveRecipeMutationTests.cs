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
    public void GenerateMutations_EmitsDeterministicHashForExactMutatedArguments()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 9,
            Name = "hash test",
            RecipeSha256 = new string('a', 64),
            Init = "custom_init()",
            Arguments = ["--lua-desync=multisplit:pos=1,midsld:repeats=1"]
        };

        var firstRun = Zapret2RecipeMutationGenerator.Generate(recipe, 1).Single();
        var secondRun = Zapret2RecipeMutationGenerator.Generate(recipe, 1).Single();

        Assert.Equal(recipe.RecipeSha256, firstRun.RecipeSha256);
        Assert.Matches("^[0-9a-f]{64}$", firstRun.MutationSha256);
        Assert.Equal(firstRun.MutationSha256, secondRun.MutationSha256);
        Assert.NotEqual(recipe.RecipeSha256, firstRun.MutationSha256);
        Assert.NotEqual(recipe.Arguments[0], firstRun.Arguments[0]);
    }

    [Fact]
    public void GenerateMutations_ChangesNumericSequenceOverlapOnlyForNumericHandlers()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 3,
            Name = "mixed numeric and marker seqovl",
            Arguments =
            [
                "--lua-desync=fake:blob=fake_default_tls:seqovl=128",
                "--lua-desync=multisplit:pos=1,midsld:seqovl=128",
                "--lua-desync=fakedsplit:pos=host:seqovl=256",
                "--lua-desync=tcpseg:pos=host,endhost:seqovl=512",
                "--lua-desync=multidisorder:pos=2,midsld:seqovl=midsld",
                "--lua-desync=fakeddisorder:pos=2:seqovl=host"
            ]
        };

        var mutations = Zapret2RecipeMutationGenerator.Generate(recipe, 32).ToList();

        Assert.All(mutations, mutation =>
        {
            // These values must be preserved exactly; only numeric seqovl values on supported
            // handlers (multisplit, fakedsplit and tcpseg) may be changed.
            Assert.Equal(recipe.Arguments[0], mutation.Arguments[0]);
            Assert.Equal(recipe.Arguments[4], mutation.Arguments[4]);
            Assert.Equal(recipe.Arguments[5], mutation.Arguments[5]);
        });

        Assert.Contains(mutations, mutation =>
            mutation.Arguments[1].Contains(":seqovl=256", StringComparison.Ordinal)
            && mutation.MutationDescription?.StartsWith("multisplit.seqovl=256", StringComparison.Ordinal) == true);
        Assert.Contains(mutations, mutation =>
            mutation.Arguments[2].Contains(":seqovl=128", StringComparison.Ordinal)
            && mutation.MutationDescription?.StartsWith("fakedsplit.seqovl=128", StringComparison.Ordinal) == true);
        Assert.Contains(mutations, mutation =>
            mutation.Arguments[3].Contains(":seqovl=128", StringComparison.Ordinal)
            && mutation.MutationDescription?.StartsWith("tcpseg.seqovl=128", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void GenerateMutations_OnlyChangesRepeatsForSupportedHandlers()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 4,
            Name = "unsupported handler",
            Arguments = ["--lua-desync=unknown_handler:repeats=1"]
        };

        Assert.Empty(Zapret2RecipeMutationGenerator.Generate(recipe, 20));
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
