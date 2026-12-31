using System.Collections.Frozen;
using Starling.Css.Cascade;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;

namespace Starling.Css.FontFace;

/// <summary>
/// Extracts <see cref="FontFaceRule"/> values from parsed stylesheets. The
/// CSS parser already recognises <c>@font-face</c> as an at-rule with a
/// declaration list (see <see cref="Parser.CssParser"/>); this turns those
/// declarations into a strongly-typed font-face description that the engine
/// can hand to the font-face fetcher.
/// </summary>
/// <remarks>
/// Fail-soft: a rule missing the required <c>font-family</c> or <c>src</c>
/// descriptors is skipped silently (per CSS Fonts 3 §4.1, such a rule must
/// not be applied). The rule keeps <c>font-weight</c>, <c>font-stretch</c>,
/// <c>font-style</c>, <c>unicode-range</c>, <c>font-display</c> and the
/// OpenType and metric settings. An invalid descriptor leaves the earlier value. Other
/// descriptors are ignored.
/// </remarks>
public static class FontFaceParser
{
    /// <summary>
    /// The <c>@font-face</c> rules of <paramref name="sheet"/> in order,
    /// including those inside <c>@media</c> and <c>@supports</c> rules whose
    /// condition holds for <paramref name="media"/>, and inside <c>@layer</c>
    /// blocks and element-dependent groups.
    /// </summary>
    public static IEnumerable<FontFaceRule> ParseAll(StyleSheet sheet, MediaContext media)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(media);

        // An explicit stack: a sheet controls how deeply its rules nest.
        var stack = new Stack<IEnumerator<CssRule>>();
        stack.Push(sheet.Rules.GetEnumerator());
        while (stack.Count > 0)
        {
            var rules = stack.Peek();
            if (!rules.MoveNext())
            {
                stack.Pop().Dispose();
                continue;
            }

            if (rules.Current is not AtRule atRule)
            {
                continue;
            }

            if (string.Equals(atRule.Name, "font-face", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParse(atRule, out var fontFace))
                {
                    yield return fontFace!;
                }
            }
            else if (AppliesFontFaces(atRule, media))
            {
                stack.Push(atRule.Rules.GetEnumerator());
            }
        }
    }

    /// <summary>
    /// True when the <c>@font-face</c> rules inside <paramref name="group"/>
    /// define fonts: a <c>@media</c> rule matching <paramref name="media"/>,
    /// a <c>@supports</c> rule whose condition holds, or a <c>@layer</c>
    /// block. A container query or scope also defines its fonts globally.
    /// </summary>
    internal static bool AppliesFontFaces(AtRule group, MediaContext media)
    {
        if (!group.HasBlock)
        {
            return false;
        }

        return group.Name.ToLowerInvariant() switch
        {
            "media" => MediaQueryEvaluator.Evaluate(MediaQueryParser.ParseList(group.Prelude), media),
            "supports" => SupportsEvaluator.Evaluate(group.Prelude),
            "layer" or "container" or "scope" => true,
            _ => false,
        };
    }

    public static bool TryParse(AtRule rule, out FontFaceRule? fontFace)
    {
        ArgumentNullException.ThrowIfNull(rule);
        fontFace = null;
        if (!string.Equals(rule.Name, "font-face", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? family = null;
        List<FontFaceSource> sources = [];
        var weight = string.Empty;
        var stretch = string.Empty;
        var style = string.Empty;
        string? features = null;
        string? variations = null;
        string? language = null;
        double? ascent = null, descent = null, gap = null, adjust = null;
        var display = FontDisplay.Auto;
        UnicodeRangeSet? unicodeRange = null;

        foreach (var decl in rule.Declarations)
        {
            switch (decl.Name.ToLowerInvariant())
            {
                case "font-family":
                    family = ParseFamilyName(decl.Value);
                    break;
                case "src":
                    // A later src replaces an earlier one. A src with no
                    // supported entry is a parse error and leaves it in place.
                    if (ParseSrc(decl.Value) is { Count: > 0 } parsed)
                    {
                        sources = parsed;
                    }

                    break;
                case "font-weight":
                    weight = FontFaceDescriptorParser.Parse(FontFaceDescriptor.Weight, decl.Value) ?? weight;
                    break;
                case "font-stretch":
                case "font-width":
                    stretch = FontFaceDescriptorParser.Parse(FontFaceDescriptor.Stretch, decl.Value) ?? stretch;
                    break;
                case "font-style":
                    style = FontFaceDescriptorParser.Parse(FontFaceDescriptor.Style, decl.Value) ?? style;
                    break;
                case "font-feature-settings":
                    features = FontFaceDescriptorParser.Parse(FontFaceDescriptor.FeatureSettings, decl.Value) ?? features;
                    break;
                case "font-variation-settings":
                    variations = FontFaceDescriptorParser.Parse(FontFaceDescriptor.VariationSettings, decl.Value) ?? variations;
                    break;
                case "ascent-override":
                    ReadMetric(decl, ref ascent);
                    break;
                case "descent-override":
                    ReadMetric(decl, ref descent);
                    break;
                case "line-gap-override":
                    ReadMetric(decl, ref gap);
                    break;
                case "size-adjust":
                    ReadMetric(decl, ref adjust, sizeAdjust: true);
                    break;
                case "font-language-override":
                    var reader = FontValueReader.Over(decl.Value);
                    if (reader.TryKeyword("normal"))
                    {
                        if (reader.AtEnd)
                        {
                            language = null;
                        }
                    }
                    else if (reader.Next() is CssTokenValue { Token: { Type: CssTokenType.String, Value: var tag } }
                        && reader.AtEnd && OpenTypeSettings.Tag(tag, language: true) > 0)
                    {
                        language = tag.TrimEnd(' ');
                    }
                    break;
                case "font-display":
                    if (FontFaceDescriptorParser.Parse(FontFaceDescriptor.Display, decl.Value) is { } displayKeyword)
                    {
                        display = ParseDisplay(displayKeyword);
                    }

                    break;
                case "unicode-range":
                    unicodeRange = ParseUnicodeRange(decl.Value);
                    break;
            }
        }

        if (string.IsNullOrEmpty(family) || sources.Count == 0)
        {
            return false;
        }

        fontFace = new FontFaceRule(family, sources, DeclaredFontFaceTraits.FromDescriptors(weight, stretch, style), unicodeRange)
        {
            Display = display,
            Settings = new FontFaceSettings(features, variations, language, FontFaceMetrics.Create(ascent, descent, gap, adjust)),
        };
        return true;

        static void ReadMetric(CssDeclaration declaration, ref double? result, bool sizeAdjust = false)
        {
            if (!declaration.Important && FontFaceDescriptorParser.TryMetric(FontValueReader.Over(declaration.Value), sizeAdjust, out var metric))
            {
                result = metric;
            }
        }
    }

    /// <summary>The <c>font-display</c> value a serialized descriptor names;
    /// <c>auto</c> for an empty or unknown value.</summary>
    public static FontDisplay ParseDisplay(string serialized) => serialized.ToLowerInvariant() switch
    {
        "block" => FontDisplay.Block,
        "swap" => FontDisplay.Swap,
        "fallback" => FontDisplay.Fallback,
        "optional" => FontDisplay.Optional,
        _ => FontDisplay.Auto,
    };

    private static UnicodeRangeSet? ParseUnicodeRange(IReadOnlyList<CssComponentValue> value)
    {
        // The CSS tokenizer doesn't emit a unicode-range token, so the values
        // arrive as a sequence: an "U" ident, a "+" delim, then a mix of
        // numbers, idents (hex letters), and "?" / "-" delims forming one
        // entry per comma-separated chunk. We walk tokens, reassembling each
        // chunk into the canonical "U+xxxx[-yyyy]" / "U+x?x?" form for
        // TryParseSingleRange to consume.
        var sb = new System.Text.StringBuilder();
        var ranges = new List<(int, int)>();
        void Flush()
        {
            var entry = sb.ToString().Trim();
            sb.Clear();
            if (entry.Length == 0)
            {
                return;
            }

            if (TryParseSingleRange(entry, out var start, out var end))
            {
                ranges.Add((start, end));
            }
        }

        foreach (var v in value)
        {
            if (v is not CssTokenValue token)
            {
                continue;
            }

            switch (token.Token.Type)
            {
                case CssTokenType.Whitespace:
                    // Drop — adjacent tokens in unicode-range never need a
                    // separator inside a single entry.
                    break;
                case CssTokenType.Comma:
                    Flush();
                    break;
                case CssTokenType.Ident:
                    sb.Append(token.Token.Value);
                    break;
                case CssTokenType.Number:
                    // Numbers come in as doubles; for unicode-range the
                    // tokenizer may have eaten an integer prefix that we
                    // need to re-emit hex-clean. We emit the raw digits the
                    // tokenizer saw via integer ToString — fractional values
                    // aren't legal here.
                    AppendUnicodeRangeNumber(sb, token.Token.Number);
                    break;
                case CssTokenType.Dimension:
                    // The range separator '-' in "U+0000-00FF" gets swallowed
                    // into the second value when its hex digits include a letter:
                    // "-00FF" tokenizes as a Dimension (number -0, unit "FF"),
                    // and -0 stringifies as "0", dropping the '-'. That collapses
                    // the whole range to the single codepoint U+00FF. Recover the
                    // sign from the token (double.IsNegative is true for -0) and
                    // re-emit the '-' so the range survives.
                    AppendUnicodeRangeNumber(sb, token.Token.Number);
                    sb.Append(token.Token.Unit);
                    break;
                case CssTokenType.Delim:
                    sb.Append(token.Token.Delimiter);
                    break;
                case CssTokenType.Hash:
                    sb.Append('#').Append(token.Token.Value);
                    break;
            }
        }
        Flush();
        return ranges.Count == 0 ? null : new UnicodeRangeSet(ranges);
    }

    // Re-emit a unicode-range numeric token's digits, preserving a leading '-'
    // (the range separator) that the tokenizer folded into the value's sign.
    // double.IsNegative catches -0, which a plain comparison would miss.
    private static void AppendUnicodeRangeNumber(System.Text.StringBuilder sb, double number)
    {
        if (double.IsNegative(number))
        {
            sb.Append('-');
        }

        sb.Append(((long)Math.Abs(number)).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static bool TryParseSingleRange(string spec, out int start, out int end)
    {
        start = end = 0;
        // Format: "U+xxx" / "U+xxx-yyy" / "U+x?x?" (wildcards). The CSS
        // tokenizer eats the '+' as the sign of the following Number, so by
        // the time we reassemble we may see "U400" not "U+400" — accept both.
        var s = spec.AsSpan().Trim();
        if (s.Length < 2)
        {
            return false;
        }

        if (s[0] != 'U' && s[0] != 'u')
        {
            return false;
        }

        s = s[1..];
        if (s.Length > 0 && s[0] == '+')
        {
            s = s[1..];
        }

        // Wildcard form: every '?' marks a hex nibble that varies. Replace with
        // 0 for the low bound and F for the high bound.
        if (s.IndexOf('?') >= 0)
        {
            Span<char> low = stackalloc char[s.Length];
            Span<char> high = stackalloc char[s.Length];
            for (var i = 0; i < s.Length; i++)
            {
                low[i] = s[i] == '?' ? '0' : s[i];
                high[i] = s[i] == '?' ? 'F' : s[i];
            }
            return int.TryParse(low, System.Globalization.NumberStyles.HexNumber, null, out start)
                && int.TryParse(high, System.Globalization.NumberStyles.HexNumber, null, out end);
        }

        // Range form "xxx-yyy" or single "xxx".
        var dash = s.IndexOf('-');
        if (dash < 0)
        {
            if (!int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out start))
            {
                return false;
            }

            end = start;
            return true;
        }
        return int.TryParse(s[..dash], System.Globalization.NumberStyles.HexNumber, null, out start)
            && int.TryParse(s[(dash + 1)..], System.Globalization.NumberStyles.HexNumber, null, out end);
    }

    private static string? ParseFamilyName(IReadOnlyList<CssComponentValue> value)
    {
        // The family name is either a quoted string ("Open Sans") or a
        // sequence of idents (Open Sans) — CSS Fonts 3 §4.2 allows both.
        string? quoted = null;
        var idents = new List<string>();
        foreach (var v in value)
        {
            if (v is CssTokenValue token)
            {
                switch (token.Token.Type)
                {
                    case CssTokenType.String:
                        quoted = token.Token.Value;
                        break;
                    case CssTokenType.Ident:
                        idents.Add(token.Token.Value);
                        break;
                }
            }
        }
        if (!string.IsNullOrEmpty(quoted))
        {
            return quoted;
        }

        return idents.Count == 0 ? null : string.Join(' ', idents);
    }

    // The legacy string forms of §4.3.1: "<format>-variations" stands for
    // format(<format>) tech(variations).
    private static readonly FrozenDictionary<string, FontSourceFormat> s_variationFormatStrings =
        new Dictionary<string, FontSourceFormat>(StringComparer.OrdinalIgnoreCase)
        {
            ["opentype-variations"] = FontSourceFormat.OpenType,
            ["truetype-variations"] = FontSourceFormat.TrueType,
            ["woff-variations"] = FontSourceFormat.Woff,
            ["woff2-variations"] = FontSourceFormat.Woff2,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // An unquoted local() name that is one of these is a keyword, not a font
    // face name (§4.3.3.1).
    private static readonly FrozenSet<string> s_reservedLocalNames = new[]
    {
        "serif", "sans-serif", "cursive", "fantasy", "monospace", "system-ui", "emoji", "math", "fangsong",
        "ui-serif", "ui-sans-serif", "ui-monospace", "ui-rounded",
        "initial", "inherit", "unset", "revert", "revert-layer", "revert-rule", "default",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Parses a <c>src</c> value per CSS Fonts 4 §4.3.1. The list is forgiving:
    /// an entry that does not match <c>&lt;font-src&gt;</c>, or that names a
    /// format or tech the grammar does not define, is dropped and the others
    /// stand.
    /// </summary>
    internal static List<FontFaceSource> ParseSrc(IReadOnlyList<CssComponentValue> value)
    {
        var sources = new List<FontFaceSource>();
        foreach (var entry in SplitOnComma(value))
        {
            if (ParseSrcEntry(entry) is { } source)
            {
                sources.Add(source);
            }
        }

        return sources;
    }

    // <font-src> = <url> [ format(<font-format>) ]? [ tech(<font-tech>#) ]? | local(<font-family-name>)
    private static FontFaceSource? ParseSrcEntry(IReadOnlyList<CssComponentValue> entry)
    {
        var index = 0;
        var first = NextNonWhitespace(entry, ref index);
        if (first is CssFunction local && IsNamed(local, "local"))
        {
            return NextNonWhitespace(entry, ref index) is null && ParseLocalName(local.Values) is { } name
                ? new LocalFontSource(name)
                : null;
        }

        var url = first switch
        {
            CssTokenValue { Token: { Type: CssTokenType.Url } token } => token.Value,
            CssFunction function when IsNamed(function, "url") => FirstString(function.Values),
            _ => null,
        };
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var format = FontSourceFormat.Unset;
        var technologies = FontSourceTechnologies.None;
        var next = NextNonWhitespace(entry, ref index);
        if (next is CssFunction formatFunction && IsNamed(formatFunction, "format"))
        {
            if (!TryParseFormat(formatFunction.Values, out format, out technologies))
            {
                return null;
            }

            next = NextNonWhitespace(entry, ref index);
        }

        if (next is CssFunction techFunction && IsNamed(techFunction, "tech"))
        {
            if (!TryParseTechList(techFunction.Values, 0, out var listed))
            {
                return null;
            }

            technologies |= listed;
            next = NextNonWhitespace(entry, ref index);
        }

        return next is null ? new UrlFontSource(url, format, technologies) : null;
    }

    // <font-format> = <string> | collection | embedded-opentype | opentype | svg | truetype | woff | woff2
    private static bool TryParseFormat(
        IReadOnlyList<CssComponentValue> values,
        out FontSourceFormat format,
        out FontSourceTechnologies technologies)
    {
        format = FontSourceFormat.Unset;
        technologies = FontSourceTechnologies.None;

        var index = 0;
        if (NextNonWhitespace(values, ref index) is not CssTokenValue { Token: var name })
        {
            return false;
        }

        if (name.Type == CssTokenType.String && s_variationFormatStrings.TryGetValue(name.Value, out format))
        {
            technologies = FontSourceTechnologies.Variations;
        }
        else if (name.Type is not (CssTokenType.String or CssTokenType.Ident)
            || !FontSourceKeywords.Formats.TryGetValue(name.Value, out format))
        {
            return false;
        }

        var next = NextNonWhitespace(values, ref index);
        if (next is null)
        {
            return true;
        }

        // Earlier drafts listed the technologies inside format():
        // format(woff2 supports variations).
        if (next is CssTokenValue { Token: { Type: CssTokenType.Ident } supports }
            && supports.Value.Equals("supports", StringComparison.OrdinalIgnoreCase)
            && TryParseTechList(values, index, out var listed))
        {
            technologies |= listed;
            return true;
        }

        return false;
    }

    // <font-tech>#, starting at values[start].
    private static bool TryParseTechList(
        IReadOnlyList<CssComponentValue> values,
        int start,
        out FontSourceTechnologies technologies)
    {
        technologies = FontSourceTechnologies.None;
        var expectKeyword = true;
        for (var i = start; i < values.Count; i++)
        {
            if (values[i] is not CssTokenValue { Token: var token })
            {
                return false;
            }

            switch (token.Type)
            {
                case CssTokenType.Whitespace:
                    break;
                case CssTokenType.Ident when expectKeyword && FontSourceKeywords.Technologies.TryGetValue(token.Value, out var tech):
                    technologies |= tech;
                    expectKeyword = false;
                    break;
                case CssTokenType.Comma when !expectKeyword:
                    expectKeyword = true;
                    break;
                default:
                    return false;
            }
        }

        return !expectKeyword;
    }

    // <font-family-name> = <string> | <custom-ident>+
    private static string? ParseLocalName(IReadOnlyList<CssComponentValue> values)
    {
        string? quoted = null;
        List<string>? idents = null;
        foreach (var value in values)
        {
            if (value is not CssTokenValue { Token: var token })
            {
                return null;
            }

            switch (token.Type)
            {
                case CssTokenType.Whitespace:
                    break;
                case CssTokenType.String when quoted is null && idents is null:
                    quoted = token.Value;
                    break;
                case CssTokenType.Ident when quoted is null:
                    (idents ??= []).Add(token.Value);
                    break;
                default:
                    return null;
            }
        }

        if (quoted is not null)
        {
            return quoted.Length == 0 ? null : quoted;
        }

        if (idents is null || (idents.Count == 1 && s_reservedLocalNames.Contains(idents[0])))
        {
            return null;
        }

        return string.Join(' ', idents);
    }

    private static string? FirstString(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token: { Type: CssTokenType.String } token })
            {
                return token.Value;
            }
        }

        return null;
    }

    private static bool IsNamed(CssFunction function, string name)
        => function.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static CssComponentValue? NextNonWhitespace(IReadOnlyList<CssComponentValue> values, ref int index)
    {
        while (index < values.Count)
        {
            var value = values[index++];
            if (value is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                return value;
            }
        }

        return null;
    }

    private static IEnumerable<IReadOnlyList<CssComponentValue>> SplitOnComma(IReadOnlyList<CssComponentValue> values)
    {
        var current = new List<CssComponentValue>();
        foreach (var v in values)
        {
            if (v is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                if (current.Count > 0) { yield return current; current = []; }
                continue;
            }
            // Skip leading/trailing whitespace so the per-entry list is clean.
            if (v is CssTokenValue { Token.Type: CssTokenType.Whitespace } && current.Count == 0)
            {
                continue;
            }

            current.Add(v);
        }
        if (current.Count > 0)
        {
            yield return current;
        }
    }
}
