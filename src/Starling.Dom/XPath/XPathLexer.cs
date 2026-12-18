// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Dom.XPath;

internal enum XPathTokenKind
{
    Unknown = 0,
    LeftParen,
    RightParen,
    LeftBracket,
    RightBracket,
    Dot,
    DotDot,
    At,
    Comma,
    ColonColon,
    NameTest,
    NodeType,
    FunctionName,
    AxisName,
    Literal,
    Number,
    Variable,
    And,
    Or,
    Mod,
    Div,
    Slash,
    DoubleSlash,
    Pipe,
    Plus,
    Minus,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    Multiply,
    End,
}

/// <summary>One XPath 1.0 expression token. <see cref="Prefix"/> and <see cref="Name"/> hold the
/// parts of a QName for name tests, function names and variables. A wildcard name test has
/// <see cref="Name"/> "*". <see cref="Name"/> also holds a literal's text or a node type.</summary>
internal readonly record struct XPathToken(XPathTokenKind Kind, string Name, string? Prefix = null, double Number = 0)
{
    public bool IsOperator => Kind is >= XPathTokenKind.And and <= XPathTokenKind.Multiply;
}

/// <summary>XPath 1.0 §3.7 lexical structure, including its disambiguation rules.</summary>
internal static class XPathLexer
{
    public static List<XPathToken> Tokenize(string text)
    {
        var tokens = new List<XPathToken>();
        int i = 0;
        while (true)
        {
            i = SkipWhitespace(text, i);
            if (i >= text.Length)
            {
                tokens.Add(new XPathToken(XPathTokenKind.End, ""));
                return tokens;
            }

            tokens.Add(Next(text, ref i, tokens.Count == 0 ? null : tokens[^1]));
        }
    }

    private static XPathToken Next(string text, ref int i, XPathToken? previous)
    {
        char c = text[i];
        switch (c)
        {
            case '(':
                i++;
                return new XPathToken(XPathTokenKind.LeftParen, "(");
            case ')':
                i++;
                return new XPathToken(XPathTokenKind.RightParen, ")");
            case '[':
                i++;
                return new XPathToken(XPathTokenKind.LeftBracket, "[");
            case ']':
                i++;
                return new XPathToken(XPathTokenKind.RightBracket, "]");
            case '@':
                i++;
                return new XPathToken(XPathTokenKind.At, "@");
            case ',':
                i++;
                return new XPathToken(XPathTokenKind.Comma, ",");
            case '|':
                i++;
                return new XPathToken(XPathTokenKind.Pipe, "|");
            case '+':
                i++;
                return new XPathToken(XPathTokenKind.Plus, "+");
            case '-':
                i++;
                return new XPathToken(XPathTokenKind.Minus, "-");
            case '=':
                i++;
                return new XPathToken(XPathTokenKind.Equal, "=");
            case '!':
                if (At(text, i + 1, '='))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.NotEqual, "!=");
                }

                throw Invalid(text);
            case '<':
                if (At(text, i + 1, '='))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.LessOrEqual, "<=");
                }

                i++;
                return new XPathToken(XPathTokenKind.Less, "<");
            case '>':
                if (At(text, i + 1, '='))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.GreaterOrEqual, ">=");
                }

                i++;
                return new XPathToken(XPathTokenKind.Greater, ">");
            case '/':
                if (At(text, i + 1, '/'))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.DoubleSlash, "//");
                }

                i++;
                return new XPathToken(XPathTokenKind.Slash, "/");
            case ':':
                if (At(text, i + 1, ':'))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.ColonColon, "::");
                }

                throw Invalid(text);
            case '"' or '\'':
                {
                    int end = text.IndexOf(c, i + 1);
                    if (end < 0)
                    {
                        throw Invalid(text);
                    }

                    var literal = text[(i + 1)..end];
                    i = end + 1;
                    return new XPathToken(XPathTokenKind.Literal, literal);
                }
            case '.':
                if (At(text, i + 1, '.'))
                {
                    i += 2;
                    return new XPathToken(XPathTokenKind.DotDot, "..");
                }

                if (i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))
                {
                    return ReadNumber(text, ref i);
                }

                i++;
                return new XPathToken(XPathTokenKind.Dot, ".");
            case '*':
                i++;
                return OperatorContext(previous)
                    ? new XPathToken(XPathTokenKind.Multiply, "*")
                    : new XPathToken(XPathTokenKind.NameTest, "*");
            case '$':
                {
                    i++;
                    var (variablePrefix, variableName) = ReadQName(text, ref i) ?? throw Invalid(text);
                    return new XPathToken(XPathTokenKind.Variable, variableName, variablePrefix);
                }
        }

        if (char.IsAsciiDigit(c))
        {
            return ReadNumber(text, ref i);
        }

        int start = i;
        var name = ReadNCName(text, ref i) ?? throw Invalid(text);

        // §3.7: after a token that can end an operand, an NCName is an operator name.
        if (OperatorContext(previous))
        {
            i = start + name.Length;
            return name switch
            {
                "and" => new XPathToken(XPathTokenKind.And, name),
                "or" => new XPathToken(XPathTokenKind.Or, name),
                "mod" => new XPathToken(XPathTokenKind.Mod, name),
                "div" => new XPathToken(XPathTokenKind.Div, name),
                _ => throw Invalid(text),
            };
        }

        int afterName = SkipWhitespace(text, i);
        if (At(text, afterName, ':') && At(text, afterName + 1, ':'))
        {
            return new XPathToken(XPathTokenKind.AxisName, name);
        }

        // A QName allows no whitespace around its colon.
        string? prefix = null;
        string local = name;
        if (At(text, i, ':') && !At(text, i + 1, ':'))
        {
            int localStart = i + 1;
            if (At(text, localStart, '*'))
            {
                i = localStart + 1;
                return new XPathToken(XPathTokenKind.NameTest, "*", name);
            }

            int j = localStart;
            local = ReadNCName(text, ref j) ?? throw Invalid(text);
            prefix = name;
            i = j;
            afterName = SkipWhitespace(text, i);
        }

        if (At(text, afterName, '('))
        {
            if (prefix is null && name is "comment" or "text" or "processing-instruction" or "node")
            {
                return new XPathToken(XPathTokenKind.NodeType, name);
            }

            return new XPathToken(XPathTokenKind.FunctionName, local, prefix);
        }

        return new XPathToken(XPathTokenKind.NameTest, local, prefix);
    }

    // §3.7: "If there is a preceding token and the preceding token is not one of @, ::, (, [, , or
    // an Operator, then a * must be recognized as a MultiplyOperator and an NCName must be
    // recognized as an OperatorName."
    private static bool OperatorContext(XPathToken? previous) =>
        previous is { } token
        && token.Kind is not (XPathTokenKind.At or XPathTokenKind.ColonColon or XPathTokenKind.LeftParen
            or XPathTokenKind.LeftBracket or XPathTokenKind.Comma)
        && !token.IsOperator;

    private static XPathToken ReadNumber(string text, ref int i)
    {
        int start = i;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            i++;
        }

        if (At(text, i, '.'))
        {
            i++;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }
        }

        var digits = text.AsSpan(start, i - start);
        return new XPathToken(XPathTokenKind.Number, digits.ToString(), null, double.Parse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
    }

    private static (string? Prefix, string Local)? ReadQName(string text, ref int i)
    {
        if (ReadNCName(text, ref i) is not { } first)
        {
            return null;
        }

        if (At(text, i, ':') && !At(text, i + 1, ':'))
        {
            int j = i + 1;
            if (ReadNCName(text, ref j) is { } local)
            {
                i = j;
                return (first, local);
            }

            return null;
        }

        return (null, first);
    }

    internal static string? ReadNCName(string text, ref int i)
    {
        int start = i;
        if (i >= text.Length || !IsNameStart(text, i, out int width))
        {
            return null;
        }

        i += width;
        while (i < text.Length && IsNameChar(text, i, out width))
        {
            i += width;
        }

        return text[start..i];
    }

    // XML 1.0 (Fifth Edition) NameStartChar and NameChar, without ':'.
    internal static bool IsNameStart(string text, int i, out int width)
    {
        width = 1;
        char c = text[i];
        if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
        {
            width = 2;
            int code = char.ConvertToUtf32(c, text[i + 1]);
            return code is >= 0x10000 and <= 0xEFFFF;
        }

        return c is (>= 'A' and <= 'Z') or '_' or (>= 'a' and <= 'z')
            or (>= 'À' and <= 'Ö') or (>= 'Ø' and <= 'ö') or (>= 'ø' and <= '˿')
            or (>= 'Ͱ' and <= 'ͽ') or (>= 'Ϳ' and <= '῿') or (>= '‌' and <= '‍')
            or (>= '⁰' and <= '↏') or (>= 'Ⰰ' and <= '⿯') or (>= '、' and <= '퟿')
            or (>= '豈' and <= '﷏') or (>= 'ﷰ' and <= '�');
    }

    internal static bool IsNameChar(string text, int i, out int width)
    {
        if (IsNameStart(text, i, out width))
        {
            return true;
        }

        char c = text[i];
        return c is '-' or '.' or (>= '0' and <= '9') or '·' or (>= '̀' and <= 'ͯ') or (>= '‿' and <= '⁀');
    }

    internal static bool IsWhitespace(char c) => c is ' ' or '\t' or '\r' or '\n';

    private static int SkipWhitespace(string text, int i)
    {
        while (i < text.Length && IsWhitespace(text[i]))
        {
            i++;
        }

        return i;
    }

    private static bool At(string text, int i, char c) => i < text.Length && text[i] == c;

    internal static DomException Invalid(string text) =>
        DomException.Create("SyntaxError", $"The string '{text}' is not a valid XPath expression.");
}
