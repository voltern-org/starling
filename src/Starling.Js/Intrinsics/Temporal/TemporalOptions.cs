// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Reading Temporal options objects, numeric arguments and property
/// bags. Each reader performs the observable Get and conversion steps of the
/// spec and throws TypeError or RangeError through the realm.</summary>
internal static class TemporalOptions
{
    /// <summary>Spec GetOptionsObject: null for undefined, the object itself,
    /// otherwise TypeError.</summary>
    public static JsObject? GetOptionsObject(JsRealm realm, JsValue options) => throw new NotImplementedException();

    public static Overflow GetTemporalOverflowOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    public static Disambiguation GetTemporalDisambiguationOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    public static OffsetOption GetTemporalOffsetOption(JsRealm realm, JsObject? options, OffsetOption fallback)
        => throw new NotImplementedException();

    public static RoundingMode GetRoundingModeOption(JsRealm realm, JsObject? options, RoundingMode fallback)
        => throw new NotImplementedException();

    /// <summary>Spec GetRoundingIncrementOption: integer 1 to 10^9, default 1.</summary>
    public static long GetRoundingIncrementOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    /// <summary>Spec GetTemporalFractionalSecondDigitsOption. Null means "auto".</summary>
    public static int? GetTemporalFractionalSecondDigitsOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    public static ShowCalendarName GetTemporalShowCalendarNameOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    public static ShowTimeZoneName GetTemporalShowTimeZoneNameOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    public static ShowOffset GetTemporalShowOffsetOption(JsRealm realm, JsObject? options) => throw new NotImplementedException();

    /// <summary>Spec GetTemporalUnitValuedOption: reads <paramref name="key"/>
    /// and accepts singular and plural unit names and "auto" (as
    /// <see cref="TemporalUnit.Auto"/>). Null means unset. With
    /// <paramref name="required"/>, unset is a RangeError.</summary>
    public static TemporalUnit? GetTemporalUnitValuedOption(JsRealm realm, JsObject? options, string key, bool required = false)
        => throw new NotImplementedException();

    /// <summary>Spec ValidateTemporalUnitValue: RangeError when
    /// <paramref name="value"/> is not in <paramref name="group"/> (or "auto"
    /// when <paramref name="allowAuto"/>). Null always passes.</summary>
    public static void ValidateTemporalUnitValue(JsRealm realm, TemporalUnit? value, TemporalUnitGroup group, bool allowAuto = false)
        => throw new NotImplementedException();

    /// <summary>Spec ToSecondsStringPrecisionRecord.</summary>
    public static SecondsStringPrecision ToSecondsStringPrecisionRecord(TemporalUnit? smallestUnit, int? fractionalDigits)
        => throw new NotImplementedException();

    // ----- numeric conversion -----

    /// <summary>Spec ToIntegerWithTruncation: RangeError for NaN and infinities.</summary>
    public static double ToIntegerWithTruncation(JsRealm realm, JsValue value) => throw new NotImplementedException();

    /// <summary>Spec ToPositiveIntegerWithTruncation.</summary>
    public static double ToPositiveIntegerWithTruncation(JsRealm realm, JsValue value) => throw new NotImplementedException();

    /// <summary>Spec ToIntegerIfIntegral: RangeError for a non-integral Number.</summary>
    public static double ToIntegerIfIntegral(JsRealm realm, JsValue value) => throw new NotImplementedException();

    // ----- property bags -----

    /// <summary>Spec PrepareCalendarFields. Reads the fields in alphabetical
    /// order. With <paramref name="partial"/>, TypeError when no field is
    /// present; otherwise TypeError for each missing field in
    /// <paramref name="required"/>.</summary>
    public static TemporalFields PrepareCalendarFields(JsRealm realm, string calendar, JsObject fields,
        TemporalFieldNames calendarFieldNames, TemporalFieldNames nonCalendarFieldNames, TemporalFieldNames required, bool partial)
        => throw new NotImplementedException();

    /// <summary>Spec ToTemporalTimeRecord. With <paramref name="partial"/>,
    /// absent fields stay null; otherwise they default to 0.</summary>
    public static TemporalFields ToTemporalTimeRecord(JsRealm realm, JsObject temporalTimeLike, bool partial)
        => throw new NotImplementedException();

    /// <summary>Spec IsPartialTemporalObject: TypeError for a Temporal object
    /// or for a bag with <c>calendar</c> or <c>timeZone</c>.</summary>
    public static void RejectTemporalLikeObject(JsRealm realm, JsObject value) => throw new NotImplementedException();
}
