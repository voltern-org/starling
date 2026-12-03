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

    // Unicode scripts written right to left.
    private static readonly FrozenSet<string> RtlScripts = FrozenSet.Create(
        StringComparer.Ordinal, "Adlm", "Arab", "Hebr", "Mand", "Nkoo", "Rohg", "Samr", "Syrc", "Thaa", "Yezi");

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
        Method("getHourCycles", loc => MakeStringArray(realm, KeywordOr(loc, "hc", () => [DefaultHourCycleFor(loc)])));
        Method("getNumberingSystems", loc => MakeStringArray(realm, KeywordOr(loc, "nu", () => [DefaultNumberingSystemFor(loc)])));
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
            info.Set("direction", JsValue.String(RtlScripts.Contains(LikelyScriptOf(loc)) ? "rtl" : "ltr"));
            return JsValue.Object(info);
        });
        Method("getWeekInfo", loc =>
        {
            var region = LikelyRegionOf(loc);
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

    private static IReadOnlyList<string> KeywordOr(IntlLocaleObject loc, string key, Func<IReadOnlyList<string>> fallback)
    {
        var value = loc.Id.UKeywordValue(key);
        return string.IsNullOrEmpty(value) ? fallback() : [value];
    }

    private static string LikelyRegionOf(IntlLocaleObject loc)
        => loc.Id.Region ?? AddLikelySubtags(loc.Id.Language, loc.Id.Script, null).Region ?? "001";

    private static string LikelyScriptOf(IntlLocaleObject loc)
        => loc.Id.Script ?? AddLikelySubtags(loc.Id.Language, null, loc.Id.Region).Script ?? "Latn";

    private static string[] CalendarsFor(IntlLocaleObject loc)
        => CalendarsByRegion.TryGetValue(LikelyRegionOf(loc), out var calendars) ? calendars : [DefaultCalendar];

    private static string DefaultHourCycleFor(IntlLocaleObject loc)
        => HourCycleByRegion.GetValueOrDefault(LikelyRegionOf(loc), "h23");

    private static string DefaultNumberingSystemFor(IntlLocaleObject loc)
    {
        var language = loc.Id.Language;
        var script = loc.Id.Script;
        var region = loc.Id.Region;
        string?[] candidates =
        [
            script is not null && region is not null ? language + "-" + script + "-" + region : null,
            script is not null ? language + "-" + script : null,
            region is not null ? language + "-" + region : null,
            language,
        ];
        foreach (var candidate in candidates)
        {
            if (candidate is not null && NumberingSystemByLocale.TryGetValue(candidate, out var nu))
            {
                return nu;
            }
        }

        return DefaultNumberingSystem;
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
