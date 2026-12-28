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

        Assert.DoesNotContain(mutations, mutation =>
            mutation.Arguments[0].Contains(":seqovl=", StringComparison.Ordinal));
        Assert.DoesNotContain(mutations, mutation =>
            mutation.Arguments[4].Contains(":seqovl=", StringComparison.Ordinal));
        Assert.DoesNotContain(mutations, mutation =>
            mutation.Arguments[5].Contains(":seqovl=", StringComparison.Ordinal));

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
