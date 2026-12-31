// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class AnchorQueries
{
    internal static bool IsQuery(string name) =>
        name.Equals("anchor", StringComparison.OrdinalIgnoreCase)
        || name.Equals("anchor-size", StringComparison.OrdinalIgnoreCase);

    // The containing property also restricts functions in a calculation or
    // an unused fallback. A query in a custom property's value is checked
    // only when the cascade substitutes it into a normal declaration.
    internal static bool Allowed(string property, IReadOnlyList<CssComponentValue> values)
    {
        int minimum = RequiredSupport(values);
        if (minimum == 1)
        {
            return true;
        }
        int supported = Syntax(property, 0);
        if (supported == 0)
        {
            supported = property switch
            {
                "top" or "bottom" or "left" or "right" or "inset"
                    or "inset-inline" or "inset-inline-start" or "inset-inline-end"
                    or "inset-block" or "inset-block-start" or "inset-block-end" => 3,
                "width" or "height" or "min-width" or "min-height" or "max-width" or "max-height"
                    or "inline-size" or "block-size" or "min-inline-size" or "max-inline-size"
                    or "min-block-size" or "max-block-size"
                    or "margin" or "margin-left" or "margin-right" or "margin-top" or "margin-bottom"
                    or "margin-inline" or "margin-inline-start" or "margin-inline-end"
                    or "margin-block" or "margin-block-start" or "margin-block-end" => 2,
                _ => 1,
            };
        }
        return supported >= minimum;
    }

    private static int RequiredSupport(IReadOnlyList<CssComponentValue> values)
    {
        int required = 1;
        for (int i = 0; i < values.Count; i++)
        {
            var component = values[i];
            if (component is CssFunction function)
            {
                if (function.Name.Equals("anchor", StringComparison.OrdinalIgnoreCase))
                {
                    return 3;
                }
                if (function.Name.Equals("anchor-size", StringComparison.OrdinalIgnoreCase))
                {
                    required = 2;
                }
                required = Math.Max(required, RequiredSupport(function.Values));
            }
            else if (component is CssSimpleBlock block)
            {
                required = Math.Max(required, RequiredSupport(block.Values));
            }
            if (required == 3)
            {
                return 3;
            }
        }
        return required;
    }

    // The native grammar consumes component kinds. A function or a math
    // expression, including its commas, occupies one slot.
    private const char Invalid = (char)1;
    private const char Identifier = (char)2;
    private const char Side = (char)3;
    private const char Dimension = (char)4;
    private const char Percentage = (char)5;
    private const char Length = (char)6;
    private const char Comma = (char)7;

    internal static CssValue Parse(CssFunction function)
    {
        bool size = function.Name.Equals("anchor-size", StringComparison.OrdinalIgnoreCase);
        Span<char> kinds = stackalloc char[4];
        int count = 0;
        CssValue? first = null;
        CssValue? second = null;
        CssValue? fallback = null;
        var values = function.Values;
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (count == kinds.Length)
            {
                throw Malformed();
            }
            if (values[i] is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                kinds[count++] = Comma;
                continue;
            }
            var part = Read(values[i]);
            kinds[count] = Kind(part);
            if (count == 0)
            {
                first = part;
            }
            else if (count == 1)
            {
                second = part;
            }
            else
            {
                fallback = part;
            }
            count++;
        }

        ReadOnlySpan<char> tokens = count == 0 ? "\0" : kinds[..count];
        var order = Syntax(tokens, size ? 3 : 2);
        if (order == 0)
        {
            order = Order(tokens, size);
        }
        var term = order switch
        {
            2 or 4 => first,
            3 => second,
            5 or 6 or 7 => null,
            _ => throw Malformed(),
        };
        var name = order switch
        {
            3 or 5 => ((CssKeyword)first!).Ident,
            4 => ((CssKeyword)second!).Ident,
            _ => null,
        };
        if (order == 7)
        {
            fallback = first;
        }

        return size ? new CssAnchorSize(name, (term as CssKeyword)?.Name, fallback)
            : new CssAnchor(name, term!, fallback);
    }

    private static CssValue Read(CssComponentValue component)
    {
        if (component is CssTokenValue { Token.Type: CssTokenType.Number, Token.Number: 0 })
        {
            return CssLength.Zero;
        }
        if (component is CssFunction function && CssValueParser.IsMathFunction(function.Name.ToLowerInvariant()))
        {
            return new CssCalc(CalcEvaluator.ParseFunctionNode(function.Name, function.Values));
        }
        if (component is CssTokenValue { Token.Type: CssTokenType.Ident or CssTokenType.Dimension or CssTokenType.Percentage }
            || component is CssFunction query && IsQuery(query.Name))
        {
            return CssValueParser.ParseComponentValue(component);
        }
        throw Malformed();
    }

    private static char Kind(CssValue value)
    {
        if (value is CssKeyword keyword)
        {
            var kind = Syntax(keyword.Name, 1);
            if (kind != 0)
            {
                return (char)kind;
            }
            return keyword.Name switch
            {
                "top" or "bottom" or "left" or "right" or "start" or "end" or "center" or "self-start" or "self-end"
                    or "inside" or "outside" => Side,
                "width" or "height" or "block" or "inline" or "self-block" or "self-inline" => Dimension,
                var name when name.StartsWith("--", StringComparison.Ordinal) => Identifier,
                _ => Invalid,
            };
        }
        return value switch
        {
            CssPercentage or CssCalc { Expression.Type: NumericType.Percentage } => Percentage,
            CssLength or CssAnchor or CssAnchorSize or CssCalc { Expression.Type: NumericType.Length or NumericType.LengthPercentage } => Length,
            _ => Invalid,
        };
    }

    private static int Order(ReadOnlySpan<char> tokens, bool size)
    {
        if (size && tokens.Length == 1)
        {
            if (tokens[0] == 0)
            {
                return 6;
            }
            if (tokens[0] is Percentage or Length)
            {
                return 7;
            }
        }
        if (tokens.Length >= 3 && tokens[^2] == Comma && tokens[^1] is Percentage or Length)
        {
            tokens = tokens[..^2];
        }
        return tokens switch
        {
            [var term] when IsTerm(term, size) => 2,
            [Identifier, var term] when IsTerm(term, size) => 3,
            [var term, Identifier] when IsTerm(term, size) => 4,
            [Identifier] when size => 5,
            _ => 1,
        };

        static bool IsTerm(char kind, bool size) => size ? kind == Dimension : kind is Side or Percentage;
    }

    private static FormatException Malformed() => new("Invalid CSS anchor query.");

    private static int Syntax(ReadOnlySpan<char> input, int mode)
    {
#if STARLING_BLOOD_ENGINE
        return Codecs.BloodNative.AnchorSyntax(input, mode);
#else
        return 0;
#endif
    }
}
