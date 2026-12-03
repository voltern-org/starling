// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Js.Intrinsics.Temporal;

// Shared value records and enums for Temporal. They hold no JsValue, so the
// pure layers (math, parsing, time zones, calendars) stay testable without a
// realm. Spec: https://tc39.es/proposal-temporal/

/// <summary>ISO 8601 calendar date. <see cref="Month"/> is 1-based. The
/// record does not validate; use <see cref="TemporalMath.IsValidIsoDate"/>.</summary>
internal readonly record struct IsoDate(int Year, int Month, int Day);

/// <summary>Wall-clock time. Each field is in its normal range, except that
/// a parsed leap second (60) is constrained by the caller.</summary>
internal readonly record struct IsoTime(int Hour, int Minute, int Second, int Millisecond, int Microsecond, int Nanosecond)
{
    public static IsoTime Midnight => default;
}

internal readonly record struct IsoDateTime(IsoDate Date, IsoTime Time);

/// <summary>The ten Duration fields as Number values. Each field is an
/// integer; all non-zero fields have the same sign.</summary>
internal readonly record struct DurationRecord(
    double Years, double Months, double Weeks, double Days,
    double Hours, double Minutes, double Seconds,
    double Milliseconds, double Microseconds, double Nanoseconds);

/// <summary>Date part of an internal duration record (spec Date Duration Record).</summary>
internal readonly record struct DateDuration(double Years, double Months, double Weeks, double Days);

/// <summary>Spec Internal Duration Record: a date duration plus a time
/// duration in nanoseconds. |TimeNs| is below 2^53 × 10^9.</summary>
internal readonly record struct InternalDuration(DateDuration Date, BigInteger TimeNs);

/// <summary>Result of the calendar's ISO-to-date projection (spec Calendar Date Record).</summary>
internal readonly record struct CalendarDateRecord(
    string? Era, int? EraYear, int Year, int Month, string MonthCode, int Day,
    int DayOfWeek, int DayOfYear, int? WeekOfYear, int? YearOfWeek,
    int DaysInWeek, int DaysInMonth, int DaysInYear, int MonthsInYear, bool InLeapYear);

/// <summary>Spec ToSecondsStringPrecisionRecord result. <see cref="Precision"/>
/// is null for "auto", -1 for "minute", otherwise 0 to 9 digits.</summary>
internal readonly record struct SecondsStringPrecision(int? Precision, TemporalUnit Unit, long Increment);

/// <summary>Temporal units, largest first. The numeric order is used by
/// LargerOfTwoTemporalUnits: a smaller value is a larger unit.</summary>
internal enum TemporalUnit
{
    Year,
    Month,
    Week,
    Day,
    Hour,
    Minute,
    Second,
    Millisecond,
    Microsecond,
    Nanosecond,
    Auto,
}

internal enum TemporalUnitGroup
{
    Date,
    Time,
    DateTime,
}

internal enum RoundingMode
{
    Ceil,
    Floor,
    Expand,
    Trunc,
    HalfCeil,
    HalfFloor,
    HalfExpand,
    HalfTrunc,
    HalfEven,
}

internal enum Overflow
{
    Constrain,
    Reject,
}

internal enum Disambiguation
{
    Compatible,
    Earlier,
    Later,
    Reject,
}

internal enum OffsetOption
{
    Prefer,
    Use,
    Ignore,
    Reject,
}

internal enum ShowCalendarName
{
    Auto,
    Always,
    Never,
    Critical,
}

internal enum ShowTimeZoneName
{
    Auto,
    Never,
    Critical,
}

internal enum ShowOffset
{
    Auto,
    Never,
}

/// <summary>Spec OffsetBehaviour for InterpretISODateTimeOffset.</summary>
internal enum OffsetBehaviour
{
    Option,
    Exact,
    Wall,
}

/// <summary>Property-bag field names (spec Table 19), for
/// PrepareCalendarFields. Read order is alphabetical, as the spec requires.</summary>
[Flags]
internal enum TemporalFieldNames
{
    None = 0,
    Era = 1 << 0,
    EraYear = 1 << 1,
    Year = 1 << 2,
    Month = 1 << 3,
    MonthCode = 1 << 4,
    Day = 1 << 5,
    Hour = 1 << 6,
    Minute = 1 << 7,
    Second = 1 << 8,
    Millisecond = 1 << 9,
    Microsecond = 1 << 10,
    Nanosecond = 1 << 11,
    Offset = 1 << 12,
    TimeZone = 1 << 13,
    Date = Year | Month | MonthCode | Day,
    Time = Hour | Minute | Second | Millisecond | Microsecond | Nanosecond,
}

/// <summary>Spec Calendar Fields Record. A null field is "unset".
/// <see cref="Offset"/> holds the offset string and <see cref="TimeZone"/> the
/// time zone identifier after ToTemporalTimeZoneIdentifier.</summary>
internal sealed record TemporalFields
{
    public string? Era { get; set; }
    public double? EraYear { get; set; }
    public double? Year { get; set; }
    public double? Month { get; set; }
    public string? MonthCode { get; set; }
    public double? Day { get; set; }
    public double? Hour { get; set; }
    public double? Minute { get; set; }
    public double? Second { get; set; }
    public double? Millisecond { get; set; }
    public double? Microsecond { get; set; }
    public double? Nanosecond { get; set; }
    public string? Offset { get; set; }
    public string? TimeZone { get; set; }
}
