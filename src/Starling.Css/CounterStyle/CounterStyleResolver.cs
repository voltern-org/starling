using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.CounterStyle;

/// <summary>
/// CSS Counter Styles 3 §2/§6 — generates the marker representation of an
/// integer for a counter style, whether predefined (§7) or defined via
/// <c>@counter-style</c> (§3). Honors <c>prefix</c>/<c>suffix</c>,
/// <c>negative</c>, <c>pad</c>, <c>range</c>, <c>fallback</c>, and
/// <c>extends</c>. Predefined numeric/alphabetic algorithms (decimal, roman,
/// alpha, greek) live here so list markers and counter() share one source of
/// truth.
/// </summary>
public sealed partial class CounterStyleResolver
{
    private const int MaxRepresentationLength = 16384;
    private static readonly string[] DecimalSymbols = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];
    private readonly Dictionary<string, CounterStyleRule> _userStyles;
    private readonly CounterStyleResolver? _parent;

    internal CounterStyleResolver(IEnumerable<CounterStyleRule> styles, CounterStyleResolver parent)
        : this(styles)
    {
        _parent = parent;
    }

    public CounterStyleResolver(IEnumerable<CounterStyleRule>? userStyles = null)
    {
        _userStyles = new Dictionary<string, CounterStyleRule>(StringComparer.Ordinal);
        if (userStyles is null)
        {
            return;
        }
        // Last definition of a given name wins, matching the cascade.
        foreach (var style in userStyles)
        {
            _userStyles[CounterStyleSyntax.NormalizeName(style.Name)] = style;
        }

        ResolveExtensionCycles();
    }

    private void ResolveExtensionCycles()
    {
        if (!_userStyles.Values.Any(static style => style.System == CounterSystem.Extends))
        {
            return;
        }

        var completed = new HashSet<string>(_userStyles.Comparer);
        var offsets = new Dictionary<string, int>(_userStyles.Comparer);
        var chain = new List<CounterStyleRule>();
        foreach (var start in _userStyles.Keys.ToArray())
        {
            var name = start;
            while (!completed.Contains(name) && _userStyles.TryGetValue(name, out var style)
                && style is { System: CounterSystem.Extends, ExtendsName: { } next })
            {
                if (offsets.TryGetValue(name, out var cycleStart))
                {
                    // Each participant extends decimal. Keep its authored
                    // descriptors and the incoming references to it.
                    for (var i = cycleStart; i < chain.Count; i++)
                    {
                        var member = chain[i];
                        _userStyles[member.Name] = member with
                        {
                            System = CounterSystem.Numeric,
                            ExtendsName = null,
                            Symbols = DecimalSymbols,
                        };
                    }

                    break;
                }

                offsets.Add(name, chain.Count);
                chain.Add(style);
                name = next;
            }

            completed.UnionWith(offsets.Keys);
            offsets.Clear();
            chain.Clear();
        }
    }

    /// <summary>A resolver holding only the predefined styles (§7).</summary>
    public static CounterStyleResolver Default { get; } = new();

    private bool TryLookup(string name, out CounterStyleRule rule, out CounterStyleResolver owner)
    {
        name = CounterStyleSyntax.NormalizeName(name);
        owner = this;
        while (!owner._userStyles.TryGetValue(name, out rule!))
        {
            if (owner._parent is null)
            {
                return false;
            }
            owner = owner._parent;
        }
        return true;
    }

    /// <summary>
    /// The full marker text for <paramref name="styleName"/> at
    /// <paramref name="value"/>, including prefix/suffix/negative sign per
    /// §6 "Generating Counter Representations".
    /// </summary>
    public string Render(string styleName, int value)
        => Render(styleName, value, null);

    /// <summary>
    /// The counter representation only (no prefix/suffix/negative wrapping) —
    /// the body that §6 wraps. Out-of-range or unrepresentable values fall back.
    /// </summary>
    public string RenderCore(string styleName, int value)
        => RenderCore(styleName, value, depth: 0).Label();

    /// <summary>Renders the counter value for <c>counter()</c> and <c>counters()</c>.
    /// Includes the sign determined by the effective style and its fallback.</summary>
    public string RenderRepresentation(string styleName, int value)
        => RenderCore(styleName, value, depth: 0, signed: true).Label();

    /// <summary>Renders generated content in the writing mode of the generating box.</summary>
    public string RenderRepresentation(string styleName, int value, ComputedStyle style)
        => RenderCore(styleName, value, depth: 0, signed: true, style).Label();

    /// <summary>Renders a marker in its own writing mode and direction.</summary>
    public string Render(string styleName, int value, ComputedStyle? style)
        => RenderNamed(styleName, value, style, marker: true).Label();

    private (Representation Prefix, Representation Suffix, Representation NegPre, Representation NegPost) Affixes(string styleName, int depth = 0)
    {
        if (depth > 32)
        {
            return ("", ". ", "-", "");
        }

        if (TryLookup(styleName, out var rule, out var owner))
        {
            var prefix = Representation.Symbol(rule.Prefix, rule.Image("prefix"));
            var suffix = Representation.Symbol(rule.Suffix, rule.Image("suffix"));
            var before = Representation.Symbol(rule.NegativePrefix, rule.Image("negative"));
            var after = Representation.Symbol(rule.NegativeSuffix, rule.Image("negative", 1));
            // An explicitly empty descriptor overrides an inherited affix.
            if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
            {
                var baseAffix = owner.Affixes(baseName, depth + 1);
                return (
                    rule.HasPrefix ? prefix : baseAffix.Prefix,
                    rule.HasSuffix ? suffix : baseAffix.Suffix,
                    rule.HasNegative ? before : baseAffix.NegPre,
                    rule.HasNegative ? after : baseAffix.NegPost);
            }
            return (prefix, suffix, before, after);
        }

        // Predefined: glyph bullets have an empty suffix; numeric/alphabetic
        // use ". " (§7 lists each predefined style's suffix).
        return IsGlyph(styleName)
            ? ("", "", "-", "")
            : ("", PredefinedSuffix(styleName), EastAsianNumberingFor(styleName.Trim().ToLowerInvariant())?.Negative ?? "-", "");
    }

    private Representation RenderCore(string styleName, int value, int depth, bool signed = false, ComputedStyle? style = null)
    {
        // Guard against extends/fallback cycles.
        if (depth > 32)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (TryLookup(styleName, out var rule, out var owner))
        {
            return owner.RenderUserStyle(rule, value, depth, signed, style);
        }

        return RenderPredefined(styleName, value, depth, signed, style);
    }

    private Representation RenderUserStyle(CounterStyleRule rule, int value, int depth, bool signed, ComputedStyle? style)
    {
        // Resolve extends to its base system + descriptors (§3.1 extends).
        if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
        {
            var effective = MergeExtends(rule, baseName, depth, out var fallbackOwner);
            return RenderUserStyleResolved(effective, value, depth, signed, fallbackOwner, style);
        }
        return RenderUserStyleResolved(rule, value, depth, signed, this, style);
    }

    private CounterStyleRule MergeExtends(CounterStyleRule rule, string baseName, int depth, out CounterStyleResolver fallbackOwner)
    {
        fallbackOwner = this;
        // An extends rule takes its base's algorithm + any descriptors it does
        // not itself specify. If the base is itself a user style, recurse.
        if (!TryLookup(baseName, out var baseRule, out var baseOwner))
        {
            baseRule = PredefinedSystemFor(baseName.Trim().ToLowerInvariant());
        }

        if (baseRule is not null)
        {
            var baseFallback = baseOwner;
            if (baseRule.System == CounterSystem.Extends && baseRule.ExtendsName is { } grand && depth < 32)
            {
                baseRule = baseOwner.MergeExtends(baseRule, grand, depth + 1, out baseFallback);
            }

            var hasRange = rule.HasRangeDescriptor || rule.HasExplicitRange;
            var effective = rule with
            {
                System = baseRule.System,
                Numbering = baseRule.Numbering,
                ExtendsName = baseRule.ExtendsName,
                FixedFirstValue = baseRule.FixedFirstValue,
                Symbols = rule.Symbols.Count > 0 ? rule.Symbols : baseRule.Symbols,
                AdditiveSymbols = rule.AdditiveSymbols.Count > 0 ? rule.AdditiveSymbols : baseRule.AdditiveSymbols,
                RangeLow = hasRange ? rule.RangeLow : baseRule.RangeLow,
                RangeHigh = hasRange ? rule.RangeHigh : baseRule.RangeHigh,
                RangeSegments = hasRange ? rule.RangeSegments : baseRule.RangeSegments,
                HasExplicitRange = hasRange ? rule.HasExplicitRange : baseRule.HasExplicitRange,
                PadLength = rule.HasPad ? rule.PadLength : baseRule.PadLength,
                PadSymbol = rule.HasPad ? rule.PadSymbol : baseRule.PadSymbol,
                Images = InheritedImages(rule, baseRule),
            };

            if (!rule.HasExplicitFallback && baseRule.HasExplicitFallback)
            {
                fallbackOwner = baseFallback;
                return effective with { Fallback = baseRule.Fallback };
            }
            return effective;
        }
        // Extends a predefined style: render directly via the predefined path,
        // but the extends rule may override affixes/range. We synthesize an
        // additive/numeric stand-in is impossible here, so mark it as a special
        // "predefined-backed" extends by leaving System=Extends and letting
        // RenderUserStyleResolved delegate to the predefined renderer.
        return rule;
    }

    private Representation RenderUserStyleResolved(CounterStyleRule rule, int value, int depth, bool signed, CounterStyleResolver fallbackOwner, ComputedStyle? style)
    {
        if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
        {
            return RenderPredefinedExtension(rule, baseName, value, depth, signed, fallbackOwner, style);
        }

        if (OutOfRange(rule, value))
        {
            return fallbackOwner.RenderCore(rule.Fallback, value, depth + 1, signed, style);
        }

        var negative = value < 0 && UsesNegativeSign(rule.System);
        var core = RenderSymbols(rule, value);
        var representation = core is null ? null : Decorate(rule, core.Value, negative, signed);
        return representation ?? fallbackOwner.RenderCore(rule.Fallback, value, depth + 1, signed, style);
    }

    private Representation RenderPredefinedExtension(CounterStyleRule rule, string baseName, int value, int depth, bool signed, CounterStyleResolver fallbackOwner, ComputedStyle? style)
    {
        var name = baseName.Trim().ToLowerInvariant();
        var ordinal = CjkOrdinalSymbols(name);
        var eastAsian = EastAsianNumberingFor(name);
        if (OutOfRange(rule, value)
            || (ordinal is not null && (value < 1 || value > ordinal.Length))
            || (eastAsian is { } numbering && !InEastAsianRange(numbering, value))
            || (value < 0 && IsNonnegativePredefined(name) && !rule.HasExplicitRange))
        {
            var fallback = !rule.HasExplicitFallback && (ordinal is not null || eastAsian is not null)
                ? "cjk-decimal" : rule.Fallback;
            return fallbackOwner.RenderCore(fallback, value, depth + 1, signed, style);
        }

        var negative = value < 0 && !IsGlyph(name) && name is not ("disclosure-open" or "disclosure-closed");
        var core = name == "cjk-decimal" && negative
            ? LocalizedDecimal(value, default, "〇一二三四五六七八九")
            : RenderPredefined(name, negative && rule.HasExplicitRange && value != int.MinValue ? -value : value, depth + 1, style: style);
        if (negative && core.StartsWith('-'))
        {
            core = core[1..];
        }

        return Decorate(rule, core, negative, signed) ?? fallbackOwner.RenderCore(rule.Fallback, value, depth + 1, signed, style);
    }

    private static bool IsNonnegativePredefined(string name) => name is
        "cjk-decimal" or
        "lower-alpha" or "lower-latin" or "upper-alpha" or "upper-latin" or "lower-greek" or
        "lower-roman" or "upper-roman" or "hiragana" or "hiragana-iroha" or "katakana" or "katakana-iroha";

    private Representation? Decorate(CounterStyleRule rule, Representation core, bool negative, bool signed)
    {
        if (!negative)
        {
            return Pad(rule, core, signLength: 0);
        }

        var (_, _, before, after) = Affixes(rule.Name);
        var signLength = rule.PadLength > 0 ? before.GraphemeCount() + after.GraphemeCount() : 0;
        var padded = Pad(rule, core, signLength);
        return signed && padded is not null ? Representation.Wrap(before, padded.Value, after) : padded;
    }

    private static bool UsesNegativeSign(CounterSystem system)
        => system is CounterSystem.Symbolic or CounterSystem.Alphabetic or CounterSystem.Numeric or CounterSystem.Additive;

    private bool OutOfRange(CounterStyleRule rule, int value)
    {
        // Negative values are out of range for systems that can't represent
        // them (cyclic accepts any; symbolic/alphabetic need value ≥ 1).
        if (rule.HasExplicitRange)
        {
            // §3.4: with multiple comma-separated segments, the value is in
            // range if it falls within ANY segment (open-ended on a null bound).
            if (rule.RangeSegments.Count > 0)
            {
                foreach (var (lo, hi) in rule.RangeSegments)
                {
                    var aboveLow = lo is not { } l || value >= l;
                    var belowHigh = hi is not { } h || value <= h;
                    if (aboveLow && belowHigh)
                    {
                        return false;
                    }
                }
                return true;
            }
            if (rule.RangeLow is { } low && value < low)
            {
                return true;
            }

            if (rule.RangeHigh is { } high && value > high)
            {
                return true;
            }

            return false;
        }
        // Auto range (§3.4): cyclic/numeric/fixed accept all integers;
        // alphabetic/symbolic/additive need value ≥ 1.
        return rule.System switch
        {
            CounterSystem.Alphabetic or CounterSystem.Symbolic => value < 1,
            CounterSystem.Additive => value < 0,
            _ => false,
        };
    }

    private static int Graphemes(ReadOnlySpan<char> text)
    {
        var count = 0;
        while (!text.IsEmpty)
        {
            text = text[StringInfo.GetNextTextElementLength(text)..];
            count++;
        }
        return count;
    }

    private static Representation? Pad(CounterStyleRule rule, Representation core, int signLength)
    {
        if (rule.PadLength <= 0 || rule.PadSymbol.Length == 0)
        {
            return core;
        }
        var deficit = rule.PadLength - core.GraphemeCount() - signLength;
        if (deficit <= 0)
        {
            return core;
        }

        // CSS Counter Styles 3 §2.2 permits a fallback for long counters.
        if (deficit > CounterSymbolRuns.MaxRepetitions || (long)deficit * rule.PadSymbol.Length + core.Text.Length + (core.Images?.Count ?? 0) > MaxRepresentationLength)
        {
            return null;
        }
        if (rule.Image("pad") is { } padImage)
        {
            var images = new CounterImage[deficit];
            Array.Fill(images, new CounterImage(0, padImage));
            return Representation.Wrap(new Representation("", images), core, "");
        }
        var builder = new StringBuilder(deficit * rule.PadSymbol.Length);
        Append(builder, rule.PadSymbol, deficit);
        return Representation.Wrap(builder.ToString(), core, "");
    }

    private static Representation? RenderSymbols(CounterStyleRule rule, int value)
    {
        var additive = rule.System == CounterSystem.Additive;
        var count = additive ? rule.AdditiveSymbols.Count : rule.Symbols.Count;
        Span<int> slots = additive && count > CounterSymbolRuns.DigitSlots
            ? new int[count]
            : stackalloc int[CounterSymbolRuns.DigitSlots];
        if (additive)
        {
            for (var i = 0; i < count; i++)
            {
                slots[i] = rule.AdditiveSymbols[i].Weight;
            }
        }

        var used = CounterSymbolRuns.Write(slots, rule.System, value, count, rule.FixedFirstValue, rule.Numbering);
        if (used < 0)
        {
            return null;
        }
        if (!additive && used == 2 && slots[1] == 1)
        {
            return Representation.Symbol(rule.Symbols[slots[0]], rule.Image("symbols", slots[0]));
        }

        var builder = new StringBuilder();
        List<CounterImage>? images = null;
        for (var i = 0; i < used; i += additive ? 1 : 2)
        {
            var symbol = additive ? rule.AdditiveSymbols[i].Symbol : rule.Symbols[slots[i]];
            var copies = additive ? slots[i] : slots[i + 1];
            if ((long)copies * symbol.Length + builder.Length + (images?.Count ?? 0) > MaxRepresentationLength)
            {
                return null;
            }
            if (copies > 0 && rule.Image(additive ? "additive-symbols" : "symbols", additive ? i : slots[i]) is { } image)
            {
                images ??= [];
                for (var j = 0; j < copies; j++)
                {
                    images.Add(new CounterImage(builder.Length, image));
                }
                continue;
            }
            Append(builder, symbol, copies);
        }
        return new Representation(builder.ToString(), images);
    }

    private static void Append(StringBuilder builder, string symbol, int copies)
    {
        for (var i = 0; i < copies; i++)
        {
            builder.Append(symbol);
        }
    }

    // --- Predefined styles (§7) ---

    private string RenderPredefined(string styleName, int value, int depth, bool signed = false, ComputedStyle? style = null)
    {
        var name = styleName.Trim().ToLowerInvariant();
        if (EastAsianNumberingFor(name) is { } eastAsian)
        {
            if (!InEastAsianRange(eastAsian, value))
            {
                return RenderCore("cjk-decimal", value, depth + 1, signed, style).Label();
            }

            var core = RenderEastAsian(eastAsian, Math.Abs((long)value));
            return signed && value < 0 ? eastAsian.Negative + core : core;
        }

        var zero = name switch
        {
            "arabic-indic" => '\u0660',
            "bengali" => '\u09E6',
            "cambodian" or "khmer" => '\u17E0',
            "devanagari" => '\u0966',
            "gujarati" => '\u0AE6',
            "gurmukhi" => '\u0A66',
            "kannada" => '\u0CE6',
            "lao" => '\u0ED0',
            "malayalam" => '\u0D66',
            "mongolian" => '\u1810',
            "myanmar" => '\u1040',
            "oriya" => '\u0B66',
            "persian" => '\u06F0',
            "tamil" => '\u0BE6',
            "telugu" => '\u0C66',
            "thai" => '\u0E50',
            "tibetan" => '\u0F20',
            _ => '\0',
        };
        if (zero != '\0')
        {
            var digits = LocalizedDecimal(value, zero);
            return signed && value < 0 ? "-" + digits : digits;
        }

        if (CjkOrdinalSymbols(name) is { } ordinal)
        {
            return FixedOrdinal(value, ordinal, depth);
        }

        if (PredefinedSystemFor(name) is { } predefined)
        {
            return RenderUserStyleResolved(predefined, value, depth, signed, this, style).Label();
        }

        switch (name)
        {
            case "disc":
                return Disc;
            case "circle":
                return Circle;
            case "square":
                return Square;
            case "disclosure-open":
            case "disclosure-closed":
                return Disclosure(name == "disclosure-open", style);
            case "decimal":
                return value.ToString(CultureInfo.InvariantCulture);
            case "cjk-decimal":
                return value < 0 ? RenderCore("decimal", value, depth + 1).Label()
                    : LocalizedDecimal(value, default, "〇一二三四五六七八九");
            case "decimal-leading-zero":
                return DecimalLeadingZero(value);

            default:
                // Unknown predefined name: fall back to decimal (§6).
                return value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static bool IsGlyph(string styleName) => styleName.Trim().ToLowerInvariant() is "disc" or "circle" or "square";

    // CSS Counter Styles 3 §6.3. A closed disclosure points inline-end,
    // an open disclosure points block-end.
    private static string Disclosure(bool open, ComputedStyle? style)
    {
        var mode = (style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name;
        var rtl = style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        if (open)
        {
            return mode switch
            {
                "vertical-rl" or "sideways-rl" => "◂",
                "vertical-lr" or "sideways-lr" => "▸",
                _ => "▾",
            };
        }
        return mode switch
        {
            "vertical-rl" or "vertical-lr" or "sideways-rl" => rtl ? "▴" : "▾",
            "sideways-lr" => rtl ? "▾" : "▴",
            _ => rtl ? "◂" : "▸",
        };
    }

    private static string PredefinedSuffix(string styleName) => styleName.Trim().ToLowerInvariant() switch
    {
        "hiragana" or "katakana" or "hiragana-iroha" or "katakana-iroha"
            or "cjk-decimal" or "cjk-heavenly-stem" or "cjk-earthly-branch" => "、",
        "ethiopic-numeric" => "/ ",
        "nko-ordinal" => " - ",
        "disclosure-open" or "disclosure-closed" => " ",
        var name => EastAsianNumberingFor(name)?.Suffix ?? ". ",
    };

    /// <summary>Unicode bullet for <c>disc</c> (U+2022 BULLET).</summary>
    public const string Disc = "•";

    /// <summary>Unicode bullet for <c>circle</c> (U+25E6 WHITE BULLET).</summary>
    public const string Circle = "◦";

    /// <summary>Unicode bullet for <c>square</c> (U+25AA BLACK SMALL SQUARE).</summary>
    public const string Square = "▪";

    // CSS Counter Styles 3 §6.1 uses consecutive decimal digits for these
    // scripts. Widen before taking the magnitude to support int.MinValue.
    private static string LocalizedDecimal(int value, char zero, string? symbols = null)
    {
        var magnitude = Math.Abs((long)value);
        Span<char> digits = stackalloc char[10];
        var start = digits.Length;
        do
        {
            var digit = (int)(magnitude % 10);
            digits[--start] = symbols is null ? (char)(zero + digit) : symbols[digit];
            magnitude /= 10;
        }
        while (magnitude != 0);

        return new string(digits[start..]);
    }

    private static string? CjkOrdinalSymbols(string name) => name switch
    {
        "cjk-heavenly-stem" => "甲乙丙丁戊己庚辛壬癸",
        "cjk-earthly-branch" => "子丑寅卯辰巳午未申酉戌亥",
        _ => null,
    };

    private static CounterStyleRule? PredefinedSystemFor(string name) => name switch
    {
        "upper-roman" => Predefined.UpperRoman,
        "lower-roman" => Predefined.LowerRoman,
        "lower-alpha" or "lower-latin" => Predefined.LowerAlpha,
        "upper-alpha" or "upper-latin" => Predefined.UpperAlpha,
        "lower-greek" => Predefined.LowerGreek,
        "hiragana" => Predefined.Hiragana,
        "katakana" => Predefined.Katakana,
        "hiragana-iroha" => Predefined.HiraganaIroha,
        "katakana-iroha" => Predefined.KatakanaIroha,
        "ethiopic-numeric" => Predefined.Ethiopic,
        "nko-ordinal" => Predefined.NkoOrdinal,
        "armenian" or "upper-armenian" => PredefinedAdditiveCounterStyles.Armenian,
        "lower-armenian" => PredefinedAdditiveCounterStyles.LowerArmenian,
        "georgian" => PredefinedAdditiveCounterStyles.Georgian,
        "hebrew" => PredefinedAdditiveCounterStyles.Hebrew,
        _ => null,
    };

    private string FixedOrdinal(int value, string symbols, int depth)
        => value >= 1 && value <= symbols.Length
            ? symbols[value - 1].ToString()
            : RenderCore("cjk-decimal", value, depth + 1).Label();

    private static string DecimalLeadingZero(int n)
    {
        // §7 decimal-leading-zero: an additive-ish system padded to ≥ 2 digits.
        if (n < 0)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }

        var s = n.ToString(CultureInfo.InvariantCulture);
        return s.Length < 2 ? "0" + s : s;
    }

    private static readonly (int Value, string Upper, string Lower)[] RomanTable =
    [
        (1000, "M", "m"),
        (900, "CM", "cm"),
        (500, "D", "d"),
        (400, "CD", "cd"),
        (100, "C", "c"),
        (90, "XC", "xc"),
        (50, "L", "l"),
        (40, "XL", "xl"),
        (10, "X", "x"),
        (9, "IX", "ix"),
        (5, "V", "v"),
        (4, "IV", "iv"),
        (1, "I", "i"),
    ];

    // Keep the algorithm and range separate. A style extending Roman
    // numbering can widen its range beyond the predefined 1–3999.
    private static class Predefined
    {
        internal static readonly CounterStyleRule UpperRoman = Roman("upper-roman", true);
        internal static readonly CounterStyleRule LowerRoman = Roman("lower-roman", false);
        internal static readonly CounterStyleRule LowerAlpha = Alphabetic("lower-alpha", "abcdefghijklmnopqrstuvwxyz");
        internal static readonly CounterStyleRule UpperAlpha = Alphabetic("upper-alpha", "ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        internal static readonly CounterStyleRule LowerGreek = Alphabetic("lower-greek", "αβγδεζηθικλμνξοπρστυφχψω");
        internal static readonly CounterStyleRule Hiragana = Alphabetic("hiragana", "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわゐゑをん");
        internal static readonly CounterStyleRule Katakana = Alphabetic("katakana", "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヰヱヲン");
        internal static readonly CounterStyleRule HiraganaIroha = Alphabetic("hiragana-iroha", "いろはにほへとちりぬるをわかよたれそつねならむうゐのおくやまけふこえてあさきゆめみしゑひもせす");
        internal static readonly CounterStyleRule KatakanaIroha = Alphabetic("katakana-iroha", "イロハニホヘトチリヌルヲワカヨタレソツネナラムウヰノオクヤマケフコエテアサキユメミシヱヒモセス");

        internal static readonly CounterStyleRule Ethiopic = new()
        {
            Name = "ethiopic-numeric",
            System = CounterSystem.Numeric,
            Numbering = CounterNumbering.Ethiopic,
            Symbols = Symbols("፩፪፫፬፭፮፯፰፱፲፳፴፵፶፷፸፹፺፻፼"),
            RangeLow = 1,
            HasExplicitRange = true,
        };
        internal static readonly CounterStyleRule NkoOrdinal = new()
        {
            Name = "nko-ordinal",
            System = CounterSystem.Numeric,
            Numbering = CounterNumbering.NkoOrdinal,
            Symbols = Symbols("߀߁߂߃߄߅߆߇߈߉\u0307\u0323"),
        };

        private static CounterStyleRule Roman(string name, bool upper) => new()
        {
            Name = name,
            System = CounterSystem.Additive,
            AdditiveSymbols = [.. RomanTable.Select(t => new AdditiveSymbol(t.Value, upper ? t.Upper : t.Lower))],
            RangeLow = 1,
            RangeHigh = 3999,
            HasExplicitRange = true,
        };

        private static CounterStyleRule Alphabetic(string name, string symbols) => new()
        {
            Name = name,
            System = CounterSystem.Alphabetic,
            Symbols = Symbols(symbols),
        };

        private static string[] Symbols(string symbols) => [.. symbols.Select(static c => c.ToString())];
    }
}
