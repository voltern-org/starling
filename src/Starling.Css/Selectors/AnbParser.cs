// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Tokenizer;
using Starling.Dom;

namespace Starling.Css.Selectors;

/// <summary>
/// Parses the An+B microsyntax (CSS Syntax 3 §9) from a raw token stream.
/// Whitespace is significant. For example <c>+n</c> is valid but <c>+ n</c> is
/// a parse error. Returns null on a parse error.
/// </summary>
public static class AnbParser
{
    /// <summary>Parse An+B from raw text, such as the contents of <c>:nth-child(...)</c>.</summary>
    public static NthPattern? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Parse(CssTokenizer.Tokenize(text));
    }

    public static NthPattern? Parse(IReadOnlyList<CssToken> rawTokens)
    {
        ArgumentNullException.ThrowIfNull(rawTokens);
        var p = new Cursor(rawTokens);
        p.SkipWhitespace();
        var result = ParseAnb(ref p);
        p.SkipWhitespace();
        return p.AtEnd ? result : null;
    }

    private static NthPattern? ParseAnb(ref Cursor p)
    {
        var t = p.Current;
        p.Advance();
        if (t.IsInteger)
        {
            if (t.Type == CssTokenType.Number)
            {
                return new NthPattern(0, int.CreateSaturating(t.Number));
            }
            if (t.Type == CssTokenType.Dimension)
            {
                return ParseUnit(ref p, t.Unit, int.CreateSaturating(t.Number));
            }
        }

        // A delimiter + must be immediately followed by a positive n-ident.
        if (t.Type == CssTokenType.Delim && t.Delimiter == '+' && p.Current.Type == CssTokenType.Ident)
        {
            var unit = p.Current.Value;
            p.Advance();
            return ParseUnit(ref p, unit, 1);
        }
        if (t.Type != CssTokenType.Ident)
        {
            return null;
        }
        var value = t.Value.AsSpan();
        if (Ascii.EqualsIgnoreCase(value, "odd"))
        {
            return new NthPattern(2, 1);
        }
        if (Ascii.EqualsIgnoreCase(value, "even"))
        {
            return new NthPattern(2, 0);
        }
        return value is ['-', ..] ? ParseUnit(ref p, value[1..], -1) : ParseUnit(ref p, value, 1);
    }

    private static NthPattern? ParseUnit(ref Cursor p, ReadOnlySpan<char> unit, int a)
    {
        if (unit.IsEmpty || unit[0] is not ('n' or 'N'))
        {
            return null;
        }

        if (unit.Length > 1)
        {
            // A token such as 2n-3 includes the offset in the dimension unit.
            if (unit[1] != '-')
            {
                return null;
            }
            if (unit.Length == 2)
            {
                return ParseOffset(ref p, a, -1);
            }
            var magnitude = SelectorInteger.ParseDigits(unit[2..]);
            return magnitude < 0 ? null : new NthPattern(a, (int)-magnitude);
        }

        p.SkipWhitespace();
        if (p.AtEnd)
        {
            return new NthPattern(a, 0);
        }
        var t = p.Current;
        p.Advance();
        if (t.Type == CssTokenType.Number && t.IsInteger && t.HasSign)
        {
            return new NthPattern(a, int.CreateSaturating(t.Number));
        }
        return t.Type == CssTokenType.Delim && t.Delimiter is '+' or '-'
            ? ParseOffset(ref p, a, t.Delimiter == '-' ? -1 : 1)
            : null;
    }

    private static NthPattern? ParseOffset(ref Cursor p, int a, int sign)
    {
        p.SkipWhitespace();
        var t = p.Current;
        if (t.Type != CssTokenType.Number || !t.IsInteger || t.HasSign)
        {
            return null;
        }

        // Apply the sign before clamping so -2147483648 remains representable.
        p.Advance();
        return new NthPattern(a, int.CreateSaturating(sign * t.Number));
    }

    private struct Cursor(IReadOnlyList<CssToken> tokens)
    {
        private int _pos;

        public readonly bool AtEnd => _pos >= tokens.Count
            || (_pos == tokens.Count - 1 && tokens[_pos].Type == CssTokenType.Eof);

        public readonly CssToken Current => _pos < tokens.Count ? tokens[_pos] : new CssToken(CssTokenType.Eof);

        public void Advance() => _pos++;

        public void SkipWhitespace()
        {
            while (_pos < tokens.Count && tokens[_pos].Type == CssTokenType.Whitespace)
            {
                _pos++;
            }
        }
    }
}
