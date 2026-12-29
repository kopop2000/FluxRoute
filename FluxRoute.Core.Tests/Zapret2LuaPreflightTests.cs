using FluxRoute.Core.Models;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2LuaPreflightTests
{
    [Fact]
    public void BuildLuaPreflightAssertions_ValidatesGlobalHandlersAndNativeTlsBlob()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 1,
            Name = "fake + multisplit",
            StockTlsPattern = true,
            Arguments =
            [
                "--lua-desync=fake:blob=fake_default_tls:repeats=1",
                "--lua-desync=multisplit:pos=1,midsld",
                "--lua-desync=fake:blob=fake_default_tls:repeats=2"
            ]
        };

        var assertions = Zapret2AdaptiveProbeRunner.BuildLuaPreflightAssertions(recipe);

        Assert.Contains(
            "assert(type(_G['fake'])=='function','missing Lua handler fake')",
            assertions);
        Assert.Contains(
            "assert(type(_G['multisplit'])=='function','missing Lua handler multisplit')",
            assertions);
        Assert.Contains(
            "assert(type(_G['fake_default_tls'])=='string','missing built-in TLS blob fake_default_tls')",
            assertions);
        Assert.Equal(3, assertions.Count);
        Assert.DoesNotContain(assertions, assertion => assertion.Contains("type('fake')", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildLuaPreflightAssertions_DoesNotRequireTlsPatternWhenRecipeDoesNotUseIt()
    {
        var recipe = new Zapret2AdaptiveRecipe
        {
            Number = 2,
            Name = "multisplit",
            StockTlsPattern = false,
            Arguments = ["--lua-desync=multisplit:pos=1,midsld"]
        };

        var assertions = Zapret2AdaptiveProbeRunner.BuildLuaPreflightAssertions(recipe);

        Assert.Single(assertions);
        Assert.DoesNotContain(assertions, assertion => assertion.Contains("fake_default_tls", StringComparison.Ordinal));
    }
}
