using System.Globalization;
using System.Text;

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
    private const int MaxRepeatedCounterSymbols = 4096;
    private static readonly string[] DecimalSymbols = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];
    private readonly Dictionary<string, CounterStyleRule> _userStyles;

    public CounterStyleResolver(IEnumerable<CounterStyleRule>? userStyles = null)
    {
        _userStyles = new Dictionary<string, CounterStyleRule>(StringComparer.OrdinalIgnoreCase);
        if (userStyles is null)
        {
            return;
        }
        // Last definition of a given name wins, matching the cascade.
        foreach (var style in userStyles)
        {
            _userStyles[style.Name] = style;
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

    /// <summary>
    /// The full marker text for <paramref name="styleName"/> at
    /// <paramref name="value"/>, including prefix/suffix/negative sign per
    /// §6 "Generating Counter Representations".
    /// </summary>
    public string Render(string styleName, int value)
        => Render(styleName, value, depth: 0);

    /// <summary>
    /// The counter representation only (no prefix/suffix/negative wrapping) —
    /// the body that §6 wraps. Out-of-range or unrepresentable values fall back.
    /// </summary>
    public string RenderCore(string styleName, int value)
        => RenderCore(styleName, value, depth: 0);

    /// <summary>Renders the counter value for <c>counter()</c> and <c>counters()</c>.
    /// Includes the sign determined by the effective style and its fallback.</summary>
    public string RenderRepresentation(string styleName, int value)
        => RenderCore(styleName, value, depth: 0, signed: true);

    private string Render(string styleName, int value, int depth)
    {
        var (prefix, suffix, _, _) = Affixes(styleName);
        return prefix + RenderCore(styleName, value, depth, signed: true) + suffix;
    }

    private (string Prefix, string Suffix, string NegPre, string NegPost) Affixes(string styleName, int depth = 0)
    {
        if (depth > 32)
        {
            return ("", ". ", "-", "");
        }

        if (_userStyles.TryGetValue(styleName, out var rule))
        {
            // extends inherits its base's affixes unless overridden. We resolve
            // by walking the chain and taking the first explicitly-set value;
            // for simplicity the parsed rule already carries defaults, and
            // extends rules copy descriptors at parse time only for system —
            // so fall through to the base for affixes when this is an extends.
            if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
            {
                var baseAffix = Affixes(baseName, depth + 1);
                return (
                    rule.Prefix.Length > 0 ? rule.Prefix : baseAffix.Prefix,
                    rule.Suffix != ". " ? rule.Suffix : baseAffix.Suffix,
                    rule.NegativePrefix != "-" ? rule.NegativePrefix : baseAffix.NegPre,
                    rule.NegativeSuffix.Length > 0 ? rule.NegativeSuffix : baseAffix.NegPost);
            }
            return (rule.Prefix, rule.Suffix, rule.NegativePrefix, rule.NegativeSuffix);
        }

        // Predefined: glyph bullets have an empty suffix; numeric/alphabetic
        // use ". " (§7 lists each predefined style's suffix).
        return IsGlyph(styleName)
            ? ("", "", "-", "")
            : ("", PredefinedSuffix(styleName), EastAsianNumberingFor(styleName.Trim().ToLowerInvariant())?.Negative ?? "-", "");
    }

    private string RenderCore(string styleName, int value, int depth, bool signed = false)
    {
        // Guard against extends/fallback cycles.
        if (depth > 32)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (_userStyles.TryGetValue(styleName, out var rule))
        {
            return RenderUserStyle(rule, value, depth, signed);
        }

        return RenderPredefined(styleName, value, depth, signed);
    }

    private string RenderUserStyle(CounterStyleRule rule, int value, int depth, bool signed)
    {
        // Resolve extends to its base system + descriptors (§3.1 extends).
        if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
        {
            var effective = MergeExtends(rule, baseName, depth);
            return RenderUserStyleResolved(effective, value, depth, signed);
        }
        return RenderUserStyleResolved(rule, value, depth, signed);
    }

    private CounterStyleRule MergeExtends(CounterStyleRule rule, string baseName, int depth)
    {
        // An extends rule takes its base's algorithm + any descriptors it does
        // not itself specify. If the base is itself a user style, recurse.
        if (!_userStyles.TryGetValue(baseName, out var baseRule))
        {
            baseRule = PredefinedAdditiveStyleFor(baseName.Trim().ToLowerInvariant());
        }

        if (baseRule is not null)
        {
            if (baseRule.System == CounterSystem.Extends && baseRule.ExtendsName is { } grand && depth < 32)
            {
                baseRule = MergeExtends(baseRule, grand, depth + 1);
            }

            var effective = rule with
            {
                System = baseRule.System,
                ExtendsName = baseRule.ExtendsName,
                FixedFirstValue = baseRule.FixedFirstValue,
                Symbols = rule.Symbols.Count > 0 ? rule.Symbols : baseRule.Symbols,
                AdditiveSymbols = rule.AdditiveSymbols.Count > 0 ? rule.AdditiveSymbols : baseRule.AdditiveSymbols,
                RangeLow = rule.HasExplicitRange ? rule.RangeLow : baseRule.RangeLow,
                RangeHigh = rule.HasExplicitRange ? rule.RangeHigh : baseRule.RangeHigh,
                RangeSegments = rule.HasExplicitRange ? rule.RangeSegments : baseRule.RangeSegments,
                HasExplicitRange = rule.HasExplicitRange || baseRule.HasExplicitRange,
                PadLength = rule.PadLength > 0 ? rule.PadLength : baseRule.PadLength,
                PadSymbol = rule.PadLength > 0 ? rule.PadSymbol : baseRule.PadSymbol,
            };

            return !rule.HasExplicitFallback && baseRule.HasExplicitFallback
                ? effective with { Fallback = baseRule.Fallback }
                : effective;
        }
        // Extends a predefined style: render directly via the predefined path,
        // but the extends rule may override affixes/range. We synthesize an
        // additive/numeric stand-in is impossible here, so mark it as a special
        // "predefined-backed" extends by leaving System=Extends and letting
        // RenderUserStyleResolved delegate to the predefined renderer.
        return rule;
    }

    private string RenderUserStyleResolved(CounterStyleRule rule, int value, int depth, bool signed)
    {
        if (rule.System == CounterSystem.Extends && rule.ExtendsName is { } baseName)
        {
            return RenderPredefinedExtension(rule, baseName, value, depth, signed);
        }

        if (OutOfRange(rule, value))
        {
            return RenderCore(rule.Fallback, value, depth + 1, signed);
        }

        var negative = value < 0 && UsesNegativeSign(rule.System);
        var magnitude = negative ? -(long)value : value;
        var core = rule.System switch
        {
            CounterSystem.Cyclic => Cyclic(rule.Symbols, value),
            CounterSystem.Fixed => Fixed(rule, value),
            CounterSystem.Symbolic => Symbolic(rule.Symbols, magnitude),
            CounterSystem.Alphabetic => Alphabetic(rule.Symbols, magnitude),
            CounterSystem.Numeric => Numeric(rule.Symbols, magnitude),
            CounterSystem.Additive => Additive(rule, magnitude),
            _ => null,
        };

        return core is null
            ? RenderCore(rule.Fallback, value, depth + 1, signed)
            : Decorate(rule, core, negative, signed);
    }

    private string RenderPredefinedExtension(CounterStyleRule rule, string baseName, int value, int depth, bool signed)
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
            return RenderCore(fallback, value, depth + 1, signed);
        }

        var negative = value < 0 && !IsGlyph(name);
        var core = name == "cjk-decimal" && negative
            ? LocalizedDecimal(value, default, "〇一二三四五六七八九")
            : RenderPredefined(name, negative && rule.HasExplicitRange && value != int.MinValue ? -value : value, depth + 1);
        if (negative && core.StartsWith('-'))
        {
            core = core[1..];
        }

        return Decorate(rule, core, negative, signed);
    }

    private static bool IsNonnegativePredefined(string name) => name is
        "cjk-decimal" or
        "lower-alpha" or "lower-latin" or "upper-alpha" or "upper-latin" or "lower-greek" or
        "lower-roman" or "upper-roman" or "hiragana" or "hiragana-iroha" or "katakana" or "katakana-iroha";

    private string Decorate(CounterStyleRule rule, string core, bool negative, bool signed)
    {
        if (!negative)
        {
            return Pad(rule, core, signLength: 0);
        }

        var (_, _, before, after) = Affixes(rule.Name);
        var padded = Pad(rule, core, before.Length + after.Length);
        return signed ? before + padded + after : padded;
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

    private static string Pad(CounterStyleRule rule, string core, int signLength)
    {
        if (rule.PadLength <= 0)
        {
            return core;
        }
        // §3.5: pad counts the negative sign toward the length.
        var deficit = rule.PadLength - (core.Length + signLength);
        if (deficit <= 0)
        {
            return core;
        }

        var pad = rule.PadSymbol.Length == 0 ? "" : string.Concat(Enumerable.Repeat(rule.PadSymbol, deficit));
        return pad + core;
    }

    // --- System algorithms (§2) ---

    private static string Cyclic(IReadOnlyList<string> symbols, int value)
    {
        // §2.1: repeatedly cycle through the symbols. Index is (value-1) mod n.
        if (symbols.Count == 0)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        var i = (int)((((long)value - 1) % symbols.Count + symbols.Count) % symbols.Count);
        return symbols[i];
    }

    private static string? Fixed(CounterStyleRule rule, int value)
    {
        // §2.2: the first symbol represents FixedFirstValue, the next +1, etc.
        // Values outside the symbol run fall back.
        var index = (long)value - rule.FixedFirstValue;
        if (index < 0 || index >= rule.Symbols.Count)
        {
            return null;
        }

        return rule.Symbols[(int)index];
    }

    private static string? Symbolic(IReadOnlyList<string> symbols, long magnitude)
    {
        // §2.3: symbol = symbols[(value-1) mod n], repeated ceil(value/n) times.
        if (symbols.Count == 0 || magnitude is < 1 or > int.MaxValue)
        {
            return null;
        }

        var n = symbols.Count;
        var reps = (int)((magnitude - 1) / n + 1);
        if (reps > MaxRepeatedCounterSymbols)
        {
            return null;
        }

        var symbol = symbols[(int)((magnitude - 1) % n)];
        return string.Concat(Enumerable.Repeat(symbol, reps));
    }

    private static string? Alphabetic(IReadOnlyList<string> symbols, long magnitude)
    {
        // §2.4: bijective base-N over the symbol set.
        if (symbols.Count < 2 || magnitude < 1)
        {
            return null;
        }

        var n = symbols.Count;
        var parts = new List<string>();
        var v = magnitude;
        while (v > 0)
        {
            v--;
            parts.Add(symbols[(int)(v % n)]);
            v /= n;
        }
        parts.Reverse();
        return string.Concat(parts);
    }

    private static string? Numeric(IReadOnlyList<string> symbols, long magnitude)
    {
        // §2.5: positional base-N. symbols[0] is the digit for zero.
        if (symbols.Count < 2)
        {
            return null;
        }

        var n = symbols.Count;
        var v = magnitude;
        if (v == 0)
        {
            return symbols[0];
        }

        var parts = new List<string>();
        while (v > 0)
        {
            parts.Add(symbols[(int)(v % n)]);
            v /= n;
        }
        parts.Reverse();
        return string.Concat(parts);
    }

    private static string? Additive(CounterStyleRule rule, long magnitude)
    {
        // §2.6: greedily subtract the largest weights, emitting their symbols.
        if (rule.AdditiveSymbols.Count == 0)
        {
            return null;
        }

        var v = magnitude;
        if (v == 0)
        {
            // Zero is representable only if a weight-0 symbol exists.
            foreach (var a in rule.AdditiveSymbols)
            {
                if (a.Weight == 0)
                {
                    return a.Symbol;
                }
            }

            return null;
        }
        var sb = new StringBuilder();
        long repeated = 0;
        foreach (var a in rule.AdditiveSymbols)
        {
            if (a.Weight <= 0)
            {
                continue;
            }

            if (v <= 0)
            {
                break;
            }

            var count = v / a.Weight;
            if (count == 0)
            {
                continue;
            }

            repeated += count;
            if (repeated > MaxRepeatedCounterSymbols)
            {
                return null;
            }

            for (var i = 0; i < count; i++)
            {
                sb.Append(a.Symbol);
            }

            v -= count * a.Weight;
        }
        // If we couldn't represent the value exactly, fall back.
        if (v != 0)
        {
            return null;
        }

        return sb.ToString();
    }

    // --- Predefined styles (§7) ---

    private string RenderPredefined(string styleName, int value, int depth, bool signed = false)
    {
        var name = styleName.Trim().ToLowerInvariant();
        if (EastAsianNumberingFor(name) is { } eastAsian)
        {
            if (!InEastAsianRange(eastAsian, value))
            {
                return RenderCore("cjk-decimal", value, depth + 1, signed);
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

        if (PredefinedAdditiveStyleFor(name) is { } additive)
        {
            return RenderUserStyleResolved(additive, value, depth, signed);
        }

        switch (name)
        {
            case "disc":
                return Disc;
            case "circle":
                return Circle;
            case "square":
                return Square;
            case "decimal":
                return value.ToString(CultureInfo.InvariantCulture);
            case "cjk-decimal":
                return value < 0 ? RenderCore("decimal", value, depth + 1)
                    : LocalizedDecimal(value, default, "〇一二三四五六七八九");
            case "decimal-leading-zero":
                return DecimalLeadingZero(value);
            case "lower-roman":
                return Roman(value, upper: false, depth);
            case "upper-roman":
                return Roman(value, upper: true, depth);
            case "lower-alpha" or "lower-latin":
                return AlphabeticLetters(value, "abcdefghijklmnopqrstuvwxyz", depth);
            case "upper-alpha" or "upper-latin":
                return AlphabeticLetters(value, "ABCDEFGHIJKLMNOPQRSTUVWXYZ", depth);
            case "lower-greek":
                return AlphabeticLetters(value, "αβγδεζηθικλμνξοπρστυφχψω", depth);
            case "hiragana":
                return AlphabeticLetters(value, "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわゐゑをん", depth);
            case "katakana":
                return AlphabeticLetters(value, "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヰヱヲン", depth);
            case "hiragana-iroha":
                return AlphabeticLetters(value, "いろはにほへとちりぬるをわかよたれそつねならむうゐのおくやまけふこえてあさきゆめみしゑひもせす", depth);
            case "katakana-iroha":
                return AlphabeticLetters(value, "イロハニホヘトチリヌルヲワカヨタレソツネナラムウヰノオクヤマケフコエテアサキユメミシヱヒモセス", depth);
            default:
                // Unknown predefined name: fall back to decimal (§6).
                return value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static bool IsGlyph(string styleName) => styleName.Trim().ToLowerInvariant() is "disc" or "circle" or "square";

    private static string PredefinedSuffix(string styleName) => styleName.Trim().ToLowerInvariant() switch
    {
        "hiragana" or "katakana" or "hiragana-iroha" or "katakana-iroha"
            or "cjk-decimal" or "cjk-heavenly-stem" or "cjk-earthly-branch" => "、",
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

    private static CounterStyleRule? PredefinedAdditiveStyleFor(string name) => name switch
    {
        "armenian" or "upper-armenian" => PredefinedAdditiveCounterStyles.Armenian,
        "lower-armenian" => PredefinedAdditiveCounterStyles.LowerArmenian,
        "georgian" => PredefinedAdditiveCounterStyles.Georgian,
        "hebrew" => PredefinedAdditiveCounterStyles.Hebrew,
        _ => null,
    };

    private string FixedOrdinal(int value, string symbols, int depth)
        => value >= 1 && value <= symbols.Length
            ? symbols[value - 1].ToString()
            : RenderCore("cjk-decimal", value, depth + 1);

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

    private string Roman(int n, bool upper, int depth)
    {
        // §7.2: roman covers 1..3999; outside that range fall back to decimal.
        if (n is < 1 or > 3999)
        {
            return RenderCore("decimal", n, depth + 1);
        }

        var sb = new StringBuilder();
        foreach (var (value, up, low) in RomanTable)
        {
            while (n >= value)
            {
                sb.Append(upper ? up : low);
                n -= value;
            }
        }
        return sb.ToString();
    }

    private string AlphabeticLetters(int n, string symbols, int depth)
    {
        if (n < 1)
        {
            return RenderCore("decimal", n, depth + 1);
        }

        var sb = new StringBuilder();
        var count = symbols.Length;
        while (n > 0)
        {
            n--;
            sb.Insert(0, symbols[n % count]);
            n /= count;
        }
        return sb.ToString();
    }
}
