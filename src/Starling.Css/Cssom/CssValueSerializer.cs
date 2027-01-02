using System.Globalization;
using System.Numerics;
using System.Text;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Cssom;

/// <summary>
/// Re-serializes a CSS declaration value to its canonical form for the CSSOM
/// <c>setProperty</c>/<c>getPropertyValue</c> round-trip (CSS Syntax 3 §8 token
/// serialization, e.g. <c>1.0</c>→<c>1</c>, <c>.1</c>→<c>0.1</c>,
/// <c>1.0px</c>→<c>1px</c>). Returns null when the value is not a well-formed
/// component-value sequence (e.g. a trailing decimal point as in <c>1.</c> or
/// <c>1.px</c>), in which case <c>setProperty</c> leaves the property untouched.
/// </summary>
public static class CssValueSerializer
{
    /// <summary>
    /// The specified-value serialization of a declaration of
    /// <paramref name="property"/>, or null when the value is not a well-formed
    /// component-value sequence. A color written in a legacy form (hex,
    /// <c>rgb()</c>, <c>rgba()</c>, <c>hsl()</c>, <c>hsla()</c>, <c>hwb()</c>)
    /// serializes as <c>rgb()</c> or <c>rgba()</c>, and a Lab-family or
    /// <c>color()</c> color in its own canonical form (CSS Color 4 §15.1).
    /// Named colors, keywords and <c>color-mix()</c> keep their written form.
    /// </summary>
    public static string? CanonicalizeDeclaration(string property, string value)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
        var canonical = Canonicalize(value);
        if (property == "color-scheme" && canonical is not null)
        {
            var components = new Parser.CssParser(value).ParseComponentValueList();
            return Values.CssValueParser.ContainsSubstitutionFunction(components) ? value.Trim()
                : ColorFunctionSerializer.Scheme(Values.CssValueParser.ParseComponents(components, namedIdentifiers: true));
        }
        if (canonical is not null && property is "background-image" or "border-image-source" or "list-style-image" or "mask-image"
            && canonical.StartsWith("image(", StringComparison.OrdinalIgnoreCase)
            && canonical.EndsWith(')') && SpecifiedColor(canonical[6..^1]) is { } imageColor)
        {
            return $"image({imageColor})";
        }
        if (canonical is not null && property is "transition-timing-function" or "animation-timing-function")
        {
            return Animations.TimingFunction.SpecifiedText(canonical);
        }
        if (canonical == "0" && (property is "x" or "y" or "cx" or "cy" or "r" or "rx" or "ry" or "fit-tolerance"
            or "letter-spacing" or "word-spacing"
            or "inset-inline-start" or "inset-inline-end" or "inset-block-start" or "inset-block-end"
            or "margin-block-start" or "margin-block-end" or "margin-inline-start" or "margin-inline-end"
            or "padding-block-start" or "padding-block-end" or "padding-inline-start" or "padding-inline-end"
            or "border-block-start-width" or "border-block-end-width"
            or "border-inline-start-width" or "border-inline-end-width"
            or "width" or "height" or "min-width" or "min-height" or "max-width" or "max-height"
            or "inline-size" or "block-size" or "min-inline-size" or "min-block-size"
            or "max-inline-size" or "max-block-size"
            or "contain-intrinsic-width" or "contain-intrinsic-height"
            or "contain-intrinsic-inline-size" or "contain-intrinsic-block-size"
            || property.StartsWith("scroll-padding-", StringComparison.Ordinal) || property.StartsWith("scroll-margin-", StringComparison.Ordinal)))
        {
            return "0px";
        }

        if (canonical is not null && property is "overflow" or "overscroll-behavior" or "scroll-snap-align" or "scroll-snap-type")
        {
            var tokens = CssTokenizer.Tokenize(canonical);
            if (tokens is [{ Type: CssTokenType.Ident, Value: var first }, { Type: CssTokenType.Whitespace },
                { Type: CssTokenType.Ident, Value: var second }, { Type: CssTokenType.Eof }]
                && second.Equals(property == "scroll-snap-type" ? "proximity" : first, StringComparison.OrdinalIgnoreCase))
            {
                return first.ToLowerInvariant();
            }
        }

        if (canonical is not null && property is "border-block-start" or "border-block-end"
            or "border-inline-start" or "border-inline-end")
        {
            return CanonicalizeBorderSide(canonical) ?? canonical;
        }

        if (canonical is not null && property is "border-block-color" or "border-inline-color")
        {
            return CanonicalizeColorComponents(canonical);
        }

        if (canonical is null || !Properties.PropertyRegistry.TryGetPropertyId(property, out var id))
        {
            return canonical;
        }

        // CSS Color 4 §17. Only literal percentages turn into numbers.
        if (Values.CssOpacity.AppliesTo(id) && canonical.EndsWith('%')
            && double.TryParse(canonical.AsSpan(0, canonical.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            return SerializeNumber(percent / 100);
        }

        return Properties.PropertyRegistry.IsColorProperty(id) ? SpecifiedColor(value) ?? canonical : canonical;
    }

    // CSS Backgrounds 3 §4.4 and CSS Logical 1 §4: a border side serializes
    // its components in <line-width> || <line-style> || <color> order.
    private static string? CanonicalizeBorderSide(string value)
    {
        var components = new Parser.CssParser(value).ParseComponentValueList();
        if (Values.CssValueParser.ContainsSubstitutionFunction(components))
        {
            return null;
        }

        var parts = new string?[3];
        foreach (var component in components)
        {
            if (component is Parser.CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            var parsed = Values.CssValueParser.ParseComponentValue(component);
            var slot = Properties.PropertyRegistry.IsBorderStyle(parsed) ? 1
                : Properties.PropertyRegistry.IsColorLike(parsed) ? 2 : 0;
            if (parts[slot] is not null)
            {
                return null;
            }

            parts[slot] = slot == 2 ? SpecifiedColor(component) ?? CssomText.Verbatim([component])
                : parsed is Values.CssNumber { Value: 0 } ? "0px" : CssomText.Verbatim([component]);
        }

        return string.Join(' ', parts.Where(static part => part is not null));
    }

    // CSS Color 4 §15.1: each <color> component serializes canonically.
    private static string CanonicalizeColorComponents(string value)
    {
        var components = new Parser.CssParser(value).ParseComponentValueList();
        if (Values.CssValueParser.ContainsSubstitutionFunction(components))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var component in components)
        {
            if (component is Parser.CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(SpecifiedColor(component) ?? CssomText.Verbatim([component]));
        }

        return sb.ToString();
    }

    internal static string TransitionName(Values.CssKeyword name) => name.Name is "none" or "auto" or "match-element"
        ? name.Name : SelectorSerializer.SerializeIdent(name.Ident);

    internal static string ContainerName(Values.CssValue value) => Identifiers(value, dashed: false);

    internal static string AnchorName(Values.CssValue value) => Identifiers(value, dashed: true);

    private static string Identifiers(Values.CssValue value, bool dashed)
    {
        if (value is Values.CssKeyword name)
        {
            return name.Name == "none" || dashed && !name.Name.StartsWith("--", StringComparison.Ordinal)
                || Properties.PropertyRegistry.IsCssWideKeyword(name.Name)
                ? name.Name : SelectorSerializer.SerializeIdent(name.Ident);
        }
        var text = new StringBuilder();
        if (value is Values.CssValueList list)
        {
            foreach (var item in list.Values)
            {
                if (item is Values.CssKeyword keyword && (!dashed || keyword.Ident.StartsWith("--", StringComparison.Ordinal)))
                {
                    if (text.Length != 0)
                    {
                        text.Append(dashed ? ", " : " ");
                    }
                    text.Append(SelectorSerializer.SerializeIdent(keyword.Ident));
                }
            }
        }
        return text.ToString();
    }

    internal static void AppendSquareBlock(StringBuilder builder, IReadOnlyList<Values.CssValue> names, Action<StringBuilder, Values.CssValue> appendValue)
    {
        builder.Append('[');
        for (var i = 0; i < names.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            if (names[i] is Values.CssKeyword keyword)
            {
                builder.Append(SelectorSerializer.SerializeIdent(keyword.Ident));
            }
            else
            {
                appendValue(builder, names[i]);
            }
        }

        builder.Append(']');
    }

    private static string? SpecifiedColor(string value)
    {
        var components = new Parser.CssParser(value).ParseComponentValueList();
        if (Values.CssValueParser.ContainsSubstitutionFunction(components))
        {
            // Pending substitution preserves the authored token stream.
            return value.Trim();
        }
        Parser.CssComponentValue? single = null;
        for (var i = 0; i < components.Count; i++)
        {
            if (components[i] is Parser.CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (single is not null)
            {
                return null;
            }
            single = components[i];
        }

        return SpecifiedColor(single);
    }

    internal static string? SpecifiedColor(Parser.CssComponentValue? single)
    {
        switch (single)
        {
            case Parser.CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
                when Values.SystemColors.TryGet(keyword, out _):
                return keyword.ToLowerInvariant();
            case Parser.CssFunction function when function.Name.Equals("color-mix", StringComparison.OrdinalIgnoreCase)
                && Values.ColorParser.TryParseMix(function.Values, out var mix):
                return ColorFunctionSerializer.Serialize(mix);
            case Parser.CssFunction function when function.Name.ToLowerInvariant() is "color-layers" or "contrast-color"
                && Values.ColorParser.TryParseComposition(function.Name.ToLowerInvariant(), function.Values, out var composition):
                return ColorFunctionSerializer.SerializeComposition(composition, computed: false);
            case Parser.CssFunction function when function.Name.Equals("light-dark", StringComparison.OrdinalIgnoreCase)
                && !Values.CssValueParser.ContainsSubstitutionFunction(function.Values):
                return ColorFunctionSerializer.LightDark(function.Values);
            case Parser.CssFunction function when Values.ColorParser.StartsWithFrom(function.Values)
                && Values.ColorParser.TryParseRelative(function.Name.ToLowerInvariant(), function.Values, out var relative):
                return ColorFunctionSerializer.Serialize(relative);
            case Parser.CssTokenValue { Token: { Type: CssTokenType.Hash, Value: var hex } }
                when Values.ColorParser.TryParseHex(hex, out var hexColor):
                return hexColor.ToString();
            case Parser.CssFunction function when function.Name.ToLowerInvariant() is
                    "rgb" or "rgba" or "hsl" or "hsla" or "hwb" or "lab" or "lch" or "oklab" or "oklch" or "color"
                && !ContainsFrom(function)
                && Values.ColorParser.TryReadAbsolute(function.Name.ToLowerInvariant(), function.Values, out var color):
                return ColorFunctionSerializer.Serialize(color);
            default:
                return null;
        }
    }

    // A relative color keeps its channel expressions.
    private static bool ContainsFrom(Parser.CssFunction function)
        => function.Values.Any(static v => v is Parser.CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
            && ident.Equals("from", StringComparison.OrdinalIgnoreCase));

    /// <summary>Canonicalize a property value, or null if it is invalid. A
    /// semicolon or <c>!</c> outside a block makes the value invalid (CSS
    /// Syntax 3 §5.4.6). A block that the value leaves open ends with the
    /// value (CSS Syntax 3 §5.4.8), so the result closes it.</summary>
    public static string? Canonicalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var tokenizer = new CssTokenizer(value);
        var sb = new StringBuilder(Math.Min(value.Length, 4096));
        var any = false;
        var pendingWhitespace = false;
        var preserveSource = false;
        var depth = 0;

        while (true)
        {
            var t = tokenizer.NextToken();
            switch (t.Type)
            {
                case CssTokenType.Function or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.LeftBrace:
                    preserveSource |= t.Type == CssTokenType.Function &&
                        (t.Value.Equals("ident", StringComparison.OrdinalIgnoreCase)
                         || t.Value.Equals("if", StringComparison.OrdinalIgnoreCase)
                         || t.Value.Equals("inherit", StringComparison.OrdinalIgnoreCase)
                         || t.Value.Equals("random-item", StringComparison.OrdinalIgnoreCase)
                         || t.Value.StartsWith("--", StringComparison.Ordinal));
                    depth++;
                    break;
                case CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace when depth > 0:
                    depth--;
                    break;
            }

            switch (t.Type)
            {
                case CssTokenType.Eof:
                    if (!any)
                    {
                        return null;
                    }

                    // CSS Values 5 §8.8 and §9.2 preserve the <declaration-value>
                    // until computed-value time, including its whitespace.
                    if (preserveSource && depth == 0)
                    {
                        return value.Trim();
                    }
                    if (depth > 0)
                    {
                        AppendOpenBlockEnds(sb, value);
                    }

                    return sb.ToString();
                case CssTokenType.Semicolon when depth == 0:
                case CssTokenType.Delim when depth == 0 && t.Delimiter == '!':
                    return null;
                case CssTokenType.Whitespace:
                    if (any)
                    {
                        pendingWhitespace = true;
                    }

                    continue;
                case CssTokenType.BadString:
                case CssTokenType.BadUrl:
                    return null;
                // A bare '.' delim never appears in a valid value — it is the
                // tell-tale of a malformed number such as "1." or "1.px".
                case CssTokenType.Delim when t.Delimiter == '.':
                    return null;
                case CssTokenType.Comma:
                    // A comma in a CSS value serializes with no space before it and
                    // exactly one space after (e.g. font-family: a, b). Drop any
                    // pending whitespace before the comma, then mark a pending space
                    // so the next token is separated by a single space (and any
                    // literal whitespace right after the comma collapses into it).
                    sb.Append(',');
                    any = true;
                    pendingWhitespace = true;
                    break;
                default:
                    if (pendingWhitespace)
                    {
                        sb.Append(' ');
                        pendingWhitespace = false;
                    }
                    AppendToken(sb, t, custom: false);
                    any = true;
                    break;
            }
        }
    }

    // The end brackets of the blocks that the value leaves open, innermost first.
    private static void AppendOpenBlockEnds(StringBuilder sb, string value)
    {
        var tokenizer = new CssTokenizer(value);
        var ends = new Stack<char>();
        while (true)
        {
            var t = tokenizer.NextToken();
            switch (t.Type)
            {
                case CssTokenType.Eof:
                    while (ends.TryPop(out var end))
                    {
                        sb.Append(end);
                    }

                    return;
                case CssTokenType.Function or CssTokenType.LeftParen:
                    ends.Push(')');
                    break;
                case CssTokenType.LeftSquare:
                    ends.Push(']');
                    break;
                case CssTokenType.LeftBrace:
                    ends.Push('}');
                    break;
                case CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace when ends.Count > 0:
                    ends.Pop();
                    break;
            }
        }
    }

    internal static void AppendToken(StringBuilder sb, in CssToken token, bool custom)
    {
        switch (token.Type)
        {
            case CssTokenType.Number:
            case CssTokenType.Percentage:
            case CssTokenType.Dimension:
                AppendNumber(sb, token.Number);
                if (token.Type == CssTokenType.Percentage)
                {
                    sb.Append('%');
                }
                else if (token.Type == CssTokenType.Dimension)
                {
                    sb.Append(token.Unit);
                }
                break;
            case CssTokenType.Ident when custom:
                sb.Append(SelectorSerializer.SerializeIdent(token.Value));
                break;
            case CssTokenType.String when custom:
                AppendCustomString(sb, token.Value);
                break;
            case CssTokenType.String:
                SelectorSerializer.AppendString(sb, token.Value);
                break;
            case CssTokenType.Url:
                SelectorSerializer.AppendString(sb.Append("url("), token.Value);
                sb.Append(')');
                break;
            case CssTokenType.Hash: sb.Append('#').Append(token.Value); break;
            case CssTokenType.Function: sb.Append(token.Value).Append('('); break;
            case CssTokenType.Delim: sb.Append(token.Delimiter); break;
            case CssTokenType.Whitespace: sb.Append(' '); break;
            case CssTokenType.Colon: sb.Append(':'); break;
            case CssTokenType.Comma: sb.Append(','); break;
            case CssTokenType.Semicolon: sb.Append(';'); break;
            case CssTokenType.LeftParen: sb.Append('('); break;
            case CssTokenType.RightParen: sb.Append(')'); break;
            case CssTokenType.LeftSquare: sb.Append('['); break;
            case CssTokenType.RightSquare: sb.Append(']'); break;
            case CssTokenType.LeftBrace: sb.Append('{'); break;
            case CssTokenType.RightBrace: sb.Append('}'); break;
            case CssTokenType.AtKeyword when custom: sb.Append('@').Append(token.Value); break;
            case CssTokenType.Cdc when custom: sb.Append("-->"); break;
            case CssTokenType.Cdo when custom: sb.Append("<!--"); break;
            default: sb.Append(token.Value); break;
        }
    }

    private static void AppendCustomString(StringBuilder sb, ReadOnlySpan<char> text)
    {
        var quote = text.Contains('"') ? '\'' : '"';
        sb.Append(quote);
        int escape;
        while ((escape = text.IndexOfAny(quote, '\\')) >= 0)
        {
            sb.Append(text[..escape]).Append('\\').Append(text[escape]);
            text = text[(escape + 1)..];
        }
        sb.Append(text).Append(quote);
    }

    private const string DecimalFormat = "0.################";

    private static int FormatNumber(double value, Span<char> buffer)
    {
        if (value == 0)
        {
            buffer[0] = '0';
            return 1;
        }

        // The round-trip format needs at most 24 characters. CSSOM writes
        // exponential values with the decimal format instead.
        value.TryFormat(buffer, out var length, "R", CultureInfo.InvariantCulture);
        if (!buffer[..length].Contains('E'))
        {
            return length;
        }

        // A custom format keeps only 15 significant digits, so a large integer
        // is written from its exact value to parse back to the same number.
        return double.IsInteger(value)
            ? new BigInteger(value).TryFormat(buffer, out length, provider: CultureInfo.InvariantCulture) ? length : 0
            : value.TryFormat(buffer, out length, DecimalFormat, CultureInfo.InvariantCulture) ? length : 0;
    }

    private static string Expanded(double value) => double.IsInteger(value)
        ? new BigInteger(value).ToString(CultureInfo.InvariantCulture)
        : value.ToString(DecimalFormat, CultureInfo.InvariantCulture);

    internal static void AppendNumber(StringBuilder sb, double value)
    {
        Span<char> buffer = stackalloc char[32];
        var length = FormatNumber(value, buffer);
        if (length == 0)
        {
            sb.Append(Expanded(value));
        }
        else
        {
            sb.Append(buffer[..length]);
        }
    }

    /// <summary>Serialize a number per CSS Syntax 3 §8.2 (shortest form, no
    /// trailing zeros, leading 0 for fractions, e.g. 1.0→"1", .1→"0.1").</summary>
    public static string SerializeNumber(double n)
    {
        if (n == 0)
        {
            return "0";
        }

        Span<char> buffer = stackalloc char[32];
        var length = FormatNumber(n, buffer);
        return length == 0 ? Expanded(n) : new string(buffer[..length]);
    }
}
