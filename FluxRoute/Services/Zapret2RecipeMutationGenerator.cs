using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluxRoute.Core.Models;

namespace FluxRoute.Services;

/// <summary>
/// Создаёт ограниченный набор вариантов только для параметров,
/// уже присутствующих в рецепте и встречающихся в проверенном каталоге.
/// </summary>
public static partial class Zapret2RecipeMutationGenerator
{
    private static readonly int[] RepeatsValues = [1, 2, 3];
    private static readonly int[] SequenceOverlapValues = [128, 256, 512, 1024];
    private static readonly HashSet<string> RepeatsHandlers = new(StringComparer.Ordinal)
    {
        "fake",
        "multisplit",
        "hostfakesplit",
        "tcpseg"
    };
    // In these handlers seqovl is a numeric byte count. In multidisorder and
    // fakeddisorder it is a position marker resolved against the payload, so changing
    // it to numeric values would silently disable or alter the intended split position.
    private static readonly HashSet<string> SequenceOverlapHandlers = new(StringComparer.Ordinal)
    {
        "multisplit",
        "fakedsplit",
        "tcpseg"
    };

    public static IEnumerable<Zapret2AdaptiveRecipe> Generate(
        Zapret2AdaptiveRecipe recipe,
        int maximumMutations)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (maximumMutations <= 0)
            yield break;

        var generated = 0;
        for (var argumentIndex = 0; argumentIndex < recipe.Arguments.Count; argumentIndex++)
        {
            var argument = recipe.Arguments[argumentIndex];
            if (!argument.StartsWith("--lua-desync=", StringComparison.Ordinal))
                continue;

            var action = argument["--lua-desync=".Length..];
            var separator = action.IndexOf(':');
            if (separator <= 0)
                continue;

            var handler = action[..separator];
            if (RepeatsHandlers.Contains(handler))
            {
                foreach (var mutation in GenerateParameterValues(argument, "repeats", RepeatsValues))
                {
                    if (generated >= maximumMutations)
                        yield break;

                    var arguments = recipe.Arguments.ToArray();
                    arguments[argumentIndex] = mutation.Argument;
                    generated++;
                    yield return recipe with
                    {
                        Arguments = arguments,
                        MutationSha256 = ComputeMutationSha256(recipe.Init, arguments),
                        IsParameterMutation = true,
                        MutationDescription = $"{handler}.repeats={mutation.Value} (действие {argumentIndex + 1})"
                    };
                }
            }

            if (SequenceOverlapHandlers.Contains(handler))
            {
                foreach (var mutation in GenerateParameterValues(argument, "seqovl", SequenceOverlapValues))
                {
                    if (generated >= maximumMutations)
                        yield break;

                    var arguments = recipe.Arguments.ToArray();
                    arguments[argumentIndex] = mutation.Argument;
                    generated++;
                    yield return recipe with
                    {
                        Arguments = arguments,
                        MutationSha256 = ComputeMutationSha256(recipe.Init, arguments),
                        IsParameterMutation = true,
                        MutationDescription = $"{handler}.seqovl={mutation.Value} (действие {argumentIndex + 1})"
                    };
                }
            }
        }
    }

    private static string ComputeMutationSha256(string? init, IReadOnlyList<string> arguments)
    {
        // NUL delimiters keep the ordered argument sequence unambiguous. The version prefix
        // allows the canonical format to evolve without colliding with older saved mutations.
        var canonical = "fluxroute-zapret2-mutation-v1\0"
            + (init ?? string.Empty)
            + "\0"
            + string.Join("\0", arguments);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
    }

    private static IEnumerable<(string Argument, int Value)> GenerateParameterValues(
        string argument,
        string parameterName,
        IReadOnlyList<int> values)
    {
        var pattern = new Regex(
            $@"(?<=:){Regex.Escape(parameterName)}=(-?\d+)(?=[:]|$)",
            RegexOptions.CultureInvariant);

        var match = pattern.Match(argument);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var currentValue))
            yield break;

        foreach (var value in values)
        {
            if (value == currentValue)
                continue;

            var replacement = pattern.Replace(argument, $"{parameterName}={value}", 1);
            if (!string.Equals(replacement, argument, StringComparison.Ordinal))
                yield return (replacement, value);
        }
    }
}
