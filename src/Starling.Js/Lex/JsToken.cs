namespace Starling.Js.Lex;

/// <summary>
/// A lexer token. Source-backed tokens carry an offset and length into the
/// original source, so raw text is only allocated when <see cref="Lexeme"/> or
/// another text helper is used.
/// </summary>
public readonly struct JsToken
{
    // The parser copies tokens on every advance and lookahead, so the layout is
    // kept small: one text memory (the whole source, or decoded text at offset
    // 0), a byte kind, and flags packed into one byte. Literal value ranges are
    // derived from the token text instead of stored.
    private readonly ReadOnlyMemory<char> _text;
    private readonly object? _value;
    private readonly int _offset;
    private readonly int _length;
    private readonly byte _kind;
    private readonly JsTokenValueKind _valueKind;
    private readonly TokenFlags _flags;

    public JsToken(
        JsTokenKind kind,
        ReadOnlyMemory<char> lexeme,
        JsPosition start,
        JsPosition end,
        object? value = null)
        : this(kind, lexeme, offset: 0, lexeme.Length, start, end, value, JsTokenValueKind.Direct, TokenFlags.None)
    {
    }

    public JsToken(
        JsTokenKind kind,
        string lexeme,
        JsPosition start,
        JsPosition end,
        object? value = null)
        : this(kind, lexeme.AsMemory(), start, end, value)
    {
    }

    private JsToken(
        JsTokenKind kind,
        ReadOnlyMemory<char> text,
        int offset,
        int length,
        JsPosition start,
        JsPosition end,
        object? value,
        JsTokenValueKind valueKind,
        TokenFlags flags)
    {
        _kind = (byte)kind;
        _text = text;
        _offset = offset;
        _length = length;
        Start = start;
        End = end;
        _value = value;
        _valueKind = valueKind;
        _flags = flags;
    }

    public JsTokenKind Kind => (JsTokenKind)_kind;

    /// <summary>The raw token text, or the decoded identifier text for escaped identifiers.</summary>
    public string Lexeme => TextSlice(_offset, _length);

    /// <summary>The same text as <see cref="Lexeme"/>, exposed as a span to avoid allocation.</summary>
    public ReadOnlySpan<char> LexemeSpan => TextSpan(_offset, _length);

    /// <summary>Source offset of a source-backed token; 0 for decoded text.</summary>
    public int Offset => _offset;

    public int Length => _length;

    public JsPosition Start { get; }

    public JsPosition End { get; }

    public object? Value => _valueKind switch
    {
        JsTokenValueKind.StringLiteralNoEscapes => TextSlice(_offset + 1, _length - 2),
        JsTokenValueKind.BigIntDigits => BigIntDigits,
        JsTokenValueKind.RegExpLiteral => RegExpPatternAndFlags(),
        _ => _value,
    };

    /// <summary>The <see cref="Value"/> of a string literal as a span, without allocating when
    /// the literal has no escapes. Empty for a token that has no string value.</summary>
    public ReadOnlySpan<char> StringValueSpan => _valueKind == JsTokenValueKind.StringLiteralNoEscapes
        ? TextSpan(_offset + 1, _length - 2)
        : (_value as string).AsSpan();

    /// <summary>True if this token was preceded by a line terminator in the
    /// source — needed by the parser's automatic-semicolon-insertion rules.</summary>
    public bool PrecededByLineTerminator => (_flags & TokenFlags.PrecededByLineTerminator) != 0;

    /// <summary>True when this token uses a legacy syntactic form that is a
    /// strict-mode SyntaxError (ES §12.9.3 / B.1.2).</summary>
    public bool LegacyOctal => (_flags & TokenFlags.LegacyOctal) != 0;

    /// <summary>True when an identifier / keyword token contained at least one
    /// <c>\u</c> Unicode escape in its source (§12.7.2).</summary>
    public bool ContainsEscape => (_flags & TokenFlags.ContainsEscape) != 0;

    /// <summary>True when a template segment token contained a syntactically
    /// invalid escape sequence (§12.9.6 NotEscapeSequence).</summary>
    public bool InvalidEscape => (_flags & TokenFlags.InvalidEscape) != 0;

    /// <summary>The digits of a BigInt literal, without the radix prefix, the
    /// <c>n</c> suffix, or numeric separators.</summary>
    public string BigIntDigits
    {
        get
        {
            var digits = BigIntDigitSpan;
            int count = digits.Count('_');
            return count == 0 ? digits.ToString() : string.Create(digits.Length - count, digits,
                static (destination, source) => CopyDigits(source, destination));
        }
    }

    internal ReadOnlySpan<char> BigIntDigitSpan
    {
        get
        {
            var text = LexemeSpan;
            if (text.IsEmpty)
            {
                return default;
            }

            int prefix = text.Length > 2 && text[0] == '0' && (text[1] | 0x20) is 'x' or 'o' or 'b' ? 2 : 0;
            return text[prefix..^1];
        }
    }

    public (string Pattern, string Flags) RegExpPatternAndFlags()
    {
        var text = LexemeSpan;
        if (text.IsEmpty)
        {
            return (string.Empty, string.Empty);
        }

        // Flags are IdentifierParts, so the last slash closes the pattern.
        var close = text.LastIndexOf('/');
        return (text[1..close].ToString(), text[(close + 1)..].ToString());
    }

    public bool TextEquals(string text) => LexemeSpan.SequenceEqual(text.AsSpan());

    public override string ToString() => $"{Kind} \"{Lexeme}\" at {Start}";

    internal static JsToken FromSource(
        JsTokenKind kind,
        ReadOnlyMemory<char> source,
        int offset,
        int length,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator,
        object? value = null,
        bool legacyOctal = false,
        bool containsEscape = false,
        bool invalidEscape = false)
        => new(kind, source, offset, length, start, end, value, JsTokenValueKind.Direct,
            Flags(precededByLineTerminator, legacyOctal, containsEscape, invalidEscape));

    internal static JsToken FromDecodedText(
        JsTokenKind kind,
        ReadOnlyMemory<char> text,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator,
        object? value = null,
        bool legacyOctal = false,
        bool containsEscape = false,
        bool invalidEscape = false)
        => new(kind, text, offset: 0, text.Length, start, end, value, JsTokenValueKind.Direct,
            Flags(precededByLineTerminator, legacyOctal, containsEscape, invalidEscape));

    internal static JsToken FromDecodedText(
        JsTokenKind kind,
        string text,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator,
        object? value = null,
        bool legacyOctal = false,
        bool containsEscape = false,
        bool invalidEscape = false)
        => FromDecodedText(kind, text.AsMemory(), start, end, precededByLineTerminator,
            value, legacyOctal, containsEscape, invalidEscape);

    /// <summary>A quoted string without escapes; its value is the text between the quotes.</summary>
    internal static JsToken StringLiteralNoEscapes(
        ReadOnlyMemory<char> source,
        int offset,
        int length,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator)
        => new(JsTokenKind.StringLiteral, source, offset, length, start, end,
            value: null, JsTokenValueKind.StringLiteralNoEscapes, Flags(precededByLineTerminator, false, false, false));

    internal static JsToken BigIntLiteral(
        ReadOnlyMemory<char> source,
        int offset,
        int length,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator)
        => new(JsTokenKind.BigIntLiteral, source, offset, length, start, end,
            value: null, JsTokenValueKind.BigIntDigits, Flags(precededByLineTerminator, false, false, false));

    internal static JsToken RegExpLiteral(
        ReadOnlyMemory<char> source,
        int offset,
        int length,
        JsPosition start,
        JsPosition end,
        bool precededByLineTerminator)
        => new(JsTokenKind.RegExpLiteral, source, offset, length, start, end,
            value: null, JsTokenValueKind.RegExpLiteral, Flags(precededByLineTerminator, false, false, false));

    private static TokenFlags Flags(bool precededByLineTerminator, bool legacyOctal, bool containsEscape, bool invalidEscape)
        => (precededByLineTerminator ? TokenFlags.PrecededByLineTerminator : 0)
            | (legacyOctal ? TokenFlags.LegacyOctal : 0)
            | (containsEscape ? TokenFlags.ContainsEscape : 0)
            | (invalidEscape ? TokenFlags.InvalidEscape : 0);

    private ReadOnlySpan<char> TextSpan(int offset, int length)
        => _text.IsEmpty ? ReadOnlySpan<char>.Empty : _text.Span.Slice(offset, length);

    private string TextSlice(int offset, int length)
        => _text.IsEmpty ? string.Empty : _text.Span.Slice(offset, length).ToString();

    internal static int CopyDigits(ReadOnlySpan<char> source, Span<char> destination)
    {
        var count = 0;
        foreach (var ch in source)
        {
            if (ch != '_')
            {
                destination[count++] = ch;
            }
        }
        return count;
    }

    private enum JsTokenValueKind : byte
    {
        Direct,
        StringLiteralNoEscapes,
        BigIntDigits,
        RegExpLiteral,
    }

    [Flags]
    private enum TokenFlags : byte
    {
        None = 0,
        PrecededByLineTerminator = 1,
        LegacyOctal = 2,
        ContainsEscape = 4,
        InvalidEscape = 8,
    }
}
