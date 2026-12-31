// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

internal static partial class ArbitrarySubstitution
{
    // CSS Values 5 §9.2. The key may depend on another substitution.
    // Only the selected item can read variables, carry taint or form a cycle.
    private static bool TrySubstituteRandomItem<TLookup>(
        CssFunction reference, TLookup customProperties, Element element, List<CssComponentValue> output,
        ref int budget, ref CssRandom.Sequence randoms, int depth, AttributeExpansion? expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (depth >= CssParser.MaxNestingDepth)
        {
            return false;
        }

        var position = randoms.Next();
        var input = new ComponentValues(reference.Values);
        var cursor = 0;
        var head = RandomArgument(input.ReadArgument(ref cursor));
        var count = input.ArgumentCount(cursor);
        var resolved = new List<CssComponentValue>(head.Length);
        if (count == 0 || !TrySubstitute(head, customProperties, element, resolved, ref budget, ref randoms, depth + 1, expansion))
        {
            return false;
        }
        var arguments = CssRandom.Index(resolved, ref randoms);
        if (!CssRandom.TryReadKey(new ComponentValues(arguments), position, out var key, out var fixedValue))
        {
            return false;
        }

        double fraction;
        if (fixedValue is CssTokenValue literal)
        {
            fraction = literal.Token.Number;
        }
        else if (fixedValue is CssFunction calculation)
        {
            try
            {
                var value = CalcEvaluator.ParseFunction(calculation.Name, calculation.Values);
                var bound = TreeCounting.Bind(value, element);
                if (customProperties.Identifiers is { } context)
                {
                    context.ReadsSiblings |= !ReferenceEquals(value, bound);
                    context.NeedsLengths |= bound is CssCalc && customProperties.Lengths is null;
                    context.ReadsContainer |= CssCalcResolver.UsesContainerUnits(bound);
                }
                if (CssCalcResolver.Resolve(bound, customProperties.Lengths ?? CssResolutionContext.Default) is not CssNumber number)
                {
                    return false;
                }
                fraction = Math.Clamp(number.Value, 0, 1);
            }
            catch (FormatException)
            {
                return false;
            }
        }
        else
        {
            if (key.ElementScoped && customProperties.Identifiers is { } context)
            {
                context.ReadsSiblings = true;
            }
            fraction = key.Fraction(element, randoms.Frame);
        }

        var index = (int)CssRandom.Sample(fraction, 0, count - 1, 1);
        for (var i = 0; i < index; i++)
        {
            input.ReadArgument(ref cursor);
        }
        var item = RandomArgument(input.ReadArgument(ref cursor));
        var start = output.Count;
        if (!TrySubstitute(item, customProperties, element, output, ref budget, ref randoms, depth + 1, expansion))
        {
            return false;
        }
        if (reference.AttributeTainted || HasAttributeValue(resolved) || HasAttributeValue(output, start))
        {
            MarkAttributeValues(output, start);
        }
        return true;
    }

    private static CssComponentValue[] RandomArgument(ComponentValues input)
    {
        var values = CssAttrArgument.Unwrap(input);
        var start = 0;
        var end = values.Length;
        while (start < end && values[start] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            start++;
        }
        while (start < end && values[end - 1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            end--;
        }
        var result = new CssComponentValue[end - start];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = values[start + i];
        }
        return result;
    }
}
