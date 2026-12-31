// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

internal sealed record CalcRandomKey(CssRandom.Key Key) : CalcNode
{
    public override NumericType Type => NumericType.Number;
}

public static partial class CalcEvaluator
{
    // Keep the base fraction as the first operand. Binding can replace
    // its key without evaluating percentages that still depend on layout.
    private static CalcNode ParseRandom(ComponentValues input, MathScope scope)
    {
        var cursor = 0;
        if (!CssRandom.TryReadKey(input.ReadArgument(ref cursor), default, out var key, out var fraction))
        {
            key = CssRandom.Automatic(default);
            cursor = 0;
        }

        var count = input.ArgumentCount(cursor);
        if (count is not (2 or 3))
        {
            throw new FormatException("random() requires bounds and an optional step.");
        }

        var args = new CalcNode[count + 1];
        args[0] = fraction switch
        {
            CssTokenValue literal => new CalcNumber(literal.Token.Number),
            CssFunction math => ParseFunctionNode(math.Name, math.Values, scope),
            _ => new CalcRandomKey(key),
        };
        if (args[0].Type != NumericType.Number)
        {
            throw new FormatException("A fixed random key requires a number.");
        }
        for (var i = 1; i < args.Length; i++)
        {
            args[i] = ParseExpression(input.ReadArgument(ref cursor), scope);
        }

        var type = ComparableType(args.AsSpan(1));
        var function = new CalcFunction("random", args, type);
        var result = SimplifyRandom(function);
        if (fraction is CssFunction && ReferenceEquals(result, function) && args[0] is CalcNumber number)
        {
            // This was a calculated <number>, which retains its calc()
            // wrapper in specified style until the function computes.
            args[0] = new CalcFunction("calc", [number], NumericType.Number);
        }
        return result;
    }

    internal static CalcNode SimplifyRandom(CalcFunction function, bool percentages = false)
    {
        var args = function.Arguments;
        if (args[0] is not CalcNumber baseValue)
        {
            return function;
        }
        var fraction = Math.Clamp(baseValue.Value, 0d, Math.BitDecrement(1d));
        for (var i = 1; i < args.Count; i++)
        {
            if (!IsAbsoluteLiteral(args[i]) || args[i] is CalcPercentage && !percentages)
            {
                if (fraction != baseValue.Value)
                {
                    CalcNode[] clamped = [.. args];
                    clamped[0] = new CalcNumber(fraction);
                    return function with { Arguments = clamped };
                }
                return function;
            }
        }

        var result = CssRandom.Sample(fraction, GetAbsoluteValue(args[1]), GetAbsoluteValue(args[2]),
            args.Count == 4 ? GetAbsoluteValue(args[3]) : 0);
        return CanonicalLiteral(result, args[1].Type);
    }
}
