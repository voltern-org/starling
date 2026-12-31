// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

internal static partial class ArbitrarySubstitution
{
    // CSS Values 5 §8.3. Substitute a condition before parsing it. Only
    // the chosen branch supplies a value or contributes dependencies.
    private static bool TrySubstituteCondition<TLookup>(
        CssFunction reference, TLookup lookup, Element element, List<CssComponentValue> output,
        ref int budget, ref CssRandom.Sequence randoms, int depth, AttributeExpansion? expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (depth >= CssParser.MaxNestingDepth || !InlineCondition.ValidBranches(reference.Values))
        {
            return false;
        }
        var input = new ComponentValues(reference.Values);
        var query = new ConditionReader<TLookup>(lookup, element);
        var cursor = 0;
        var tainted = reference.AttributeTainted;
        while (cursor < input.Length)
        {
            var start = cursor;
            while (cursor < input.Length && input[cursor] is not CssTokenValue { Token.Type: CssTokenType.Colon })
            {
                cursor++;
            }
            if (cursor == input.Length)
            {
                break;
            }

            var source = Argument(input, start, cursor++);
            var resolved = new List<CssComponentValue>(source.Length);
            var valid = TrySubstitute(source, lookup, element, resolved, ref budget, ref randoms, depth + 1, expansion);
            if (budget < 0 || expansion?.Cyclic == true)
            {
                return false;
            }
            tainted |= HasAttributeValue(resolved);
            start = cursor;
            while (cursor < input.Length && input[cursor] is not CssTokenValue { Token.Type: CssTokenType.Semicolon })
            {
                cursor++;
            }
            var end = cursor++;
            if (!valid || !query.Matches(CssRandom.Index(resolved, ref randoms), depth + 1))
            {
                continue;
            }

            var first = output.Count;
            var branch = Argument(input, start, end);
            if (!TrySubstitute(branch, lookup, element, output, ref budget, ref randoms, depth + 1, expansion))
            {
                return false;
            }
            if (tainted || query.Tainted || HasAttributeValue(output, first))
            {
                MarkAttributeValues(output, first);
            }
            return true;
        }
        return true;

        static CssComponentValue[] Argument(ComponentValues input, int start, int end)
        {
            var values = CustomFunction.Trim(input, start, end);
            return values is [CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block]
                ? CustomFunction.Trim(new ComponentValues(block.Values)) : values;
        }
    }

    private struct ConditionReader<TLookup>(TLookup lookup, Element element) where TLookup : ICustomPropertyLookup
    {
        internal bool Tainted { get; private set; }

        internal bool Matches(IReadOnlyList<CssComponentValue> values, int depth)
        {
            var tokens = CustomFunction.Trim(new ComponentValues(values));
            return tokens.Length == 1 && Ident(tokens[0], "else") || Evaluate(tokens, style: false, depth);
        }

        private static bool Ident(CssComponentValue token, string text)
            => token is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var value } }
                && value.Equals(text, StringComparison.OrdinalIgnoreCase);

        private bool Evaluate(CssComponentValue[] input, bool style, int depth)
        {
            if (input.Length == 0 || depth >= CssParser.MaxNestingDepth)
            {
                return false;
            }
            if (style && input[0] is not CssSimpleBlock && !Ident(input[0], "not"))
            {
                return Feature(input);
            }

            Span<byte> kinds = input.Length <= 32 ? stackalloc byte[input.Length] : new byte[input.Length];
            var count = 0;
            foreach (var token in input)
            {
                if (token is CssTokenValue { Token.Type: CssTokenType.Whitespace })
                {
                    continue;
                }
                kinds[count++] = token switch
                {
                    CssSimpleBlock { StartToken: CssTokenType.LeftParen } block
                        => Operand(Evaluate(CustomFunction.Trim(new ComponentValues(block.Values)), style, depth + 1)),
                    CssFunction query when !style => Operand(Test(query, depth + 1)),
                    _ when Ident(token, "not") => (byte)'!',
                    _ when Ident(token, "and") => (byte)'&',
                    _ when Ident(token, "or") => (byte)'|',
                    _ => 0,
                };
            }
            return SupportsEvaluator.EvaluateOperators(kinds[..count]);

            static byte Operand(bool value) => value ? (byte)'T' : (byte)'F';
        }

        private bool Test(CssFunction query, int depth)
        {
            if (query.Name.Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                return Evaluate(CustomFunction.Trim(new ComponentValues(query.Values)), style: true, depth);
            }
            if (query.Name.Equals("supports", StringComparison.OrdinalIgnoreCase))
            {
                return SupportsEvaluator.EvaluateImport(query.Values);
            }
            if (query.Name.Equals("media", StringComparison.OrdinalIgnoreCase)
                && lookup.Identifiers?.Engine is { } engine)
            {
                var values = CustomFunction.Trim(new ComponentValues(query.Values));
                var condition = CssomText.Verbatim(values);
                return values.Length > 0 && engine.MatchMedia(values[0] is CssSimpleBlock || Ident(values[0], "not")
                    ? condition : "(" + condition + ")");
            }
            return false;
        }

        private bool Feature(CssComponentValue[] input)
        {
            if (input[0] is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
                || !name.StartsWith("--", StringComparison.Ordinal))
            {
                return Range(input);
            }

            var index = 1;
            while (index < input.Length && input[index] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                index++;
            }
            if (index < input.Length && input[index] is not CssTokenValue { Token.Type: CssTokenType.Colon })
            {
                return Range(input);
            }
            // Querying the property being computed is false. It does not
            // register a var() cycle in the surrounding declaration.
            if (lookup.IsResolving(name))
            {
                return false;
            }

            var context = lookup.Identifiers;
            var local = lookup is FunctionFrame frame ? frame.LocalSyntax(name) : null;
            var registration = local is null ? context?.Registrations?.GetValueOrDefault(name) : null;
            var syntax = local ?? registration?.Syntax;
            IReadOnlyList<CssComponentValue>? actual = Read(name);
            IReadOnlyList<CssComponentValue>? expected;
            var existence = index == input.Length;
            if (existence)
            {
                expected = registration?.InitialValue;
            }
            else
            {
                expected = CustomFunction.Trim(new ComponentValues(input), index + 1);
                if (PropertyRegistry.CssWideKeyword(expected) is { } keyword)
                {
                    if (keyword is not ("initial" or "inherit" or "unset") || context?.Inherited is null)
                    {
                        return false;
                    }
                    expected = local is not null && lookup is FunctionFrame bindings
                        ? bindings.LocalKeyword(name, keyword)
                        : CustomPropertyCascade.ResolveKeyword(keyword, name, registration, context.Inherited);
                }
            }
            if (actual is null || expected is null)
            {
                return existence != (actual is null && expected is null);
            }
            if (syntax is { IsUniversal: false })
            {
                actual = Typed(actual, syntax);
                expected = Typed(expected, syntax);
                if (actual is null || expected is null)
                {
                    return false;
                }
            }
            return existence != ComputedStyle.SameComponents(actual, expected);
        }

        private IReadOnlyList<CssComponentValue>? Read(string name)
        {
            if (!lookup.TryGetValue(name, out var value))
            {
                return null;
            }
            Tainted |= HasAttributeValue(value);
            return value;
        }

        private IReadOnlyList<CssComponentValue>? Typed(IReadOnlyList<CssComponentValue> values, CustomPropertySyntax syntax)
        {
            var bound = TreeCounting.BindTokens(values, element);
            if (!syntax.Matches(bound))
            {
                return null;
            }
            if (lookup.Identifiers is { } context)
            {
                context.NeedsLengths |= syntax.IncludesLength && lookup.Lengths is null;
                context.ReadsSiblings |= !ReferenceEquals(values, bound);
            }
            return syntax.Compute(bound, lookup.Lengths ?? CssResolutionContext.Default, element.OwnerDocument?.BaseUrl);
        }

        // CSS Conditional 5 §6. A style range compares two or three
        // numeric values. Resolve each operand independently.
        private bool Range(CssComponentValue[] input)
        {
            Span<double> terms = stackalloc double[8];
            var count = 0;
            var start = 0;
            for (var i = 0; i <= input.Length; i++)
            {
                if (i < input.Length && input[i] is not CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '<' or '>' or '=' } })
                {
                    continue;
                }
                var operand = CustomFunction.Trim(new ComponentValues(input), start, i);
                if (operand.Length != 1 || !Numeric(operand[0], out terms[count], out terms[count + 1]))
                {
                    return false;
                }
                count += 2;
                if (i == input.Length)
                {
                    break;
                }
                if (count == terms.Length)
                {
                    return false;
                }

                var op = ((CssTokenValue)input[i]).Token.Delimiter;
                var inclusive = op != '=' && i + 1 < input.Length
                    && input[i + 1] is CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '=' } };
                terms[count++] = op == '=' ? 0 : (op == '<' ? -1 : 1) * (inclusive ? 1 : 2);
                if (inclusive)
                {
                    i++;
                }
                start = i + 1;
            }

            return count >= 5 && Compare(terms[..count]);
        }

        private bool Numeric(CssComponentValue input, out double kind, out double value)
        {
            kind = value = 0;
            if (input is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
                && name.StartsWith("--", StringComparison.Ordinal))
            {
                if (lookup.IsResolving(name) || Read(name) is not { } tokens
                    || CustomFunction.Trim(new ComponentValues(tokens)) is not [var token])
                {
                    return false;
                }
                input = token;
            }

            try
            {
                var parsed = CssValueParser.ParseComponentValue(input);
                var bound = TreeCounting.Bind(parsed, element);
                if (lookup.Identifiers is { } context)
                {
                    context.NeedsLengths |= bound is CssLength or CssCalc && lookup.Lengths is null;
                    context.ReadsContainer |= CssCalcResolver.UsesContainerUnits(bound);
                    context.ReadsSiblings |= !ReferenceEquals(parsed, bound);
                }
                (kind, value) = CssCalcResolver.Resolve(bound, lookup.Lengths ?? CssResolutionContext.Default) switch
                {
                    CssNumber n => (1, n.Value),
                    CssLength { Unit: CssLengthUnit.Px } l => (2, l.Value),
                    CssPercentage p => (3, p.Value),
                    CssAngle a => (4, a.InDegrees),
                    CssTime t => (5, t.InSeconds),
                    CssFrequency f => (6, f.InHertz),
                    CssResolution r => (7, r.InDppx),
                    _ => (0, 0d),
                };
                return kind != 0;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static bool Compare(ReadOnlySpan<double> terms)
        {
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.CssStyleRange(terms) is { } result)
            {
                return result;
            }
#endif
            if (terms.Length == 8 && terms[2] * terms[5] <= 0)
            {
                return false;
            }
            for (var i = 0; i + 4 < terms.Length; i += 3)
            {
                var a = terms[i];
                var b = terms[i + 3];
                var x = terms[i + 1];
                var y = terms[i + 4];
                if (a != b && !(a == 1 && x == 0 && b == 2) && !(b == 1 && y == 0 && a == 2))
                {
                    return false;
                }
                var matches = terms[i + 2] switch
                {
                    -2 => x < y,
                    -1 => x <= y,
                    0 => x == y,
                    1 => x >= y,
                    _ => x > y,
                };
                if (!matches)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
