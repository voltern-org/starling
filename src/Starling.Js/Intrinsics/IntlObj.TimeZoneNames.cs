// SPDX-License-Identifier: Apache-2.0

using System.Collections.Frozen;
using System.Globalization;

namespace Starling.Js.Intrinsics;

public static partial class IntlObj
{
    private readonly record struct MetazonePeriod(string Metazone, long From, long To, int? StandardOffset, int? DaylightOffset);

    private static readonly FrozenDictionary<string, MetazonePeriod[]> ZoneMetazones = ParseZoneMetazones();

    private static readonly FrozenDictionary<string, string[]> EnMetazoneLongNames = ParseMetazoneLongNames();

    private static FrozenDictionary<string, MetazonePeriod[]> ParseZoneMetazones()
    {
        static long Bound(string field, long unbounded)
            => field.Length == 0 ? unbounded : long.Parse(field, CultureInfo.InvariantCulture);

        static int? Offset(string[] fields, int index)
            => index < fields.Length && fields[index].Length > 0 ? int.Parse(fields[index], CultureInfo.InvariantCulture) : null;

        var map = new Dictionary<string, MetazonePeriod[]>(StringComparer.Ordinal);
        foreach (var entry in CldrZoneMetazones.Split(' '))
        {
            var eq = entry.IndexOf('=', StringComparison.Ordinal);
            var periods = entry[(eq + 1)..].Split(',');
            var parsed = new MetazonePeriod[periods.Length];
            for (var i = 0; i < periods.Length; i++)
            {
                var fields = periods[i].Split('/');
                parsed[i] = new MetazonePeriod(
                    fields[0],
                    Bound(fields.Length > 1 ? fields[1] : string.Empty, long.MinValue),
                    Bound(fields.Length > 2 ? fields[2] : string.Empty, long.MaxValue),
                    Offset(fields, 3),
                    Offset(fields, 4));
            }

            map[entry[..eq]] = parsed;
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, string[]> ParseMetazoneLongNames()
    {
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var entry in CldrEnMetazoneLongNames.Split(';'))
        {
            var eq = entry.IndexOf('=', StringComparison.Ordinal);
            map[entry[..eq]] = entry[(eq + 1)..].Split('|');
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The CLDR en long specific ("long") or generic ("longGeneric")
    /// metazone name of a named zone at time value <paramref name="ms"/>;
    /// null when CLDR has none, so the caller uses the GMT format.</summary>
    private static string? EnMetazoneLongName(string zoneId, TimeZoneInfo zone, double ms, int offsetMinutes, bool generic)
    {
        if (!ZoneMetazones.TryGetValue(zoneId, out var periods)
            && !ZoneMetazones.TryGetValue(IntlTimeZoneData.GetPrimaryIdentifier(zoneId), out periods))
        {
            return null;
        }

        var second = (long)Math.Floor(ms / 1000d);
        MetazonePeriod? current = null;
        foreach (var period in periods)
        {
            if (period.From <= second && second < period.To)
            {
                current = period;
                break;
            }
        }

        if (current is not { } p || !EnMetazoneLongNames.TryGetValue(p.Metazone, out var names))
        {
            return null;
        }

        string name;
        if (generic)
        {
            name = names[0];
        }
        else
        {
            // UTS 35 Metazone_Names: the CLDR offsets classify the time before the zone's own DST flag.
            bool daylight;
            if (offsetMinutes == p.DaylightOffset)
            {
                daylight = true;
            }
            else if (offsetMinutes == p.StandardOffset)
            {
                daylight = false;
            }
            else
            {
                daylight = zone.IsDaylightSavingTime(DateTimeOffset.FromUnixTimeMilliseconds(
                    (long)Math.Clamp(ms, -62_135_596_800_000d, 253_402_300_799_000d)));
            }

            name = daylight ? names[2] : names[1];
        }

        return name.Length == 0 ? null : name;
    }
}
