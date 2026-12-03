// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Js.Intrinsics;

/// <summary>Available named time zone identifiers (ECMA-402 §6.5.2) from the
/// embedded IANA data, so results do not depend on the host's zoneinfo
/// directory. Shared by Intl and Temporal.</summary>
internal static partial class IntlTimeZoneData
{
    private sealed class Tables
    {
        public required FrozenDictionary<string, string> ByUpperName { get; init; }
        public required FrozenDictionary<string, string> LinkTargets { get; init; }
        public required string[] Primary { get; init; }
        public required FrozenDictionary<string, string[]> ByRegion { get; init; }
    }

    private static readonly Lazy<Tables> Data = new(Build);

    private static Tables Build()
    {
        var byUpper = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var zones = ZoneNames.Split(' ');
        foreach (var z in zones)
        {
            byUpper[z] = z;
        }

        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in LinkNames.Split(' '))
        {
            var sep = pair.IndexOf('>', StringComparison.Ordinal);
            var link = pair[..sep];
            links[link] = pair[(sep + 1)..];
            byUpper[link] = link;
        }

        var primary = new List<string>(zones.Length) { "UTC" };
        foreach (var z in zones)
        {
            if (z is not ("Etc/UTC" or "Etc/GMT") && HostHasZone(z))
            {
                primary.Add(z);
            }
        }

        primary.Sort(StringComparer.Ordinal);

        var byRegion = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var entry in RegionZones.Split(' '))
        {
            var sep = entry.IndexOf(':', StringComparison.Ordinal);
            var zonesInRegion = Array.FindAll(entry[(sep + 1)..].Split(','), HostHasZone);
            if (zonesInRegion.Length > 0)
            {
                byRegion[entry[..sep]] = zonesInRegion;
            }
        }

        return new Tables
        {
            ByUpperName = byUpper.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            LinkTargets = links.ToFrozenDictionary(StringComparer.Ordinal),
            Primary = [.. primary],
            ByRegion = byRegion.ToFrozenDictionary(StringComparer.Ordinal),
        };
    }

    private static bool HostHasZone(string zoneName) => TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out _);

    /// <summary>GetAvailableNamedTimeZoneIdentifier: matches a Zone or Link
    /// name ASCII-case-insensitively and returns its case-normalized form.</summary>
    internal static bool TryGetIdentifier(string id, out string identifier)
    {
        if (Data.Value.ByUpperName.TryGetValue(id, out var found))
        {
            identifier = found;
            return true;
        }

        identifier = string.Empty;
        return false;
    }

    /// <summary>The primary identifier of a case-normalized available
    /// identifier: Links resolve to their Zone, and every UTC alias is "UTC".</summary>
    internal static string GetPrimaryIdentifier(string identifier)
    {
        var links = Data.Value.LinkTargets;
        while (links.TryGetValue(identifier, out var target))
        {
            identifier = target;
        }

        return identifier is "Etc/UTC" or "Etc/GMT" ? "UTC" : identifier;
    }

    /// <summary>AvailablePrimaryTimeZoneIdentifiers, sorted by code unit: the
    /// primary zones for which the host has TimeZoneInfo rules, and UTC.</summary>
    internal static IReadOnlyList<string> PrimaryIdentifiers => Data.Value.Primary;

    /// <summary>Primary zones used in an ISO 3166 region (zone.tab) that the
    /// host has rules for, sorted; null for a region with no such zone.</summary>
    internal static IReadOnlyList<string>? ZonesForRegion(string region)
        => Data.Value.ByRegion.TryGetValue(region, out var zones) ? zones : null;

    /// <summary>The host's TimeZoneInfo for an identifier, trying the name and
    /// then its primary identifier (hosts often lack Link files).</summary>
    internal static TimeZoneInfo? FindSystemZone(string identifier)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(identifier, out var zone))
        {
            return zone;
        }

        var primary = GetPrimaryIdentifier(identifier);
        if (primary == "UTC")
        {
            return TimeZoneInfo.Utc;
        }

        return primary != identifier && TimeZoneInfo.TryFindSystemTimeZoneById(primary, out zone) ? zone : null;
    }
}
