using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Properties;

/// <summary>
/// Family-name aware value parser for the <c>font-family</c> property.
/// Differs from <see cref="CssValueParser"/> in two ways:
/// <list type="bullet">
///   <item>Preserves the original case of unquoted ident family names (the
///   generic value parser lowercases all idents, which is wrong for family
///   identifiers like <c>Helvetica</c> or <c>Open</c> followed by <c>Sans</c>).</item>
///   <item>Splits the list on commas at the top level so each comma-separated
///   entry becomes its own <see cref="CssValue"/> (quoted string or
///   space-joined ident sequence).</item>
/// </list>
/// </summary>
internal static class FontFamilyValueParser
{
    public static List<CssValue> Parse(IReadOnlyList<CssComponentValue> values)
    {
        var result = new List<CssValue>();
        var current = new List<CssToken>();
        foreach (var component in values)
        {
            if (component is CssFunction function && function.Name.Equals("generic", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var part in function.Values)
                {
                    if (part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } })
                    {
                        result.Add(new CssKeyword($"generic({name.ToLowerInvariant()})"));
                        break;
                    }
                }

                continue;
            }

            if (component is not CssTokenValue token)
            {
                continue;
            }

            switch (token.Token.Type)
            {
                case CssTokenType.Whitespace:
                    current.Add(token.Token);
                    break;
                case CssTokenType.Comma:
                    EmitEntry(current, result);
                    current.Clear();
                    break;
                default:
                    current.Add(token.Token);
                    break;
            }
        }
        EmitEntry(current, result);
        return result;
    }

    private static void EmitEntry(List<CssToken> tokens, List<CssValue> result)
    {
        // Trim surrounding whitespace.
        var start = 0;
        var end = tokens.Count;
        while (start < end && tokens[start].Type == CssTokenType.Whitespace)
        {
            start++;
        }

        while (end > start && tokens[end - 1].Type == CssTokenType.Whitespace)
        {
            end--;
        }

        if (start == end)
        {
            return;
        }

        // A quoted family name is a single CssString token. Anything else is
        // a sequence of idents (possibly separated by whitespace) that we
        // join with a single space — per CSS Fonts 3 §3.1, an unquoted
        // family name is a sequence of identifiers joined by whitespace.
        if (end - start == 1 && tokens[start].Type == CssTokenType.String)
        {
            result.Add(new CssString(tokens[start].Value));
            return;
        }

        var parts = new List<string>();
        for (var i = start; i < end; i++)
        {
            var tok = tokens[i];
            if (tok.Type == CssTokenType.Ident)
            {
                parts.Add(tok.Value);
            }
        }
        if (parts.Count == 0)
        {
            return;
        }

        // Generic family keywords ("serif", "sans-serif", "monospace",
        // "cursive", "fantasy", "system-ui", ...) are case-insensitive and
        // we normalise them so callers can match exactly. Quoted strings
        // bypass this — they're real family names.
        var joined = string.Join(' ', parts);
        var lower = joined.ToLowerInvariant();
        if (IsGenericFamilyKeyword(lower))
        {
            result.Add(new CssKeyword(lower));
        }
        else
        {
            result.Add(new CssKeyword(joined));
        }
    }

    /// <summary>The specified value of <c>font-family</c> in
    /// <paramref name="text"/> with each family name in its serialized form,
    /// or null for a substitution function or no family name.</summary>
    public static string? SerializeSpecified(string text)
    {
        var components = new CssParser(text).ParseComponentValueList();
        foreach (var component in components)
        {
            if (component is not CssTokenValue
                && !(component is CssFunction function && function.Name.Equals("generic", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }

        var families = Parse(components);
        return families.Count == 0 ? null : string.Join(", ", families.Select(SerializeFamily));
    }

    /// <summary>The serialization of a <c>font-family</c> value: its family
    /// names, separated by a comma and a space.</summary>
    public static string Serialize(CssValue value) => value switch
    {
        CssValueList list => string.Join(", ", list.Values.Select(SerializeFamily)),
        _ => SerializeFamily(value),
    };

    // CSS Fonts 4 §2.1: a family name that is a sequence of identifiers
    // serializes without quotes. A name that a keyword would read differently,
    // or that is no identifier sequence, serializes as a string.
    private static string SerializeFamily(CssValue family) => family switch
    {
        CssString { Value: var name } => IsIdentifierSequence(name) && !IsReservedFamilyName(name)
            ? name
            : Selectors.SelectorSerializer.SerializeString(name),
        _ => Cascade.ComputedStyle.ToCssText(family),
    };

    private static bool IsIdentifierSequence(string name)
    {
        foreach (var part in name.AsSpan().Split(' '))
        {
            var word = name[part];
            if (word.Length == 0 || !string.Equals(Selectors.SelectorSerializer.SerializeIdent(word), word, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReservedFamilyName(string name)
    {
        var lower = name.ToLowerInvariant();
        return IsGenericFamilyKeyword(lower)
            || lower is "initial" or "inherit" or "unset" or "revert" or "revert-layer" or "revert-rule" or "default";
    }

    internal static bool IsGenericFamilyKeyword(string name) => name switch
    {
        "serif" or "sans-serif" or "monospace" or "cursive" or "fantasy"
            or "system-ui" or "ui-sans-serif" or "ui-serif" or "ui-monospace"
            or "ui-rounded" or "math" or "emoji" or "fangsong" => true,
        _ => false,
    };
}
