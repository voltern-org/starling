// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.TypedOm;

/// <summary>
/// Property names and value text as Typed OM checks them. The CSS parser
/// recurses once per nested block, so value text is scanned for nesting before
/// the parser sees it.
/// </summary>
internal static class CssValueSource
{
    public const int MaxNesting = CssNumericValue.MaxDepth;

    private static readonly FrozenSet<string> ListValued = FrozenSet.ToFrozenSet(
    [
        "animation", "animation-composition", "animation-delay", "animation-direction", "animation-duration",
        "animation-fill-mode", "animation-iteration-count", "animation-name", "animation-play-state",
        "animation-timeline", "animation-timing-function",
        "background", "background-attachment", "background-blend-mode", "background-clip", "background-image",
        "background-origin", "background-position", "background-position-x", "background-position-y",
        "background-repeat", "background-size",
        "box-shadow", "text-shadow",
        "mask", "mask-clip", "mask-composite", "mask-image", "mask-mode", "mask-origin", "mask-position",
        "mask-repeat", "mask-size",
        "transition", "transition-behavior", "transition-delay", "transition-duration", "transition-property",
        "transition-timing-function",
        "will-change",
    ], StringComparer.Ordinal);

    /// <summary>"Custom property name string": starts with two dashes.</summary>
    public static bool IsCustom(string property) => property.StartsWith("--", StringComparison.Ordinal);

    /// <summary>The property name as maps and parse use it: a custom property as
    /// written, anything else ASCII lowercased.</summary>
    /// <exception cref="CssTypeError">The name is not a valid CSS property.</exception>
    public static string Property(string property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (IsCustom(property))
        {
            return property;
        }

        string name = property.ToLowerInvariant();
        return PropertyRegistry.TryGetPropertyId(name, out _) || PropertyRegistry.TryGetLonghands(name, out _)
            ? name
            : throw new CssTypeError($"'{property}' is not a CSS property.");
    }

    public static bool IsShorthand(string property) => PropertyRegistry.TryGetLonghands(property, out _);

    public static bool IsListValued(string property)
    {
        var name = property.AsSpan();
        if (name.StartsWith("-webkit-", StringComparison.Ordinal))
        {
            name = name[8..];
        }

        return ListValued.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name);
    }

    /// <summary>The component values of <paramref name="text"/> without leading or
    /// trailing whitespace, or null when the text cannot be one declaration's value:
    /// it nests too deeply, leaves a block open or closes one it did not open, or
    /// holds a bad token or a top-level <c>;</c> or <c>!</c>.</summary>
    public static List<CssComponentValue>? Components(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = CssTokenizer.Tokenize(text);
        var open = new Stack<CssTokenType>();
        foreach (var token in tokens)
        {
            switch (token.Type)
            {
                case CssTokenType.Function or CssTokenType.LeftParen:
                    if (open.Count == MaxNesting)
                    {
                        return null;
                    }

                    open.Push(CssTokenType.RightParen);
                    break;
                case CssTokenType.LeftSquare:
                    if (open.Count == MaxNesting)
                    {
                        return null;
                    }

                    open.Push(CssTokenType.RightSquare);
                    break;
                case CssTokenType.LeftBrace:
                    if (open.Count == MaxNesting)
                    {
                        return null;
                    }

                    open.Push(CssTokenType.RightBrace);
                    break;
                case CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace:
                    if (open.Count == 0 || open.Pop() != token.Type)
                    {
                        return null;
                    }

                    break;
                case CssTokenType.BadString or CssTokenType.BadUrl:
                    return null;
                case CssTokenType.Semicolon when open.Count == 0:
                    return null;
                case CssTokenType.Delim when token.Delimiter == '!' && open.Count == 0:
                    return null;
            }
        }

        if (open.Count != 0)
        {
            return null;
        }

        var values = new List<CssComponentValue>(new CssParser(text, tokens).ParseComponentValueList());
        while (values.Count > 0 && IsWhitespace(values[^1]))
        {
            values.RemoveAt(values.Count - 1);
        }

        int start = 0;
        while (start < values.Count && IsWhitespace(values[start]))
        {
            start++;
        }

        return values[start..];
    }

    /// <summary>Whether <paramref name="values"/> is a valid value for the property,
    /// by the same check as <c>CSS.supports()</c>. Every custom property value is valid.</summary>
    public static bool IsValid(string property, IReadOnlyList<CssComponentValue> values)
    {
        if (IsCustom(property))
        {
            return true;
        }

        return values.Count > 0 && SupportsEvaluator.IsSupportedDeclaration(property, values);
    }

    public static bool IsWhitespace(CssComponentValue value) => value is CssTokenValue { Token.Type: CssTokenType.Whitespace };

    public static bool IsComma(CssComponentValue value) => value is CssTokenValue { Token.Type: CssTokenType.Comma };

    public static bool ContainsVar(IReadOnlyList<CssComponentValue> values)
    {
        var pending = new Stack<IReadOnlyList<CssComponentValue>>();
        pending.Push(values);
        while (pending.Count > 0)
        {
            foreach (var value in pending.Pop())
            {
                switch (value)
                {
                    case CssFunction function when function.Name.Equals("var", StringComparison.OrdinalIgnoreCase):
                        return true;
                    case CssFunction function:
                        pending.Push(function.Values);
                        break;
                    case CssSimpleBlock block:
                        pending.Push(block.Values);
                        break;
                }
            }
        }

        return false;
    }

    /// <summary>"Subdivide into iterations": the comma-separated items of a
    /// list-valued property, or the whole value.</summary>
    public static List<List<CssComponentValue>> Iterations(string property, List<CssComponentValue> values)
    {
        if (!IsListValued(property) || ContainsVar(values))
        {
            return [values];
        }

        var result = new List<List<CssComponentValue>>();
        var current = new List<CssComponentValue>();
        foreach (var value in values)
        {
            if (IsComma(value))
            {
                result.Add(Trim(current));
                current = [];
            }
            else
            {
                current.Add(value);
            }
        }

        result.Add(Trim(current));
        return result;
    }

    private static List<CssComponentValue> Trim(List<CssComponentValue> values)
    {
        int start = 0;
        int end = values.Count;
        while (start < end && IsWhitespace(values[start]))
        {
            start++;
        }

        while (end > start && IsWhitespace(values[end - 1]))
        {
            end--;
        }

        return values[start..end];
    }

    /// <summary>The concatenated serializations of component values.</summary>
    public static string Serialize(IEnumerable<CssComponentValue> values)
    {
        var text = new StringBuilder();
        foreach (var value in values)
        {
            Append(text, value);
        }

        return text.ToString();
    }

    // Recursion follows block nesting, which Components() bounds.
    public static void Append(StringBuilder text, CssComponentValue value)
    {
        switch (value)
        {
            case CssTokenValue { Token: var token }:
                text.Append(TokenText(token));
                break;
            case CssFunction function:
                text.Append(SelectorSerializer.SerializeIdent(function.Name)).Append('(');
                foreach (var item in function.Values)
                {
                    Append(text, item);
                }

                text.Append(')');
                break;
            case CssSimpleBlock block:
                var (open, close) = block.StartToken switch
                {
                    CssTokenType.LeftSquare => ('[', ']'),
                    CssTokenType.LeftBrace => ('{', '}'),
                    _ => ('(', ')'),
                };
                text.Append(open);
                foreach (var item in block.Values)
                {
                    Append(text, item);
                }

                text.Append(close);
                break;
        }
    }

    public static string TokenText(CssToken token) => token.Type switch
    {
        CssTokenType.Ident => SelectorSerializer.SerializeIdent(token.Value),
        CssTokenType.AtKeyword => "@" + SelectorSerializer.SerializeIdent(token.Value),
        CssTokenType.Hash => "#" + (token.HashIsId ? SelectorSerializer.SerializeIdent(token.Value) : token.Value),
        CssTokenType.String => SelectorSerializer.SerializeString(token.Value),
        CssTokenType.Url => "url(" + SelectorSerializer.SerializeString(token.Value) + ")",
        CssTokenType.Number => CssValueSerializer.SerializeNumber(token.Number),
        CssTokenType.Percentage => CssValueSerializer.SerializeNumber(token.Number) + "%",
        CssTokenType.Dimension => CssValueSerializer.SerializeNumber(token.Number) + SelectorSerializer.SerializeIdent(token.Unit),
        CssTokenType.Delim => token.Delimiter.ToString(),
        CssTokenType.Whitespace => " ",
        CssTokenType.Cdo => "<!--",
        CssTokenType.Cdc => "-->",
        CssTokenType.Colon => ":",
        CssTokenType.Semicolon => ";",
        CssTokenType.Comma => ",",
        CssTokenType.LeftSquare => "[",
        CssTokenType.RightSquare => "]",
        CssTokenType.LeftParen => "(",
        CssTokenType.RightParen => ")",
        CssTokenType.LeftBrace => "{",
        CssTokenType.RightBrace => "}",
        _ => string.Empty,
    };
}
