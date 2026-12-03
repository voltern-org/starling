// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Shared ISO 8601 output: years, dates, times, offsets and
/// annotations, used by every <c>toString</c>.</summary>
internal static class TemporalFormat
{
    /// <summary>Spec PadISOYear: four digits, or a sign and six digits.</summary>
    public static string PadIsoYear(int year) => throw new NotImplementedException();

    /// <summary>Spec FormatTimeString. <paramref name="precision"/> is null for
    /// auto, -1 for minute, else 0 to 9 fractional digits.</summary>
    public static string FormatTimeString(IsoTime time, int? precision) => throw new NotImplementedException();

    /// <summary>Spec TemporalDateToString date part (no annotation): <c>YYYY-MM-DD</c>.</summary>
    public static string FormatIsoDate(IsoDate date) => throw new NotImplementedException();

    /// <summary>Spec ISODateTimeToString date and time part (no annotation).</summary>
    public static string FormatIsoDateTime(IsoDateTime dateTime, int? precision) => throw new NotImplementedException();

    /// <summary>Spec FormatCalendarAnnotation. Empty for "never", and for
    /// "auto" with iso8601.</summary>
    public static string FormatCalendarAnnotation(string calendar, ShowCalendarName show) => throw new NotImplementedException();

    /// <summary>Spec FormatUTCOffsetNanoseconds: <c>±HH:MM</c>, with seconds
    /// and fraction only when non-zero.</summary>
    public static string FormatUtcOffsetNanoseconds(long offsetNs) => throw new NotImplementedException();

    /// <summary>Spec FormatDateTimeUTCOffsetRounded: rounded to minutes, <c>±HH:MM</c>.</summary>
    public static string FormatUtcOffsetRounded(long offsetNs) => throw new NotImplementedException();

    /// <summary>Spec FormatOffsetTimeZoneIdentifier: <c>±HH:MM</c>.</summary>
    public static string FormatOffsetTimeZoneIdentifier(int offsetMinutes) => throw new NotImplementedException();
}
