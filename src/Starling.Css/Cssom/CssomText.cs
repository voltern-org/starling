// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Cssom;

/// <summary>Text forms of parsed component values for CSSOM serialization.</summary>
internal static class CssomText
{
    /// <summary>The component values with white space collapsed to single
    /// spaces. At-rule preludes drop their top-level white space, so a space
    /// separates adjacent top-level values, and a comma is followed by one.</summary>
    public static string Prelude(IReadOnlyList<CssComponentValue> values, bool containerQuery = false, bool supportsCondition = false)
    {
        var sb = new StringBuilder();
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (value is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                sb.Append(',');
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            Append(sb, value, containerQuery, supportsCondition);
        }

        return Collapse(sb.ToString());
    }

    /// <summary>The component values as written, with each run of white space
    /// collapsed to one space and the ends trimmed.</summary>
    public static string Verbatim(IReadOnlyList<CssComponentValue> values)
    {
        var sb = new StringBuilder();
        foreach (var value in values)
        {
            Append(sb, value);
        }

        return Collapse(sb.ToString());
    }

    private static void Append(StringBuilder sb, CssComponentValue value, bool containerQuery = false, bool supportsCondition = false)
    {
        switch (value)
        {
            case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                break;
            case CssTokenValue { Token: var token }:
                sb.Append(Token(token));
                break;
            case CssFunction function:
                var name = containerQuery && function.Name.Equals("style", StringComparison.OrdinalIgnoreCase)
                    ? "style"
                    : function.Name;
                sb.Append(SelectorSerializer.SerializeIdent(name)).Append('(');
                if (supportsCondition && name.Equals("at-rule", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(Verbatim(function.Values)).Append(')');
                    break;
                }
                foreach (var inner in function.Values)
                {
                    Append(sb, inner);
                }

                sb.Append(')');
                break;
            case CssSimpleBlock block:
                var (open, close) = block.StartToken switch
                {
                    CssTokenType.LeftSquare => ('[', ']'),
                    CssTokenType.LeftBrace => ('{', '}'),
                    _ => ('(', ')'),
                };
                sb.Append(open);
                foreach (var inner in block.Values)
                {
                    Append(sb, inner, containerQuery && open == '(', supportsCondition && open == '(');
                }

                sb.Append(close);
                break;
        }
    }

    public static string Token(CssToken token) => token.Type switch
    {
        CssTokenType.Ident => SelectorSerializer.SerializeIdent(token.Value),
        CssTokenType.AtKeyword => "@" + SelectorSerializer.SerializeIdent(token.Value),
        CssTokenType.Hash => "#" + (token.HashIsId ? SelectorSerializer.SerializeIdent(token.Value) : token.Value),
        CssTokenType.String => SelectorSerializer.SerializeString(token.Value),
        CssTokenType.Url => "url(" + SelectorSerializer.SerializeString(token.Value) + ")",
        CssTokenType.Delim => token.Delimiter.ToString(),
        CssTokenType.Number => CssValueSerializer.SerializeNumber(token.Number),
        CssTokenType.Percentage => CssValueSerializer.SerializeNumber(token.Number) + "%",
        CssTokenType.Dimension => CssValueSerializer.SerializeNumber(token.Number) + token.Unit,
        CssTokenType.Whitespace => " ",
        CssTokenType.Colon => ":",
        CssTokenType.Semicolon => ";",
        CssTokenType.Comma => ",",
        CssTokenType.Cdo => "<!--",
        CssTokenType.Cdc => "-->",
        _ => token.Value,
    };

    /// <summary>The text of a rule block in CSSOM form: each child on its own
    /// line, indented by two spaces.</summary>
    public static string Block(string head, IEnumerable<string> children)
    {
        var sb = new StringBuilder(head).Append(" {");
        foreach (var child in children)
        {
            sb.Append("\n  ").Append(child);
        }

        return sb.Append("\n}").ToString();
    }

    /// <summary>A name as an identifier, or as a string when it cannot be one
    /// (CSS Animations 1 §5.2 keyframes name serialization).</summary>
    public static string IdentOrString(string name, Func<string, bool> needsString) =>
        needsString(name) ? SelectorSerializer.SerializeString(name) : SelectorSerializer.SerializeIdent(name);

    // White space tokens append as single spaces, so only the ends remain.
    private static string Collapse(string text) => text.Trim(' ');
}
