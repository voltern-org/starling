// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class CalcEvaluator
{
    // CSS Values 5 §6.3. A pair contains the calculation, then its
    // percentage. No valid percentage weight can have the number type.
    private static readonly CalcNumber MissingWeight = new(-1);

    private static CalcNode ParseMix(ComponentValues input, MathScope scope)
    {
        var pairs = new CalcNode[2 * input.ArgumentCount()];
        var position = 0;
        NumericType type = NumericType.Unknown;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var stream = new Stream(input.ReadArgument(ref position), scope);
            var value = ParseAdditive(ref stream);
            CheckExpressionDepth(value);
            type = i == 0 ? value.Type : ConsistentType(type, value.Type);
            if (type == NumericType.Unknown)
            {
                throw new FormatException("Inconsistent types in calc-mix().");
            }

            var weight = stream.Read() switch
            {
                null => MissingWeight,
                CssTokenValue { Token: { Type: CssTokenType.Percentage, Number: >= 0 and <= 100 } token }
                    => (CalcNode)new CalcPercentage(token.Number),
                CssFunction function when CssValueParser.IsMathFunction(function.Name.ToLowerInvariant())
                    && ParseFunctionNode(function.Name, function.Values, scope) is { Type: NumericType.Percentage } calculation
                    => new CalcFunction("calc", [calculation], NumericType.Percentage),
                _ => throw new FormatException("Expected a percentage weight in calc-mix()."),
            };
            if (stream.Peek() is not null)
            {
                throw new FormatException("Unexpected token after a calc-mix() weight.");
            }

            pairs[i] = value;
            pairs[i + 1] = weight;
        }

        return Mix(pairs, type);
    }

    internal static CalcNode ResolveMix(CalcFunction function, CssResolutionContext context)
    {
        // Percentages in the weights are independent of the basis used
        // for the terms (for example, the containing block width).
        var pairs = new CalcNode[function.Arguments.Count];
        var weights = context.HasPercentageBasis ? context with { PercentageBasisPx = double.NaN } : context;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            pairs[i] = CssCalcResolver.ResolveNode(function.Arguments[i], context);
            var weight = function.Arguments[i + 1];
            if (weight is CalcFunction { Name: "calc", Arguments: [var expression] })
            {
                var computed = CssCalcResolver.ResolveNode(expression, weights);
                weight = computed is CalcPercentage percent
                    ? new CalcPercentage(double.IsNaN(percent.Value) ? 0 : Math.Clamp(percent.Value, 0, 100))
                    : new CalcFunction("calc", [computed], NumericType.Percentage);
            }

            pairs[i + 1] = weight;
        }

        return Mix(pairs, function.Type);
    }

    private static CalcNode Mix(CalcNode[] pairs, NumericType type)
    {
        double total = 0;
        int missing = 0;
        for (var i = 1; i < pairs.Length; i += 2)
        {
            if (pairs[i] is CalcPercentage percent)
            {
                total += percent.Value;
            }
            else if (pairs[i] is CalcNumber)
            {
                missing++;
            }
            else
            {
                // A deferred weight can change every normalized weight.
                return new CalcFunction("calc-mix", pairs, type);
            }
        }

        var share = missing > 0 && total < 100 ? (100 - total) / missing : 0;
        var basis = Math.Max(100, total);
        int kept = 0;
        var literalType = NumericType.Unknown;
        bool fold = true;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var weight = pairs[i + 1] is CalcPercentage p ? p.Value : share;
            if (weight == 0)
            {
                continue;
            }

            if (kept == 0)
            {
                literalType = pairs[i].Type;
            }
            fold &= pairs[i].Type == literalType && IsAbsoluteLiteral(pairs[i]);
            kept += 2;
        }

        // A zero mix retains the first value's type, including when the
        // other terms would have needed a percentage basis.
        if (kept == 0)
        {
            return CanonicalLiteral(0, pairs[0].Type);
        }

        if (fold)
        {
            return CanonicalLiteral(WeightedValue(pairs, share, basis), literalType);
        }

        int target = 0;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var weight = pairs[i + 1] is CalcPercentage p ? p.Value : share;
            if (weight > 0)
            {
                pairs[target++] = pairs[i];
                pairs[target++] = new CalcPercentage(weight * (100 / basis));
            }
        }

        return new CalcFunction("calc-mix", kept == pairs.Length ? pairs : pairs[..kept], type);
    }

    private static double WeightedValue(CalcNode[] pairs, double share, double basis)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> input = pairs.Length <= 32 ? stackalloc double[pairs.Length] : new double[pairs.Length];
        for (var i = 0; i < pairs.Length; i += 2)
        {
            input[i] = IsAbsoluteLiteral(pairs[i]) ? GetAbsoluteValue(pairs[i]) : 0;
            input[i + 1] = GetAbsoluteValue(pairs[i + 1]);
        }
        if (Starling.Codecs.BloodNative.CssMath(13, input) is { } result)
        {
            return result;
        }
#endif
        var sum = 0.0;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var weight = pairs[i + 1] is CalcPercentage p ? p.Value : share;
            if (weight > 0)
            {
                sum += GetAbsoluteValue(pairs[i]) * (weight / basis);
            }
        }
        return sum;
    }
}
