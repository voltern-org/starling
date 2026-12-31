// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

// CSS Values 5 §8.7. The first argument is parsed after substitution.
internal readonly record struct CssAttrArgument(string? Prefix, string Name, string? Unit, CssFunction? Type)
{
    internal bool Untyped => Unit is null && Type is null;

    // CSS Values 5 §3.1.1. A free-form argument is either a single
    // braced block or a sequence with no top-level brace or comma.
    internal static bool ValidReferences(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.RightBrace or CssTokenType.RightSquare
                    or CssTokenType.RightParen or CssTokenType.BadString or CssTokenType.BadUrl }:
                    return false;
                case CssFunction fn:
                    if (fn.Name.Equals("attr", StringComparison.OrdinalIgnoreCase))
                    {
                        var input = new ComponentValues(fn.Values);
                        var position = 0;
                        var head = input.ReadArgument(ref position);
                        if (!ValidArgument(head, allowEmpty: false)
                            || (position <= input.Length && !ValidArgument(input.ReadArgument(ref position), allowEmpty: true))
                            || position <= input.Length)
                        {
                            return false;
                        }
                    }
                    if (fn.Name.Equals("inherit", StringComparison.OrdinalIgnoreCase) && !ValidInherited(fn.Values))
                    {
                        return false;
                    }
                    if (fn.Name.Equals("if", StringComparison.OrdinalIgnoreCase) && !InlineCondition.ValidBranches(fn.Values))
                    {
                        return false;
                    }
                    if (fn.Name.StartsWith("--", StringComparison.Ordinal) && !CustomFunction.ValidArguments(fn.Values))
                    {
                        return false;
                    }
                    if (fn.Name.Equals("random-item", StringComparison.OrdinalIgnoreCase) && !ValidItems(fn.Values))
                    {
                        return false;
                    }
                    if (fn.Name.Equals("ident", StringComparison.OrdinalIgnoreCase) && IdentifierArgument(fn.Values) is null)
                    {
                        return false;
                    }
                    if (!ValidReferences(fn.Values))
                    {
                        return false;
                    }
                    break;
                case CssSimpleBlock block when !ValidReferences(block.Values):
                    return false;
            }
        }
        return true;
    }

    // CSS Values 5 §8.8. One nonempty <declaration-value> is required.
    // A single pair of argument braces protects commas from the outer function.
    internal static IReadOnlyList<CssComponentValue>? IdentifierArgument(IReadOnlyList<CssComponentValue> input)
    {
        var values = new ComponentValues(input);
        if (values.ArgumentCount() != 1 || !ValidArgument(values, allowEmpty: false))
        {
            return null;
        }
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block)
            {
                input = block.Values;
                break;
            }
        }
        var any = false;
        for (var i = 0; i < input.Count; i++)
        {
            if (input[i] is CssTokenValue { Token: { Type: CssTokenType.Semicolon } or { Type: CssTokenType.Delim, Delimiter: '!' } })
            {
                return null;
            }
            any |= input[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace };
        }
        return any ? input : null;
    }

    // CSS Values 5 §8.6. An empty second argument supplies an empty fallback.
    private static bool ValidInherited(IReadOnlyList<CssComponentValue> input)
    {
        var values = new ComponentValues(input);
        var position = 0;
        var first = true;
        do
        {
            var argument = values.ReadArgument(ref position);
            if (!ValidArgument(argument, allowEmpty: !first))
            {
                return false;
            }
            var items = CustomFunction.Trim(Unwrap(argument));
            if (items.Length == 0 ? first : !CustomFunction.ValidBlock(items))
            {
                return false;
            }
            if (!first)
            {
                return position > values.Length;
            }
            first = false;
        } while (position <= values.Length);
        return true;
    }

    // CSS Values 5 §9.2. The first argument must have content but
    // only becomes a <random-key> after substitutions. Items may be empty.
    private static bool ValidItems(IReadOnlyList<CssComponentValue> input)
    {
        var values = new ComponentValues(input);
        var position = 0;
        var first = true;
        do
        {
            var argument = values.ReadArgument(ref position);
            if (!ValidArgument(argument, allowEmpty: !first))
            {
                return false;
            }
            var content = Unwrap(argument);
            var any = false;
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] is CssTokenValue { Token: { Type: CssTokenType.Semicolon } or { Type: CssTokenType.Delim, Delimiter: '!' } })
                {
                    return false;
                }
                any |= content[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace };
            }
            if (first && (!any || position > values.Length))
            {
                return false;
            }
            first = false;
        } while (position <= values.Length);
        return true;
    }

    private static bool ValidArgument(ComponentValues values, bool allowEmpty)
    {
        var braced = false;
        var count = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                count++;
                braced |= values[i] is CssSimpleBlock { StartToken: CssTokenType.LeftBrace };
            }
        }
        return (allowEmpty || count > 0) && (!braced || count == 1);
    }

    internal static ComponentValues Unwrap(ComponentValues values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                return values[i] is CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block
                    ? new ComponentValues(block.Values)
                    : values;
            }
        }
        return values;
    }

    internal static bool TryParse(ComponentValues head, out CssAttrArgument argument)
    {
        argument = default;
        // The longest form has four components. A run of whitespace
        // counts as one separator, including at the edges.
        Span<int> indices = stackalloc int[4];
        Span<byte> kinds = stackalloc byte[9];
        var count = 0;
        var length = 0;
        for (var i = 0; i < head.Length; i++)
        {
            if (head[i] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                if (length == 0 || kinds[length - 1] != ' ')
                {
                    kinds[length++] = (byte)' ';
                }
                continue;
            }
            if (count == indices.Length)
            {
                return false;
            }
            indices[count++] = i;
            kinds[length++] = head[i] switch
            {
                CssTokenValue { Token.Type: CssTokenType.Ident } => (byte)'i',
                CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '|' or '%' } token } => (byte)token.Delimiter,
                CssFunction fn when fn.Name.Equals("type", StringComparison.OrdinalIgnoreCase) => (byte)'t',
                _ => (byte)'?',
            };
        }

        var form = ParseForm(kinds[..length]);
        if (form < 1)
        {
            return false;
        }
        var size = form & 3;
        var prefix = size == 3 ? ((CssTokenValue)head[indices[0]]).Token.Value : null;
        var name = ((CssTokenValue)head[indices[size - 1]]).Token.Value;
        var conversion = form >= 4 ? head[indices[size]] : null;
        var unit = conversion switch
        {
            CssTokenValue { Token.Type: CssTokenType.Ident } ident => ident.Token.Value,
            CssTokenValue => "%",
            _ => null,
        };
        argument = new CssAttrArgument(prefix, name, unit, conversion as CssFunction);
        return true;
    }

    // The low two bits count tokens in the qualified name. Bit 2 marks a type.
    private static int ParseForm(ReadOnlySpan<byte> kinds)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssAttrArgument(kinds) is { } form)
        {
            return form;
        }
#endif
        kinds = kinds.Trim((byte)' ');
        var size = kinds.StartsWith("i|i"u8) ? 3 : kinds.StartsWith("|i"u8) ? 2 : kinds.StartsWith("i"u8) ? 1 : 0;
        if (size == 0)
        {
            return -1;
        }
        var rest = kinds[size..].TrimStart((byte)' ');
        return rest switch
        {
            [] => size,
            [(byte)'i' or (byte)'t' or (byte)'%'] => size + 4,
            _ => -1,
        };
    }

    internal static bool TryNumber(ReadOnlySpan<char> text, out double number)
    {
        number = default;
        return IsNumber(text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            && double.IsFinite(number);
    }

    private static bool IsNumber(ReadOnlySpan<char> text)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssAttrNumber(text) is { } valid)
        {
            return valid;
        }
#endif
        text = text.Trim(" \t\r\n\f");
        var at = text is ['+' or '-', ..] ? 1 : 0;
        var digits = ConsumeDigits(text, ref at);
        if (at < text.Length && text[at] == '.')
        {
            at++;
            if (!ConsumeDigits(text, ref at))
            {
                return false;
            }
        }
        else if (!digits)
        {
            return false;
        }
        if (at < text.Length && text[at] is 'e' or 'E')
        {
            at++;
            if (at < text.Length && text[at] is '+' or '-')
            {
                at++;
            }
            if (!ConsumeDigits(text, ref at))
            {
                return false;
            }
        }
        return at == text.Length;
    }

    private static bool ConsumeDigits(ReadOnlySpan<char> text, ref int at)
    {
        var start = at;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            at++;
        }
        return at > start;
    }
}
