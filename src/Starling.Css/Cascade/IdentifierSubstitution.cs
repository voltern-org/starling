// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

internal static partial class ArbitrarySubstitution
{
    // Pending declarations and custom properties compute before font metrics
    // are known. The cascade supplies those metrics only if a numeric part
    // needs them. The context is local to one element and one cascade.
    internal sealed class IdentifierContext
    {
        internal CssResolutionContext? Lengths { get; set; }
        internal CssResolutionContext? FontLengths { get; set; }
        internal bool NeedsLengths { get; set; }
        internal bool ReadsContainer { get; set; }
        internal bool ReadsSiblings { get; set; }

        internal void Reset(CssResolutionContext? lengths, CssResolutionContext? fontLengths)
        {
            Lengths = lengths;
            FontLengths = fontLengths;
            NeedsLengths = ReadsContainer = ReadsSiblings = false;
        }
    }

    // CSS Values 5 §8.8. Substitute first, then concatenate decoded pieces.
    // Escaping belongs to the serialization of the resulting single token.
    private static bool TrySubstituteIdentifier<TLookup>(
        CssFunction reference, TLookup customProperties, Element element, List<CssComponentValue> output,
        ref int budget, int depth, AttributeExpansion? expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (depth >= CssParser.MaxNestingDepth || CssAttrArgument.IdentifierArgument(reference.Values) is not { } input)
        {
            return false;
        }

        var pieces = new List<CssComponentValue>(input.Count);
        var remaining = budget;
        if (!TrySubstitute(input, customProperties, element, pieces, ref remaining, depth + 1, expansion))
        {
            budget = remaining;
            return false;
        }

        var name = new StringBuilder();
        var resolved = TreeCounting.BindTokens(pieces, element);
        if (!ReferenceEquals(resolved, pieces) && customProperties.Identifiers is { } identifiers)
        {
            identifiers.ReadsSiblings = true;
        }
        for (var i = 0; i < resolved.Count; i++)
        {
            switch (resolved[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.String or CssTokenType.Ident, Value: var text } }:
                    name.Append(text);
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true, Number: var integer } } when double.IsFinite(integer):
                    CssValueSerializer.AppendNumber(name, integer);
                    break;
                case CssFunction math when CssValueParser.IsMathFunction(math.Name.ToLowerInvariant()):
                    try
                    {
                        var value = CalcEvaluator.ParseFunction(math.Name, math.Values);
                        if (value is CssCalc && customProperties.Identifiers is { } context)
                        {
                            context.NeedsLengths |= customProperties.Lengths is null;
                            context.ReadsContainer |= CssCalcResolver.UsesContainerUnits(value);
                        }
                        if (CssCalcResolver.Resolve(value, customProperties.Lengths ?? CssResolutionContext.Default) is not CssNumber number)
                        {
                            return false;
                        }

                        // <integer> rounds ties towards positive infinity.
                        var floor = Math.Floor(number.Value);
                        CssValueSerializer.AppendNumber(name, number.Value - floor >= 0.5 ? floor + 1 : floor);
                    }
                    catch (FormatException)
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
            if (name.Length > budget)
            {
                budget = -1;
                return false;
            }
        }
        if (name.Length == 0)
        {
            return false;
        }

        var token = new CssTokenValue(new CssToken(CssTokenType.Ident, name.ToString()))
        {
            AttributeTainted = reference.AttributeTainted || HasAttributeValue(pieces),
        };
        if (!TryCharge(token, ref budget, depth))
        {
            return false;
        }
        output.Add(token);
        return true;
    }

    // The name argument of var() can itself contain arbitrary substitutions.
    // Keep the common literal --name path allocation free.
    private static string? ResolveVariableName<TLookup>(
        IReadOnlyList<CssComponentValue> arguments, TLookup customProperties, Element element,
        ref int budget, int depth, AttributeExpansion? expansion, ref bool attribute)
        where TLookup : ICustomPropertyLookup
    {
        if (VariableName(arguments) is { } literal)
        {
            return literal;
        }
        var position = 0;
        var head = CssAttrArgument.Unwrap(new ComponentValues(arguments).ReadArgument(ref position));
        if (!NeedsSubstitution(head) || depth >= CssParser.MaxNestingDepth)
        {
            return null;
        }

        var input = new List<CssComponentValue>(head.Length);
        for (var i = 0; i < head.Length; i++)
        {
            input.Add(head[i]);
        }
        var resolved = new List<CssComponentValue>(head.Length);
        if (!TrySubstitute(input, customProperties, element, resolved, ref budget, depth + 1, expansion))
        {
            return null;
        }
        attribute |= HasAttributeValue(resolved);
        return IndexOfComma(resolved) == -1 ? VariableName(resolved) : null;
    }
}
