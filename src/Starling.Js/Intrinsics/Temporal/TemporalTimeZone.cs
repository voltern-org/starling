// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Time zones: UTC, fixed offsets (<c>±HH:MM</c>) and IANA zones on
/// <see cref="TimeZoneInfo"/>. A time zone is its identifier string, already
/// canonicalized for case by <see cref="ToTemporalTimeZoneIdentifier"/>.</summary>
internal static class TemporalTimeZone
{
    public const string Utc = "UTC";

    /// <summary>Spec ToTemporalTimeZoneIdentifier: a ZonedDateTime's zone, or
    /// a string parsed by ParseTemporalTimeZoneString; TypeError for other
    /// types, RangeError for an unknown zone.</summary>
    public static string ToTemporalTimeZoneIdentifier(JsRealm realm, JsValue temporalTimeZoneLike)
        => throw new NotImplementedException();

    /// <summary>Spec GetAvailableNamedTimeZoneIdentifier: case-insensitive
    /// lookup. <paramref name="identifier"/> gets the case-normalized id, and
    /// <paramref name="primary"/> the canonical id after Link resolution.</summary>
    public static bool TryGetAvailableNamedTimeZone(string id, out string identifier, out string primary)
        => throw new NotImplementedException();

    /// <summary>Spec TimeZoneEquals.</summary>
    public static bool TimeZoneEquals(string one, string two) => throw new NotImplementedException();

    /// <summary>Spec GetOffsetNanosecondsFor.</summary>
    public static long GetOffsetNanosecondsFor(string timeZone, BigInteger epochNs) => throw new NotImplementedException();

    /// <summary>Spec GetISODateTimeFor.</summary>
    public static IsoDateTime GetIsoDateTimeFor(string timeZone, BigInteger epochNs) => throw new NotImplementedException();

    /// <summary>Spec GetPossibleEpochNanoseconds: zero, one or two instants,
    /// earliest first. RangeError when an instant is outside the limits.</summary>
    public static IReadOnlyList<BigInteger> GetPossibleEpochNanoseconds(JsRealm realm, string timeZone, IsoDateTime dateTime)
        => throw new NotImplementedException();

    /// <summary>Spec GetEpochNanosecondsFor (with DisambiguatePossibleEpochNanoseconds).</summary>
    public static BigInteger GetEpochNanosecondsFor(JsRealm realm, string timeZone, IsoDateTime dateTime, Disambiguation disambiguation)
        => throw new NotImplementedException();

    /// <summary>Spec GetStartOfDay.</summary>
    public static BigInteger GetStartOfDay(JsRealm realm, string timeZone, IsoDate date) => throw new NotImplementedException();

    /// <summary>Spec GetNamedTimeZoneNextTransition. Null when there is none.</summary>
    public static BigInteger? GetNextTransition(string timeZone, BigInteger epochNs) => throw new NotImplementedException();

    /// <summary>Spec GetNamedTimeZonePreviousTransition. Null when there is none.</summary>
    public static BigInteger? GetPreviousTransition(string timeZone, BigInteger epochNs) => throw new NotImplementedException();

    /// <summary>Spec InterpretISODateTimeOffset. <paramref name="time"/> null
    /// means start-of-day.</summary>
    public static BigInteger InterpretIsoDateTimeOffset(JsRealm realm, IsoDate date, IsoTime? time,
        OffsetBehaviour offsetBehaviour, long offsetNs, string timeZone, Disambiguation disambiguation,
        OffsetOption offsetOption, bool matchExactly) => throw new NotImplementedException();
}
