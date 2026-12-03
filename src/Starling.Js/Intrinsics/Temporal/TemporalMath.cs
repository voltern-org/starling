// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Pure Temporal arithmetic on the ISO calendar: date and time
/// validity and limits, epoch conversion, balancing, rounding and duration
/// helpers. No JsValue. Operations that can fail return false; the JS layer
/// throws the RangeError.</summary>
internal static class TemporalMath
{
    public const long NsPerMicrosecond = 1_000;
    public const long NsPerMillisecond = 1_000_000;
    public const long NsPerSecond = 1_000_000_000;
    public const long NsPerMinute = 60 * NsPerSecond;
    public const long NsPerHour = 60 * NsPerMinute;
    public const long NsPerDay = 24 * NsPerHour;

    /// <summary>nsMaxInstant = 10^8 days in nanoseconds (8.64 × 10^21).</summary>
    public static readonly BigInteger MaxEpochNs = new BigInteger(NsPerDay) * 100_000_000;
    public static readonly BigInteger MinEpochNs = -MaxEpochNs;

    /// <summary>Upper bound (exclusive) of a time duration: 2^53 seconds in nanoseconds.</summary>
    public static readonly BigInteger MaxTimeDuration = (BigInteger.One << 53) * NsPerSecond;

    // ----- calendar facts -----

    public static bool IsLeapYear(int year) => throw new NotImplementedException();

    public static int IsoDaysInMonth(int year, int month) => throw new NotImplementedException();

    public static bool IsValidIsoDate(double year, double month, double day) => throw new NotImplementedException();

    public static bool IsValidTime(double hour, double minute, double second, double millisecond, double microsecond, double nanosecond)
        => throw new NotImplementedException();

    /// <summary>Spec ISODateToEpochDays. Month is 1-based and may be out of range.</summary>
    public static long IsoDateToEpochDays(long year, long month, long day) => throw new NotImplementedException();

    public static IsoDate EpochDaysToIsoDate(long epochDays) => throw new NotImplementedException();

    public static int IsoDayOfWeek(IsoDate date) => throw new NotImplementedException();

    public static int IsoDayOfYear(IsoDate date) => throw new NotImplementedException();

    /// <summary>ISO 8601 week number and week-year.</summary>
    public static (int Week, int Year) IsoWeekOfYear(IsoDate date) => throw new NotImplementedException();

    // ----- limits -----

    public static bool IsValidEpochNanoseconds(BigInteger epochNs) => throw new NotImplementedException();

    public static bool IsoDateWithinLimits(IsoDate date) => throw new NotImplementedException();

    public static bool IsoDateTimeWithinLimits(IsoDateTime dateTime) => throw new NotImplementedException();

    public static bool IsoYearMonthWithinLimits(int year, int month) => throw new NotImplementedException();

    // ----- regulation and balancing -----

    /// <summary>Spec RegulateISODate. Returns false for Reject on an invalid date.</summary>
    public static bool TryRegulateIsoDate(double year, double month, double day, Overflow overflow, out IsoDate result)
        => throw new NotImplementedException();

    /// <summary>Spec RegulateTime. Returns false for Reject on an invalid time.</summary>
    public static bool TryRegulateTime(double hour, double minute, double second, double millisecond, double microsecond,
        double nanosecond, Overflow overflow, out IsoTime result) => throw new NotImplementedException();

    /// <summary>Spec BalanceISODate: month and day may be out of range.</summary>
    public static IsoDate BalanceIsoDate(double year, double month, double day) => throw new NotImplementedException();

    /// <summary>Spec BalanceISOYearMonth.</summary>
    public static (int Year, int Month) BalanceIsoYearMonth(double year, double month) => throw new NotImplementedException();

    /// <summary>Spec BalanceTime: carries overflow into whole days.</summary>
    public static (long Days, IsoTime Time) BalanceTime(BigInteger hour, BigInteger minute, BigInteger second,
        BigInteger millisecond, BigInteger microsecond, BigInteger nanosecond) => throw new NotImplementedException();

    public static IsoDate AddDaysToIsoDate(IsoDate date, long days) => throw new NotImplementedException();

    // ----- epoch conversion -----

    /// <summary>Spec GetUTCEpochNanoseconds. Not range-checked.</summary>
    public static BigInteger GetUtcEpochNanoseconds(IsoDateTime dateTime) => throw new NotImplementedException();

    /// <summary>Spec GetISODateTimeFor with a known offset: the wall-clock time
    /// at <paramref name="epochNs"/> + <paramref name="offsetNs"/>.</summary>
    public static IsoDateTime EpochNsToIsoDateTime(BigInteger epochNs, long offsetNs) => throw new NotImplementedException();

    // ----- comparison -----

    public static int CompareIsoDate(IsoDate a, IsoDate b) => throw new NotImplementedException();

    public static int CompareIsoTime(IsoTime a, IsoTime b) => throw new NotImplementedException();

    public static int CompareIsoDateTime(IsoDateTime a, IsoDateTime b) => throw new NotImplementedException();

    // ----- time arithmetic -----

    /// <summary>Nanoseconds since midnight.</summary>
    public static long TimeToNanoseconds(IsoTime time) => throw new NotImplementedException();

    /// <summary>Spec AddTimeDurationToTime.</summary>
    public static (long Days, IsoTime Time) AddTimeDurationToTime(IsoTime time, BigInteger timeDurationNs)
        => throw new NotImplementedException();

    /// <summary>Spec DifferenceTime: <paramref name="two"/> − <paramref name="one"/> in nanoseconds.</summary>
    public static long DifferenceTime(IsoTime one, IsoTime two) => throw new NotImplementedException();

    /// <summary>Spec RoundTime. Returns the carried days.</summary>
    public static (long Days, IsoTime Time) RoundTime(IsoTime time, long increment, TemporalUnit unit, RoundingMode mode)
        => throw new NotImplementedException();

    // ----- ISO date arithmetic -----

    /// <summary>Spec CalendarDateAdd for iso8601. Returns false when
    /// <paramref name="overflow"/> is Reject and the date is invalid, or the
    /// result is outside the limits.</summary>
    public static bool TryAddIsoDate(IsoDate date, DateDuration duration, Overflow overflow, out IsoDate result)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarDateUntil for iso8601.</summary>
    public static DateDuration DifferenceIsoDate(IsoDate one, IsoDate two, TemporalUnit largestUnit)
        => throw new NotImplementedException();

    // ----- rounding -----

    /// <summary>Spec RoundNumberToIncrement on exact integers.</summary>
    public static BigInteger RoundNumberToIncrement(BigInteger x, BigInteger increment, RoundingMode mode)
        => throw new NotImplementedException();

    /// <summary>Rounds the exact quotient <paramref name="numerator"/> /
    /// <paramref name="denominator"/> to a multiple of <paramref name="increment"/>.</summary>
    public static BigInteger RoundRationalToIncrement(BigInteger numerator, BigInteger denominator, BigInteger increment, RoundingMode mode)
        => throw new NotImplementedException();

    /// <summary>Spec RoundTimeDurationToIncrement.</summary>
    public static bool TryRoundTimeDuration(BigInteger timeNs, long increment, TemporalUnit unit, RoundingMode mode, out BigInteger result)
        => throw new NotImplementedException();

    /// <summary>Spec TotalTimeDuration: the time duration as a Number of <paramref name="unit"/>.</summary>
    public static double TotalTimeDuration(BigInteger timeNs, TemporalUnit unit) => throw new NotImplementedException();

    /// <summary>Spec MaximumTemporalDurationRoundingIncrement. Null means unset (date units).</summary>
    public static long? MaximumRoundingIncrement(TemporalUnit unit) => throw new NotImplementedException();

    /// <summary>Spec ValidateTemporalRoundingIncrement.</summary>
    public static bool IsValidRoundingIncrement(long increment, long dividend, bool inclusive) => throw new NotImplementedException();

    // ----- units -----

    /// <summary>Nanoseconds in one time unit or one 24-hour day.</summary>
    public static long UnitNanoseconds(TemporalUnit unit) => throw new NotImplementedException();

    public static bool IsDateUnit(TemporalUnit unit) => unit <= TemporalUnit.Day;

    public static bool IsCalendarUnit(TemporalUnit unit) => unit <= TemporalUnit.Week;

    public static TemporalUnit LargerOfTwoTemporalUnits(TemporalUnit a, TemporalUnit b) => a <= b ? a : b;

    // ----- durations -----

    public static int DurationSign(in DurationRecord d) => throw new NotImplementedException();

    public static int DateDurationSign(in DateDuration d) => throw new NotImplementedException();

    /// <summary>Spec IsValidDuration: integral, finite, one sign, and within limits.</summary>
    public static bool IsValidDuration(in DurationRecord d) => throw new NotImplementedException();

    public static TemporalUnit DefaultTemporalLargestUnit(in DurationRecord d) => throw new NotImplementedException();

    /// <summary>Spec TimeDurationFromComponents.</summary>
    public static BigInteger TimeDurationFromComponents(double hours, double minutes, double seconds,
        double milliseconds, double microseconds, double nanoseconds) => throw new NotImplementedException();

    /// <summary>Spec ToInternalDurationRecord.</summary>
    public static InternalDuration ToInternalDuration(in DurationRecord d) => throw new NotImplementedException();

    /// <summary>Spec ToInternalDurationRecordWith24HourDays.</summary>
    public static InternalDuration ToInternalDurationWith24HourDays(in DurationRecord d) => throw new NotImplementedException();

    /// <summary>Spec TemporalDurationFromInternal. Returns false when the result is not a valid duration.</summary>
    public static bool TryDurationFromInternal(in InternalDuration d, TemporalUnit largestUnit, out DurationRecord result)
        => throw new NotImplementedException();
}
