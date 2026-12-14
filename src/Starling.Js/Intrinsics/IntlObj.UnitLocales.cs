// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;

namespace Starling.Js.Intrinsics;

/// <summary>The CLDR number symbols, unit list patterns and duration unit
/// patterns of the locales that IntlObj.LocaleData.cs carries in full.
/// DurationFormat supports exactly these locales and en, so everything it
/// prints comes from the locale's own data.</summary>
public static partial class IntlObj
{
    private readonly record struct UnitLocaleNumbers(string Decimal, string Group, int MinimumGrouping, string TimeSeparator);

    private readonly record struct UnitPatterns(string One, string Few, string Other);

    private static readonly FrozenDictionary<string, UnitLocaleNumbers> UnitLocaleNumbersByLocale = ParseUnitLocaleTable(
        CldrUnitLocaleNumbers, static f => (f[0], new UnitLocaleNumbers(f[1], f[2], int.Parse(f[3], CultureInfo.InvariantCulture), f[4])));

    private static readonly FrozenDictionary<(string Language, string Style), ListPatterns> UnitListPatternsByLocale =
        ParseUnitLocaleTable(CldrUnitListPatterns, static f => ((f[0], f[1]), new ListPatterns(f[2], f[3], f[4])));

    private static readonly FrozenDictionary<(string Language, string Unit, string Display), UnitPatterns> DurationUnitPatternsByKey =
        ParseUnitLocaleTable(CldrDurationUnitPatterns, static f => ((f[0], f[1], f[2]), new UnitPatterns(f[3], f[4], f[5])));

    private static readonly FrozenSet<string> DurationFormatLocales =
        UnitLocaleNumbersByLocale.Keys.Append("en").ToFrozenSet(StringComparer.Ordinal);

    // These generated tables have five or six fields per row. Keep the individual keys for lookup.
    private static FrozenDictionary<TKey, T> ParseUnitLocaleTable<TKey, T>(string data,
        Func<ReadOnlySpan<string>, (TKey Key, T Value)> parse) where TKey : notnull
    {
        var map = new Dictionary<TKey, T>();
        var fields = new string[6];
        var source = data.AsSpan();
        foreach (var line in source.Split(';'))
        {
            var entry = source[line];
            int count = 0;
            foreach (var field in entry.Split('|'))
            {
                fields[count++] = entry[field].ToString();
            }

            var (key, value) = parse(fields.AsSpan(0, count));
            map.Add(key, value);
        }

        return map.ToFrozenDictionary();
    }

    private static string LanguageOf(string locale)
    {
        var dash = locale.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? locale : locale[..dash];
    }

    private static string TimeSeparatorFor(string locale)
        => UnitLocaleNumbersByLocale.TryGetValue(LanguageOf(locale), out var numbers) ? numbers.TimeSeparator : ":";

    private static int MinimumGroupingDigits(string g)
        => UnitLocaleNumbersByLocale.TryGetValue(g, out var numbers) ? numbers.MinimumGrouping : 1;

    /// <summary>CLDR cardinal plural category that picks a unit pattern, from
    /// the integer and fraction digits of the formatted number.</summary>
    private static string UnitPluralCategory(string g, string intDigits, string fracDigits)
    {
        if (g != "sr")
        {
            return intDigits == "1" && fracDigits.Length == 0 ? "one" : "other";
        }

        // CLDR sr: one is i%10=1 and i%100≠11 without fraction digits, else the
        // same test on f; few is 2..4 outside 12..14 likewise.
        var digits = fracDigits.Length == 0 ? intDigits : fracDigits;
        var mod100 = int.Parse(digits.AsSpan(Math.Max(0, digits.Length - 2)), CultureInfo.InvariantCulture);
        var mod10 = mod100 % 10;
        if (mod10 == 1 && mod100 != 11)
        {
            return "one";
        }

        return mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14) ? "few" : "other";
    }

    /// <summary>Fills the unit affixes from the locale's CLDR duration unit
    /// pattern; false when the locale carries no pattern for the unit.</summary>
    private static bool TryDurationUnitAffixes(string g, string unit, string display, string plural, List<NumPart> prefix, List<NumPart> suffix)
    {
        if (!DurationUnitPatternsByKey.TryGetValue((g, unit, display), out var forms))
        {
            return false;
        }

        var pattern = plural switch
        {
            "one" when forms.One.Length > 0 => forms.One,
            "few" when forms.Few.Length > 0 => forms.Few,
            _ => forms.Other,
        };
        var at = pattern.IndexOf("{0}", StringComparison.Ordinal);
        AddUnitAffix(pattern[..at], prefix);
        AddUnitAffix(pattern[(at + 3)..], suffix);
        return true;
    }

    /// <summary>Splits pattern text into the unit and its surrounding whitespace literals.</summary>
    private static void AddUnitAffix(string text, List<NumPart> parts)
    {
        var unit = text.Trim();
        if (unit.Length == 0)
        {
            if (text.Length > 0)
            {
                parts.Add(new NumPart("literal", text));
            }

            return;
        }

        var start = text.IndexOf(unit, StringComparison.Ordinal);
        if (start > 0)
        {
            parts.Add(new NumPart("literal", text[..start]));
        }

        parts.Add(new NumPart("unit", unit));
        if (start + unit.Length < text.Length)
        {
            parts.Add(new NumPart("literal", text[(start + unit.Length)..]));
        }
    }
}
