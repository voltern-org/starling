// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>Intl Locale Info: the <c>firstDayOfWeek</c> option and getter
/// and the <c>get*</c> info methods of Intl.Locale.prototype. The region and
/// locale tables come from IntlObj.LocaleData.cs.</summary>
public static partial class IntlObj
{
    /// <summary>Every collation that Intl.Collator supports for some
    /// language, sorted; see CollationSupportedFor.</summary>
    private static readonly string[] KnownCollations =
        ["big5han", "dict", "emoji", "eor", "gb2312", "phonebk", "pinyin", "stroke", "zhuyin"];

    private static readonly string[] WeekdayKeywords = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    private static readonly FrozenDictionary<string, int> FirstDayByRegion =
        ParseRegionTable(CldrFirstDayByRegion, v => int.Parse(v, CultureInfo.InvariantCulture));

    private static readonly FrozenDictionary<string, int[]> WeekendByRegion =
        ParseRegionTable(CldrWeekendByRegion, v => Array.ConvertAll(v.Split(','), d => int.Parse(d, CultureInfo.InvariantCulture)));

    private static readonly FrozenDictionary<string, string> HourCycleByRegion =
        ParseRegionTable(CldrHourCycleByRegion, v => v);

    private static readonly FrozenDictionary<string, string[]> CalendarsByRegion =
        ParseRegionTable(CldrCalendarsByRegion, v => v.Split(','));

    private static readonly FrozenDictionary<string, string> NumberingSystemByLocale =
        ParseRegionTable(CldrNumberingSystemByLocale, v => v);

    private static readonly FrozenDictionary<string, string> NativeNumberingSystemByLocale =
        ParseRegionTable(CldrNativeNumberingSystemByLocale, v => v);

    private static readonly FrozenSet<string> RtlScripts = CldrRtlScripts.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> LtrScripts = CldrLtrScripts.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Reads a generated "key:value key:value" table.</summary>
    private static FrozenDictionary<string, T> ParseRegionTable<T>(string data, Func<string, T> parse)
    {
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var entry in data.Split(' '))
        {
            var sep = entry.IndexOf(':', StringComparison.Ordinal);
            map[entry[..sep]] = parse(entry[(sep + 1)..]);
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>WeekdayToString, then the <c>type</c> production check for
    /// the <c>fw</c> keyword. Null when the option is absent.</summary>
    private static string? GetFirstDayOfWeekOption(JsRealm realm, JsObject? options)
    {
        var fw = GetOptionEnum(realm, options, "firstDayOfWeek", null, null);
        if (fw is null)
        {
            return null;
        }

        fw = fw switch
        {
            "0" or "7" => "sun",
            "1" => "mon",
            "2" => "tue",
            "3" => "wed",
            "4" => "thu",
            "5" => "fri",
            "6" => "sat",
            _ => fw,
        };
        if (!IsWellFormedNumberingSystem(fw))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid firstDayOfWeek: \"{fw}\""));
        }

        return fw.ToLowerInvariant();
    }

    private static void InstallLocaleInfo(JsRealm realm, JsObject proto)
    {
        proto.DefineOwnProperty("firstDayOfWeek", PropertyDescriptor.Accessor(
            new JsNativeFunction(realm, "get firstDayOfWeek", 0, (thisV, _) =>
            {
                var fw = RequireLocale(realm, thisV).Id.UKeywordValue("fw");
                return fw is null ? JsValue.Undefined : JsValue.String(fw);
            }),
            null));

        void Method(string name, Func<IntlLocaleObject, JsValue> body)
            => IntrinsicHelpers.DefineMethod(realm, proto, name, 0, (thisV, _) => body(RequireLocale(realm, thisV)));

        Method("getCalendars", loc => MakeStringArray(realm, KeywordOr(loc, "ca", () => CalendarsFor(loc))));
        Method("getCollations", loc => MakeStringArray(realm, KeywordOr(loc, "co", () => CollationsFor(loc.Id.Language))));
        Method("getHourCycles", loc => MakeStringArray(realm, KeywordOr(loc, "hc", () => [HourCycleFor(loc)])));
        Method("getNumberingSystems", loc => MakeStringArray(realm, KeywordOr(loc, "nu", () => NumberingSystemsFor(loc.Id))));
        Method("getTimeZones", loc =>
        {
            if (loc.Id.Region is not { } region)
            {
                return JsValue.Undefined;
            }

            return MakeStringArray(realm, IntlTimeZoneData.ZonesForRegion(region) ?? []);
        });
        Method("getTextInfo", loc =>
        {
            var info = realm.NewOrdinaryObject();
            info.Set("direction", TextDirectionOf(loc));
            return JsValue.Object(info);
        });
        Method("getWeekInfo", loc =>
        {
            var region = WeekDataRegionOf(loc);
            var firstDay = Array.IndexOf(WeekdayKeywords, loc.Id.UKeywordValue("fw") ?? "") + 1;
            if (firstDay == 0)
            {
                firstDay = FirstDayByRegion.GetValueOrDefault(region, 1);
            }

            int[] weekend = WeekendByRegion.TryGetValue(region, out var days) ? days : [6, 7];
            var weekendArray = new JsArray(realm);
            foreach (var day in weekend)
            {
                weekendArray.Push(JsValue.Number(day));
            }

            var info = realm.NewOrdinaryObject();
            info.Set("firstDay", JsValue.Number(firstDay));
            info.Set("weekend", JsValue.Object(weekendArray));
            return JsValue.Object(info);
        });
    }

    /// <summary>The <c>If loc.[[X]] is not undefined</c> step of
    /// CalendarsOfLocale and its siblings: a present keyword, even an empty
    /// one, is the only entry.</summary>
    private static IReadOnlyList<string> KeywordOr(IntlLocaleObject loc, string key, Func<IReadOnlyList<string>> fallback)
    {
        var value = loc.Id.UKeywordValue(key);
        return value is null ? fallback() : [value];
    }

    /// <summary>ECMA-402 CanonicalUnicodeSubdivision: the canonical region
    /// of an <c>rg</c> or <c>sd</c> value, or null.</summary>
    private static string? CanonicalUnicodeSubdivision(UnicodeLocaleId id, string key)
    {
        var subdivision = id.UKeywordValue(key);
        if (string.IsNullOrEmpty(subdivision))
        {
            return null;
        }

        // unicode_subdivision_id = unicode_region_subtag (alpha{2} | digit{3})
        // followed by alphanum{1,4}.
        var regionLength = char.IsAsciiDigit(subdivision[0]) ? 3 : 2;
        if (subdivision.Length <= regionLength || subdivision.Length > regionLength + 4)
        {
            return null;
        }

        for (var i = 0; i < subdivision.Length; i++)
        {
            var c = subdivision[i];
            var valid = i >= regionLength ? char.IsAsciiLetterOrDigit(c)
                : regionLength == 3 ? char.IsAsciiDigit(c) : char.IsAsciiLetter(c);
            if (!valid)
            {
                return null;
            }
        }

        var regionLocale = CanonicalizeLocaleTag("und-" + subdivision[..regionLength]);
        return TryParseUnicodeLocaleId(regionLocale, out var parsed) ? parsed.Region : null;
    }

    /// <summary>ECMA-402 RegionPreference: the region subtag, else the
    /// <c>sd</c> region, else the likely region, else 001; plus the
    /// <c>rg</c> override.</summary>
    private static (string Region, string? RegionOverride) RegionPreferenceOf(UnicodeLocaleId id)
    {
        var region = id.Region
            ?? CanonicalUnicodeSubdivision(id, "sd")
            ?? AddLikelySubtags(id.Language, id.Script, null).Region
            ?? "001";
        return (region, CanonicalUnicodeSubdivision(id, "rg"));
    }

    /// <summary>The preferredRegions list of CalendarsOfLocale and
    /// HourCyclesOfLocale.</summary>
    private static string[] PreferredRegionsOf(UnicodeLocaleId id)
    {
        var (region, regionOverride) = RegionPreferenceOf(id);
        return regionOverride is null ? [region] : [regionOverride, region];
    }

    /// <summary>ECMA-402 CalendarsOfLocale after the keyword step. CLDR has
    /// calendar preference data only per region.</summary>
    private static string[] CalendarsFor(IntlLocaleObject loc)
    {
        foreach (var region in PreferredRegionsOf(loc.Id))
        {
            if (CalendarsByRegion.TryGetValue(region, out var calendars))
            {
                return calendars;
            }
        }

        return [DefaultCalendar];
    }

    /// <summary>ECMA-402 HourCyclesOfLocale after the keyword step:
    /// language-region time data, then region time data, for each preferred
    /// region.</summary>
    private static string HourCycleFor(IntlLocaleObject loc)
    {
        foreach (var region in PreferredRegionsOf(loc.Id))
        {
            if (HourCycleByRegion.TryGetValue(loc.Id.Language + "-" + region, out var hc)
                || HourCycleByRegion.TryGetValue(region, out hc))
            {
                return hc;
            }
        }

        return "h23";
    }

    /// <summary>The lookupRegion of ECMA-402 WeekInfoOfLocale.</summary>
    private static string WeekDataRegionOf(IntlLocaleObject loc)
    {
        static bool HasWeekData(string region)
            => FirstDayByRegion.ContainsKey(region) || WeekendByRegion.ContainsKey(region);

        var (region, regionOverride) = RegionPreferenceOf(loc.Id);
        if (regionOverride is not null && HasWeekData(regionOverride))
        {
            return regionOverride;
        }

        return HasWeekData(region) ? region : "001";
    }

    /// <summary>ECMA-402 TextDirectionOfLocale: undefined when the likely
    /// script is unknown or script metadata gives no direction.</summary>
    private static JsValue TextDirectionOf(IntlLocaleObject loc)
    {
        var script = loc.Id.Script ?? AddLikelySubtags(loc.Id.Language, null, loc.Id.Region).Script;
        if (script is null)
        {
            return JsValue.Undefined;
        }

        if (RtlScripts.Contains(script))
        {
            return JsValue.String("rtl");
        }

        return LtrScripts.Contains(script) ? JsValue.String("ltr") : JsValue.Undefined;
    }

    /// <summary>NumberingSystemsOfLocale as amended by ecma402 PR #1074: the
    /// default numbering system, then the native one when it differs and
    /// Intl.NumberFormat supports it.</summary>
    private static string[] NumberingSystemsFor(UnicodeLocaleId id)
    {
        var defaultNu = DefaultNumberingSystemFor(id);
        var nativeNu = LookupByLocale(NativeNumberingSystemByLocale, id) ?? DefaultNumberingSystem;
        return nativeNu != defaultNu && NumberingSystemDigits.ContainsKey(nativeNu) ? [defaultNu, nativeNu] : [defaultNu];
    }

    private static string DefaultNumberingSystemFor(UnicodeLocaleId id)
        => LookupByLocale(NumberingSystemByLocale, id) ?? DefaultNumberingSystem;

    /// <summary>Looks up language-script-region, language-script,
    /// language-region, then language.</summary>
    private static string? LookupByLocale(FrozenDictionary<string, string> table, UnicodeLocaleId id)
    {
        var language = id.Language;
        var script = id.Script;
        var region = id.Region;
        string?[] candidates =
        [
            script is not null && region is not null ? language + "-" + script + "-" + region : null,
            script is not null ? language + "-" + script : null,
            region is not null ? language + "-" + region : null,
            language,
        ];
        foreach (var candidate in candidates)
        {
            if (candidate is not null && table.TryGetValue(candidate, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static List<string> CollationsFor(string language)
    {
        var result = new List<string>();
        foreach (var co in KnownCollations)
        {
            if (CollationSupportedFor(language, co))
            {
                result.Add(co);
            }
        }

        return result;
    }
}
