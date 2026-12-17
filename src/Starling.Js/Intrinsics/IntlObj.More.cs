using System.Collections.Frozen;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-402 Intl.ListFormat (§14), Intl.PluralRules (§17), and Intl.RelativeTimeFormat (§18).</summary>
public static partial class IntlObj
{
    /// <summary>GetOptionsObject (§10.1.4): undefined becomes an absent bag,
    /// non-objects are a TypeError.</summary>
    private static JsObject? GetOptionsObject(JsRealm realm, JsValue options)
    {
        if (options.IsUndefined)
        {
            return null;
        }

        if (!options.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("options must be an object or undefined"));
        }

        return options.AsObject;
    }

    // =====================================================================
    //                          Intl.ListFormat
    // =====================================================================

    private readonly record struct ListPatterns(string Two, string Middle, string End);

    private sealed class IntlListFormatObject(JsObject prototype, string locale, string type, string style) : JsObject(prototype)
    {
        public string Locale { get; } = locale;
        public string Type { get; } = type;
        public string Style { get; } = style;
        public ListPatterns Patterns { get; } = ListPatternsFor(locale, type, style);
    }

    private static ListPatterns ListPatternsFor(string locale, string type, string style)
    {
        var lang = LanguageOf(locale);
        var narrow = style == "narrow";
        var comma = new ListPatterns(", ", ", ", ", ");
        var space = new ListPatterns(" ", " ", " ");
        var traditional = lang == "zh" && LocaleGroup(locale) == "zh-Hant";
        if (traditional && type == "unit" && !narrow)
        {
            return space;
        }

        if (type == "unit" && UnitListPatternsByLocale.TryGetValue((lang, style), out var unitPatterns))
        {
            return unitPatterns;
        }

        // CLDR 49 listPatterns. Most locales share a pair and end separator.
        var or = type == "disjunction";
        if (type == "unit")
        {
            return lang switch
            {
                "ar" => narrow ? new(" و", " و", " و") : new(" و", "، و", "، و"),
                "fa" => narrow ? space : new(style == "short" ? "،\u200f " : " و ", "،\u200f ", "، و "),
                "ja" => narrow ? new("", "", "") : space,
                "ko" or "ru" or "tr" => space,
                "th" => narrow ? space : new(style == "long" ? " และ " : " ", " ", " และ "),
                "fr" or "it" or "pt" when narrow => space,
                "nl" when style != "long" => comma,
                "fr" or "it" or "pt" or "nl" or "pl" or "sl" => ListPatternsFor(locale, "conjunction", "long"),
                _ => narrow ? space : comma,
            };
        }

        if (!or && narrow && lang is "en" or "fr" or "nl" or "pt" or "ru" or "sv" or "tr")
        {
            return comma;
        }

        static ListPatterns Join(string separator) => new(separator, ", ", separator);
        return lang switch
        {
            "ar" => or ? new(" أو ", " أو ", " أو ") : new(" و", " و", " و"),
            "de" => Join(or ? " oder " : " und "),
            "en" when locale is "en-GB" or "en-AU" or "en-IN" => Join(or ? " or " : " and "),
            "es" => Join(or ? " o " : " y "),
            "fa" when !or && narrow => new("،\u200f ", "،\u200f ", "،\u200f "),
            "fa" => new(or ? " یا " : " و ", "،\u200f ", or ? "، یا " : "، و "),
            "fr" => Join(or ? " ou " : " et "),
            "gv" when !or => comma,
            "it" => Join(or ? " o " : " e "),
            "ja" => or ? new("または", "、", "、または") : new("、", "、", "、"),
            "ko" => Join(or ? " 또는 " : " 및 "),
            "nl" => Join(or ? " of " : style == "short" ? " & " : " en "),
            "pl" => Join(or ? " lub " : " i "),
            "pt" => Join(or ? " ou " : " e "),
            "ru" or "sr" => Join(or ? " или " : " и "),
            "sl" => Join(or ? " ali " : " in "),
            "sv" => Join(or ? " eller " : " och "),
            "th" => or ? new(style == "long" ? " หรือ " : "หรือ", ", ", " หรือ ") : new("และ", " ", " และ"),
            "tr" => Join(or ? " veya " : " ve "),
            "zh" when !or && narrow => new("、", "、", traditional ? "和" : "、"),
            "zh" => or ? new("或", "、", "或") : new("和", "、", "和"),
            _ when or => new(" or ", ", ", ", or "),
            _ when style == "short" => new(" & ", ", ", ", & "),
            _ => new(" and ", ", ", ", and "),
        };
    }

    private static void InstallListFormat(JsRealm realm, JsObject intl)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, "ListFormat", 0, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor Intl.ListFormat requires 'new'"));
            }

            var locale = ResolveLocale(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var options = GetOptionsObject(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
            _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
            var type = GetOptionEnum(realm, options, "type", ["conjunction", "disjunction", "unit"], "conjunction")!;
            var style = GetOptionEnum(realm, options, "style", ["long", "short", "narrow"], "long")!;
            var instProto = IntlPrototypeFor(realm, newTarget, "ListFormat", proto);
            return JsValue.Object(new IntlListFormatObject(instProto, StripExtensions(locale.Name), type, style));
        }, isConstructor: true);
        WireIntlCtor(realm, intl, ctor, proto, "ListFormat", "Intl.ListFormat", IsAvailableLocale);

        IntrinsicHelpers.DefineMethod(realm, proto, "format", 1, (thisV, args) =>
        {
            var lf = RequireListFormat(realm, thisV);
            var items = StringListFrom(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var patterns = lf.Patterns;
            var sb = new System.Text.StringBuilder(32);
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(SeparatorBefore(patterns, items.Count, i));
                }

                sb.Append(items[i]);
            }

            return JsValue.String(sb.ToString());
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "formatToParts", 1, (thisV, args) =>
        {
            var lf = RequireListFormat(realm, thisV);
            var items = StringListFrom(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var patterns = lf.Patterns;
            var parts = new JsArray(realm);
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    var separator = SeparatorBefore(patterns, items.Count, i);
                    if (separator.Length != 0)
                    {
                        parts.Push(MakePart(realm, "literal", separator));
                    }
                }

                parts.Push(MakePart(realm, "element", items[i]));
            }

            return JsValue.Object(parts);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "resolvedOptions", 0, (thisV, _) =>
        {
            var lf = RequireListFormat(realm, thisV);
            var o = realm.NewOrdinaryObject();
            o.Set("locale", JsValue.String(lf.Locale));
            o.Set("type", JsValue.String(lf.Type));
            o.Set("style", JsValue.String(lf.Style));
            return JsValue.Object(o);
        });
    }

    private static IntlListFormatObject RequireListFormat(JsRealm realm, JsValue thisV)
        => thisV.IsObject && thisV.AsObject is IntlListFormatObject lf
            ? lf
            : throw new JsThrow(realm.NewTypeError("Intl.ListFormat method called on incompatible receiver"));

    private static string SeparatorBefore(ListPatterns patterns, int count, int i)
    {
        if (count == 2)
        {
            return patterns.Two;
        }

        return i == count - 1 ? patterns.End : patterns.Middle;
    }

    /// <summary>§13.5.3 StringListFromIterable — every element must already be
    /// a String; a non-string closes the iterator and throws a TypeError.</summary>
    private static List<string> StringListFrom(JsRealm realm, JsValue iterable)
    {
        var result = new List<string>();
        if (iterable.IsUndefined)
        {
            return result;
        }

        var vm = realm.ActiveVm;
        var record = AbstractOperations.GetIterator(realm, vm, iterable);
        while (true)
        {
            var step = AbstractOperations.IteratorNext(realm, vm, record);
            if (AbstractOperations.IteratorComplete(vm, step))
            {
                break;
            }

            var v = AbstractOperations.IteratorValue(vm, step);
            if (!v.IsString)
            {
                AbstractOperations.IteratorClose(vm, record, isThrowing: true);
                throw new JsThrow(realm.NewTypeError("Iterable yielded a non-string value in Intl.ListFormat.format"));
            }

            result.Add(v.AsString);
        }

        return result;
    }

    // =====================================================================
    //                          Intl.PluralRules
    // =====================================================================

    private sealed record IntlPluralRulesState(string Locale, string Type, string Notation, string? CompactDisplay, DigitOptions Digits)
    {
        public string Language { get; } = LanguageOf(Locale);
    }

    private sealed class IntlPluralRulesObject(JsObject prototype, IntlPluralRulesState state) : JsObject(prototype)
    {
        public IntlPluralRulesState State { get; } = state;
    }

    private static readonly FrozenDictionary<string, string[]> PluralCategoriesByLanguage = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ar"] = ["zero", "one", "two", "few", "many", "other"],
        ["en"] = ["one", "other"],
        ["es"] = ["one", "many", "other"],
        ["fa"] = ["one", "other"],
        ["fr"] = ["one", "many", "other"],
        ["it"] = ["one", "many", "other"],
        ["pt"] = ["one", "many", "other"],
        ["sr"] = ["one", "few", "other"],
        ["gv"] = ["one", "two", "few", "many", "other"],
        ["ko"] = ["other"],
        ["ja"] = ["other"],
        ["zh"] = ["other"],
        ["th"] = ["other"],
        ["pl"] = ["one", "few", "many", "other"],
        ["ru"] = ["one", "few", "many", "other"],
        ["sl"] = ["one", "two", "few", "other"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static void InstallPluralRules(JsRealm realm, JsObject intl)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, "PluralRules", 0, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor Intl.PluralRules requires 'new'"));
            }

            var requested = ReadRequestedLocales(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var options = ReadOptionsObject(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
            _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
            var type = GetOptionEnum(realm, options, "type", ["cardinal", "ordinal"], "cardinal")!;
            var notation = GetOptionEnum(realm, options, "notation", ["standard", "compact", "scientific", "engineering"], "standard")!;
            var compactDisplay = GetOptionEnum(realm, options, "compactDisplay", ["short", "long"], "short")!;

            var digits = SetNumberFormatDigitOptions(realm, options, 0, 3, notation);

            var locale = DefaultLocale;
            foreach (var tag in requested)
            {
                if (TryCreateLocale(tag, out var loc))
                {
                    locale = StripExtensions(loc.Name);
                    break;
                }
            }

            var state = new IntlPluralRulesState(locale, type, notation, notation == "compact" ? compactDisplay : null, digits);
            var instProto = IntlPrototypeFor(realm, newTarget, "PluralRules", proto);
            return JsValue.Object(new IntlPluralRulesObject(instProto, state));
        }, isConstructor: true);
        WireIntlCtor(realm, intl, ctor, proto, "PluralRules", "Intl.PluralRules", IsAvailableLocale);

        IntrinsicHelpers.DefineMethod(realm, proto, "select", 1, (thisV, args) =>
        {
            var pr = RequirePluralRules(realm, thisV);
            var n = ToIntlMathematicalValue(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            return JsValue.String(ResolvePlural(pr.State, n).Category);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "selectRange", 2, (thisV, args) =>
        {
            var pr = RequirePluralRules(realm, thisV);
            var a = args.Length > 0 ? args[0] : JsValue.Undefined;
            var b = args.Length > 1 ? args[1] : JsValue.Undefined;
            if (a.IsUndefined || b.IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("Intl.PluralRules.prototype.selectRange requires two arguments"));
            }

            var x = ToIntlMathematicalValue(realm, a);
            var y = ToIntlMathematicalValue(realm, b);
            if (x.IsNaN || y.IsNaN)
            {
                throw new JsThrow(realm.NewRangeError("Invalid number for Intl.PluralRules"));
            }

            var start = ResolvePlural(pr.State, x);
            var end = ResolvePlural(pr.State, y);
            return JsValue.String(start.Integer == end.Integer && start.Fraction == end.Fraction
                ? start.Category
                : SelectPluralRange(pr.State.Language, start.Category, end.Category));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "resolvedOptions", 0, (thisV, _) =>
        {
            var st = RequirePluralRules(realm, thisV).State;
            var o = realm.NewOrdinaryObject();
            o.Set("locale", JsValue.String(st.Locale));
            o.Set("type", JsValue.String(st.Type));
            o.Set("notation", JsValue.String(st.Notation));
            if (st.CompactDisplay is not null)
            {
                o.Set("compactDisplay", JsValue.String(st.CompactDisplay));
            }

            SetResolvedDigits(o, st.Digits);
            var cats = new JsArray(realm);
            var categories = PluralCategoriesByLanguage.GetValueOrDefault(st.Language) ?? ["one", "other"];
            if (st.Type == "ordinal")
            {
                categories = st.Language switch
                {
                    "en" => ["one", "two", "few", "other"],
                    "fr" or "es" or "sv" => ["one", "other"],
                    "it" => ["many", "other"],
                    _ => ["other"],
                };
            }

            foreach (var c in categories)
            {
                cats.Push(JsValue.String(c));
            }

            o.Set("pluralCategories", JsValue.Object(cats));
            SetResolvedRounding(o, st.Digits);
            return JsValue.Object(o);
        });
    }

    private static IntlPluralRulesObject RequirePluralRules(JsRealm realm, JsValue thisV)
        => thisV.IsObject && thisV.AsObject is IntlPluralRulesObject pr
            ? pr
            : throw new JsThrow(realm.NewTypeError("Intl.PluralRules method called on incompatible receiver"));

    private static (string Category, string Integer, string Fraction) ResolvePlural(IntlPluralRulesState st, DecimalNum n)
    {
        if (!n.IsFinite)
        {
            return ("other", n.IsNaN ? "NaN" : n.Negative ? "-∞" : "∞", "");
        }

        var digits = FormatNumericToString(st.Digits, n);
        return (SelectPluralFor(st, digits.Int, digits.Frac), digits.Int, digits.Frac);
    }

    private static string SelectPluralRange(string language, string start, string end) => language switch
    {
        "ru" or "sr" => end,
        "sl" => end == "one" ? "few" : end,
        "fr" or "pt" when start == "one" && end == "one" => "one",
        "de" or "it" or "nl" or "fa" or "tr" when start == "other" && end == "one" => "one",
        "pl" when start is "many" or "other" && end == "one" => "one",
        "ar" when start == "zero" && end is "one" or "two" => "zero",
        "ar" or "pl" when end is "few" or "many" => end,
        _ => "other",
    };

    private static string SelectPluralFor(IntlPluralRulesState st, string integer, string fraction)
    {
        // CLDR distinguishes numeric equality (n) from visible fraction digits (v).
        // Read suffixes directly to preserve the low digits of large integers.
        var whole = fraction.AsSpan().IndexOfAnyExcept('0') < 0;
        var visible = fraction.Length != 0;
        var mod10 = integer[^1] - '0';
        var mod100 = integer.Length > 1 ? (integer[^2] - '0') * 10 + mod10 : mod10;
        if (st.Type == "ordinal")
        {
            if (!whole)
            {
                return "other";
            }

            return st.Language switch
            {
                "en" when mod10 == 1 && mod100 != 11 => "one",
                "en" when mod10 == 2 && mod100 != 12 => "two",
                "en" when mod10 == 3 && mod100 != 13 => "few",
                "fr" when integer == "1" => "one",
                "es" when mod10 is 1 or 3 && mod100 != 11 => "one",
                "sv" when mod10 is 1 or 2 && mod100 is not (11 or 12) => "one",
                "it" when integer is "8" or "11" or "80" or "800" => "many",
                _ => "other",
            };
        }

        return st.Language switch
        {
            "ja" or "ko" or "th" or "zh" => "other",
            "sr" => UnitPluralCategory("sr", integer, fraction),
            "ar" when !whole => "other",
            "ar" when integer == "0" => "zero",
            "ar" when integer == "1" => "one",
            "ar" when integer == "2" => "two",
            "ar" => mod100 switch { >= 11 => "many", >= 3 => "few", _ => "other" },
            "gv" when visible => "many",
            "gv" => mod10 switch { 1 => "one", 2 => "two", _ => mod100 % 20 == 0 ? "few" : "other" },
            "sl" when visible => "few",
            "sl" => mod100 switch { 1 => "one", 2 => "two", 3 or 4 => "few", _ => "other" },
            "pl" => SelectPluralPl(integer, fraction),
            "ru" when visible => "other",
            "ru" when mod10 == 1 && mod100 != 11 => "one",
            "ru" => mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14) ? "few" : "many",
            "fa" => integer == "0" || (whole && integer == "1") ? "one" : "other",
            "fr" or "es" or "pt" or "it" when integer.Length > 6 &&
                (st.Notation == "compact" || (!visible && integer.EndsWith("000000", StringComparison.Ordinal))) => "many",
            "fr" or "pt" when st.Locale != "pt-PT" => integer is "0" or "1" ? "one" : "other",
            "es" or "tr" => whole && integer == "1" ? "one" : "other",
            _ => !visible && integer == "1" ? "one" : "other",
        };
    }

    private static string SelectPluralPl(string integer, string fraction)
    {
        if (fraction.Length != 0)
        {
            return "other";
        }

        if (integer == "1")
        {
            return "one";
        }

        return integer[^1] is >= '2' and <= '4' && (integer.Length == 1 || integer[^2] != '1') ? "few" : "many";
    }

    // =====================================================================
    //                       Intl.RelativeTimeFormat
    // =====================================================================

    private sealed class IntlRelativeTimeFormatObject(
        JsObject prototype, string locale, System.Globalization.CultureInfo culture, string numberingSystem,
        string style, string numeric) : JsObject(prototype)
    {
        public string Locale { get; } = locale;
        public System.Globalization.CultureInfo Culture { get; } = culture;
        public string NumberingSystem { get; } = numberingSystem;
        public string Style { get; } = style;
        public string Numeric { get; } = numeric;
    }

    private static readonly string[] RtfUnits =
        ["year", "quarter", "month", "week", "day", "hour", "minute", "second"];

    // (one, few, many) unit nouns per style for pl; (one, other) for en.
    private static readonly FrozenDictionary<string, (string One, string Few, string Many, string Other)[]> PlRtfUnits =
        new Dictionary<string, (string One, string Few, string Many, string Other)[]>(StringComparer.Ordinal)
        {
            // year, quarter, month, week, day, hour, minute, second — long, short, narrow.
            ["long"] =
            [
                ("rok", "lata", "lat", "roku"), ("kwartał", "kwartały", "kwartałów", "kwartału"),
                ("miesiąc", "miesiące", "miesięcy", "miesiąca"), ("tydzień", "tygodnie", "tygodni", "tygodnia"),
                ("dzień", "dni", "dni", "dnia"), ("godzinę", "godziny", "godzin", "godziny"),
                ("minutę", "minuty", "minut", "minuty"), ("sekundę", "sekundy", "sekund", "sekundy"),
            ],
            ["short"] =
            [
                ("rok", "lata", "lat", "roku"), ("kw.", "kw.", "kw.", "kw."), ("mies.", "mies.", "mies.", "mies."),
                ("tydz.", "tyg.", "tyg.", "tyg."), ("dzień", "dni", "dni", "dnia"), ("godz.", "godz.", "godz.", "godz."),
                ("min", "min", "min", "min"), ("sek.", "sek.", "sek.", "sek."),
            ],
            ["narrow"] =
            [
                ("rok", "lata", "lat", "roku"), ("kw.", "kw.", "kw.", "kw."), ("mies.", "mies.", "mies.", "mies."),
                ("tydz.", "tyg.", "tyg.", "tyg."), ("dzień", "dni", "dni", "dnia"), ("g.", "g.", "g.", "g."),
                ("min", "min", "min", "min"), ("s", "s", "s", "s"),
            ],
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, (string One, string Other)[]> EnRtfUnits =
        new Dictionary<string, (string One, string Other)[]>(StringComparer.Ordinal)
        {
            ["long"] =
            [
                ("year", "years"), ("quarter", "quarters"), ("month", "months"), ("week", "weeks"),
                ("day", "days"), ("hour", "hours"), ("minute", "minutes"), ("second", "seconds"),
            ],
            ["short"] =
            [
                ("yr.", "yr."), ("qtr.", "qtrs."), ("mo.", "mo."), ("wk.", "wk."),
                ("day", "days"), ("hr.", "hr."), ("min.", "min."), ("sec.", "sec."),
            ],
            ["narrow"] =
            [
                ("yr.", "yr."), ("qtr.", "qtrs."), ("mo.", "mo."), ("wk.", "wk."),
                ("day", "days"), ("hr.", "hr."), ("min.", "min."), ("sec.", "sec."),
            ],
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static void InstallRelativeTimeFormat(JsRealm realm, JsObject intl)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, "RelativeTimeFormat", 0, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor Intl.RelativeTimeFormat requires 'new'"));
            }

            var requested = ReadRequestedLocales(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var options = ReadOptionsObject(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
            _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
            var nuOption = GetOptionEnum(realm, options, "numberingSystem", null, null);
            if (nuOption is not null)
            {
                if (!IsWellFormedNumberingSystem(nuOption))
                {
                    throw new JsThrow(realm.NewRangeError($"Invalid numberingSystem: \"{nuOption}\""));
                }

                nuOption = nuOption.ToLowerInvariant();
            }

            var (localeName, culture, nu) = ResolveNumberLocale(requested, nuOption);
            var style = GetOptionEnum(realm, options, "style", ["long", "short", "narrow"], "long")!;
            var numeric = GetOptionEnum(realm, options, "numeric", ["always", "auto"], "always")!;
            var instProto = IntlPrototypeFor(realm, newTarget, "RelativeTimeFormat", proto);
            return JsValue.Object(new IntlRelativeTimeFormatObject(instProto, localeName, culture, nu, style, numeric));
        }, isConstructor: true);
        WireIntlCtor(realm, intl, ctor, proto, "RelativeTimeFormat", "Intl.RelativeTimeFormat", IsAvailableLocale);

        IntrinsicHelpers.DefineMethod(realm, proto, "format", 2, (thisV, args) =>
        {
            var rtf = RequireRelativeTimeFormat(realm, thisV);
            var (value, unit) = RtfArgs(realm, args);
            var parts = FormatRelativeParts(rtf, value, unit);
            var sb = new System.Text.StringBuilder(24);
            for (var i = 0; i < parts.Count; i++)
            {
                sb.Append(parts[i].Part.Value);
            }

            return JsValue.String(sb.ToString());
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "formatToParts", 2, (thisV, args) =>
        {
            var rtf = RequireRelativeTimeFormat(realm, thisV);
            var (value, unit) = RtfArgs(realm, args);
            var parts = FormatRelativeParts(rtf, value, unit);
            var arr = new JsArray(realm);
            for (var i = 0; i < parts.Count; i++)
            {
                var part = MakePart(realm, parts[i].Part.Type, parts[i].Part.Value).AsObject;
                if (parts[i].Unit is not null)
                {
                    part.Set("unit", JsValue.String(parts[i].Unit!));
                }

                arr.Push(JsValue.Object(part));
            }

            return JsValue.Object(arr);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "resolvedOptions", 0, (thisV, _) =>
        {
            var rtf = RequireRelativeTimeFormat(realm, thisV);
            var o = realm.NewOrdinaryObject();
            o.Set("locale", JsValue.String(rtf.Locale));
            o.Set("style", JsValue.String(rtf.Style));
            o.Set("numeric", JsValue.String(rtf.Numeric));
            o.Set("numberingSystem", JsValue.String(rtf.NumberingSystem));
            return JsValue.Object(o);
        });
    }

    private static IntlRelativeTimeFormatObject RequireRelativeTimeFormat(JsRealm realm, JsValue thisV)
        => thisV.IsObject && thisV.AsObject is IntlRelativeTimeFormatObject rtf
            ? rtf
            : throw new JsThrow(realm.NewTypeError("Intl.RelativeTimeFormat method called on incompatible receiver"));

    private static (double Value, string Unit) RtfArgs(JsRealm realm, JsValue[] args)
    {
        var raw = args.Length > 0 ? args[0] : JsValue.Undefined;
        var prim = AbstractOperations.ToPrimitive(realm.ActiveVm, raw, "number");
        if (prim.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a number"));
        }

        var value = JsValue.ToNumber(prim);
        var unitValue = args.Length > 1 ? args[1] : JsValue.Undefined;
        if (unitValue.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a string"));
        }

        var unitRaw = AbstractOperations.ToStringJs(realm.ActiveVm, unitValue);
        // §17.5.1 SingularRelativeTimeUnit — plural spellings are accepted.
        var unit = unitRaw.EndsWith('s') ? unitRaw[..^1] : unitRaw;
        if (Array.IndexOf(RtfUnits, unit) < 0)
        {
            throw new JsThrow(realm.NewRangeError($"Invalid unit argument for Intl.RelativeTimeFormat: '{unitRaw}'"));
        }

        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new JsThrow(realm.NewRangeError("Value out of range for Intl.RelativeTimeFormat"));
        }

        return (value, unit);
    }

    private static List<(NumPart Part, string? Unit)> FormatRelativeParts(IntlRelativeTimeFormatObject rtf, double value, string unit)
    {
        var result = new List<(NumPart, string?)>(6);
        var isPl = rtf.Locale.StartsWith("pl", StringComparison.Ordinal);
        var past = value < 0 || (value == 0 && double.IsNegative(value));

        if (rtf.Numeric == "auto" && !isPl && value == Math.Floor(value) && Math.Abs(value) <= 1)
        {
            // -0 selects the "0" entry like +0.
            var key = double.IsNegative(value) && value == 0 ? 0 : (int)value;
            var special = (unit, key) switch
            {
                ("day", -1) => "yesterday",
                ("day", 0) => "today",
                ("day", 1) => "tomorrow",
                ("second", 0) => "now",
                ("hour", 0) => "this hour",
                ("minute", 0) => "this minute",
                ("year" or "quarter" or "month" or "week", -1) => "last " + unit,
                ("year" or "quarter" or "month" or "week", 0) => "this " + unit,
                ("year" or "quarter" or "month" or "week", 1) => "next " + unit,
                _ => null,
            };
            if (special is not null)
            {
                result.Add((new NumPart("literal", special), null));
                return result;
            }
        }

        var numberState = RtfNumberState(rtf);
        var numberParts = PartitionNumberPattern(numberState, DecimalNum.FromDouble(Math.Abs(value)), toParts: true, out _, out var plural);
        var unitIndex = Array.IndexOf(RtfUnits, unit);
        string noun;
        if (isPl)
        {
            var forms = PlRtfUnits[rtf.Style][unitIndex];
            noun = plural switch
            {
                "one" => forms.One,
                "few" => forms.Few,
                "many" => forms.Many,
                _ => forms.Other,
            };
        }
        else
        {
            var forms = EnRtfUnits[rtf.Style][unitIndex];
            noun = plural == "one" ? forms.One : forms.Other;
        }

        var prefix = past ? (isPl ? "" : "") : (isPl ? "za " : "in ");
        var suffix = past ? (isPl ? " " + noun + " temu" : " " + noun + " ago") : " " + noun;
        if (prefix.Length > 0)
        {
            result.Add((new NumPart("literal", prefix), null));
        }

        for (var i = 0; i < numberParts.Count; i++)
        {
            result.Add((numberParts[i], unit));
        }

        result.Add((new NumPart("literal", suffix), null));
        return result;
    }

    private static NumberFormatState RtfNumberState(IntlRelativeTimeFormatObject rtf)
    {
        // pl (like many locales) sets minimumGroupingDigits=2, so 1000 has no
        // group separator while 10000 does.
        var grouping = rtf.Locale.StartsWith("pl", StringComparison.Ordinal) ? "min2" : "auto";
        return new NumberFormatState(
            rtf.Locale, ResolveNumberSymbols(rtf.Locale, rtf.Culture, grouping), rtf.NumberingSystem, "decimal", null, "symbol", "standard", null, "short",
            new DigitOptions(), "standard", "short", grouping, "auto");
    }

    // =====================================================================
    //                              Shared
    // =====================================================================

    /// <summary>BigInt.prototype.toLocaleString (ECMA-402 §20.2.1) — format
    /// through a NumberFormat built from the call's locales/options.</summary>
    internal static string FormatBigIntToLocaleString(JsRealm realm, System.Numerics.BigInteger value, JsValue[] args)
    {
        var state = CreateNumberFormatState(
            realm,
            args.Length > 0 ? args[0] : JsValue.Undefined,
            args.Length > 1 ? args[1] : JsValue.Undefined);
        return FormatNumberText(state, DecimalNum.FromBigInteger(value));
    }

    private static void WireIntlCtor(
        JsRealm realm, JsObject intl, JsNativeFunction ctor, JsObject proto, string name, string tag, Func<string, bool> isAvailableLocale)
    {
        ctor.SetPrototypeOf(realm.FunctionPrototype);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        IntrinsicHelpers.DefineMethod(realm, ctor, "supportedLocalesOf", 1,
            (_, args) => SupportedLocalesOf(realm, args, isAvailableLocale));
        DefineData(proto, "constructor", JsValue.Object(ctor));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String(tag), writable: false, enumerable: false, configurable: true));
        DefineData(intl, name, JsValue.Object(ctor));
    }

    private static JsObject? ReadOptionsObject(JsRealm realm, JsValue options)
    {
        if (options.IsUndefined)
        {
            return null;
        }

        return AbstractOperations.ToObject(realm, options);
    }

    private static JsValue MakePart(JsRealm realm, string type, string value)
    {
        var part = realm.NewOrdinaryObject();
        part.Set("type", JsValue.String(type));
        part.Set("value", JsValue.String(value));
        return JsValue.Object(part);
    }
}
