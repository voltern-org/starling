// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Dom.XPath;

namespace Starling.Dom;

/// <summary>The rules for parsing pseudo-attributes from a string.
/// <a href="https://www.w3.org/TR/xml-stylesheet/#dt-parsing">Associating
/// Style Sheets with XML documents 1.0 (Second Edition) §3</a></summary>
internal static class PseudoAttributes
{
    /// <summary>Adds each pseudo-attribute of <paramref name="text"/> to
    /// <paramref name="attributes"/>. Returns false when the parsing result is
    /// an error; the map then holds a partial result.</summary>
    internal static bool TryParse(string text, OrderedDictionary<string, string> attributes)
    {
        var i = 0;
        while (true)
        {
            var afterPrevious = i;
            i = SkipWhitespace(text, i);
            if (i == text.Length)
            {
                return true;
            }

            // The PseudoAtts production requires S between two pseudo-attributes.
            if (i == afterPrevious && attributes.Count > 0)
            {
                return false;
            }

            var nameEnd = NameEnd(text, i);
            if (nameEnd == i)
            {
                return false;
            }

            var name = text[i..nameEnd];
            i = SkipWhitespace(text, nameEnd);
            if (i == text.Length || text[i] != '=')
            {
                return false;
            }

            i = SkipWhitespace(text, i + 1);
            if (i == text.Length || text[i] is not ('"' or '\''))
            {
                return false;
            }

            if (!TryReadValue(text, ref i, out var value) || !attributes.TryAdd(name, value))
            {
                return false;
            }
        }
    }

    /// <summary>True when <paramref name="text"/> matches the Name production
    /// of XML 1.0 (Fifth Edition).</summary>
    internal static bool IsName(string text) => text.Length > 0 && NameEnd(text, 0) == text.Length;

    private static int NameEnd(string text, int start)
    {
        if (start == text.Length || !IsNameStart(text, start, out var width))
        {
            return start;
        }

        var i = start + width;
        while (i < text.Length && IsNameChar(text, i, out width))
        {
            i += width;
        }

        return i;
    }

    // XPathLexer holds the NCName classes, which leave out ':'.
    private static bool IsNameStart(string text, int i, out int width)
    {
        if (text[i] == ':')
        {
            width = 1;
            return true;
        }

        return XPathLexer.IsNameStart(text, i, out width);
    }

    private static bool IsNameChar(string text, int i, out int width)
    {
        if (text[i] == ':')
        {
            width = 1;
            return true;
        }

        return XPathLexer.IsNameChar(text, i, out width);
    }

    private static int SkipWhitespace(string text, int i)
    {
        while (i < text.Length && text[i] is ' ' or '\t' or '\r' or '\n')
        {
            i++;
        }

        return i;
    }

    // Reads PseudoAttValue from its opening quote and leaves i after the closing quote.
    private static bool TryReadValue(string text, ref int i, out string value)
    {
        var quote = text[i];
        var result = new StringBuilder();
        for (i++; i < text.Length; i++)
        {
            var c = text[i];
            if (c == quote)
            {
                i++;
                value = result.ToString();
                return true;
            }

            if (c == '<')
            {
                break;
            }

            if (c != '&')
            {
                result.Append(c);
                continue;
            }

            var end = text.IndexOf(';', i);
            if (end < 0 || !TryAppendReference(text.AsSpan(i + 1, end - i - 1), result))
            {
                break;
            }

            i = end;
        }

        value = "";
        return false;
    }

    // The text between '&' and ';' of a CharRef or PredefEntityRef.
    private static bool TryAppendReference(ReadOnlySpan<char> reference, StringBuilder result)
    {
        switch (reference)
        {
            case "amp": result.Append('&'); return true;
            case "lt": result.Append('<'); return true;
            case "gt": result.Append('>'); return true;
            case "quot": result.Append('"'); return true;
            case "apos": result.Append('\''); return true;
        }

        if (reference.Length < 2 || reference[0] != '#')
        {
            return false;
        }

        var hex = reference[1] == 'x';
        var digits = reference[(hex ? 2 : 1)..];
        if (digits.IsEmpty || digits.ContainsAnyExcept(hex ? "0123456789abcdefABCDEF" : "0123456789")
            || !uint.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            || !IsXmlChar(code))
        {
            return false;
        }

        result.Append(new Rune(code).ToString());
        return true;
    }

    // XML 1.0 (Fifth Edition) production Char.
    private static bool IsXmlChar(uint code) =>
        code is 0x9 or 0xA or 0xD or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or (>= 0x10000 and <= 0x10FFFF);
}
