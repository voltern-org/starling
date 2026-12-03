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
internal readonly record struct IsoTime
{
    public static IsoTime Midnight => default;

    public required int Hour { get; init; }

    public required int Minute { get; init; }

    public required int Second { get; init; }

    public required int Millisecond { get; init; }

    public required int Microsecond { get; init; }

    public required int Nanosecond { get; init; }
}

internal readonly record struct IsoDateTime(IsoDate Date, IsoTime Time);

/// <summary>The ten Duration fields as Number values. Each field is an
/// integer; all non-zero fields have the same sign.</summary>
internal readonly record struct DurationRecord
{
    public required double Years { get; init; }

    public required double Months { get; init; }

    public required double Weeks { get; init; }

    public required double Days { get; init; }

    public required double Hours { get; init; }

    public required double Minutes { get; init; }

    public required double Seconds { get; init; }

    public required double Milliseconds { get; init; }

    public required double Microseconds { get; init; }

    public required double Nanoseconds { get; init; }
}

/// <summary>Date part of an internal duration record (spec Date Duration Record).</summary>
internal readonly record struct DateDuration(double Years, double Months, double Weeks, double Days);

/// <summary>Spec Internal Duration Record: a date duration plus a time
/// duration in nanoseconds. |TimeNs| is below 2^53 × 10^9.</summary>
internal readonly record struct InternalDuration(DateDuration Date, BigInteger TimeNs);

/// <summary>Spec Calendar Date Record: the calendar's fields for one ISO date.</summary>
internal readonly record struct CalendarDateRecord
{
    /// <summary>Null when the calendar has no eras.</summary>
    public required string? Era { get; init; }

    public required int? EraYear { get; init; }

    public required int Year { get; init; }

    public required int Month { get; init; }

    public required string MonthCode { get; init; }

    public required int Day { get; init; }

    public required int DayOfWeek { get; init; }

    public required int DayOfYear { get; init; }

    /// <summary>Null when the calendar has no week numbering.</summary>
    public required int? WeekOfYear { get; init; }

    public required int? YearOfWeek { get; init; }

    public required int DaysInWeek { get; init; }

    public required int DaysInMonth { get; init; }

    public required int DaysInYear { get; init; }

    public required int MonthsInYear { get; init; }

    public required bool InLeapYear { get; init; }
}

/// <summary>Seconds precision of an ISO time string: automatic, minutes
/// only, or a fixed number of fractional digits (0 to 9).</summary>
internal abstract record TimePrecision
{
    private TimePrecision()
    {
    }

    public static TimePrecision Auto { get; } = new AutoPrecision();

    public static TimePrecision Minute { get; } = new MinutePrecision();

    public static TimePrecision Digits(int count) => new DigitsPrecision(count);

    public sealed record AutoPrecision : TimePrecision;

    public sealed record MinutePrecision : TimePrecision;

    public sealed record DigitsPrecision : TimePrecision
    {
        public DigitsPrecision(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 9);
            Count = count;
        }

        public int Count { get; }
    }
}

/// <summary>Spec ToSecondsStringPrecisionRecord result.</summary>
internal readonly record struct SecondsStringPrecision(TimePrecision Precision, TemporalUnit Unit, long Increment);

/// <summary>Temporal units, largest first: among Year to Nanosecond a smaller
/// value is a larger unit. <see cref="Auto"/> is the option value "auto".</summary>
internal enum TemporalUnit
{
    Unknown,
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
    Unknown,
    Date,
    Time,
    DateTime,
}

internal enum RoundingMode
{
    Unknown,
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
    Unknown,
    Constrain,
    Reject,
}

internal enum Disambiguation
{
    Unknown,
    Compatible,
    Earlier,
    Later,
    Reject,
}

internal enum OffsetOption
{
    Unknown,
    Prefer,
    Use,
    Ignore,
    Reject,
}

internal enum ShowCalendarName
{
    Unknown,
    Auto,
    Always,
    Never,
    Critical,
}

internal enum ShowTimeZoneName
{
    Unknown,
    Auto,
    Never,
    Critical,
}

internal enum ShowOffset
{
    Unknown,
    Auto,
    Never,
}

/// <summary>Spec OffsetBehaviour for InterpretISODateTimeOffset.</summary>
internal enum OffsetBehaviour
{
    Unknown,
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
