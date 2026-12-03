// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Differences between date-times and the rounding and totals of
/// a duration relative to a start date-time (Temporal §7.5, duration
/// rounding). <c>timeZone</c> is null for the plain types: their epoch
/// nanoseconds are UTC wall-clock nanoseconds.</summary>
internal static class TemporalDifference
{
    private readonly record struct NudgeResult(InternalDuration Duration, BigInteger NudgedEpochNs, bool DidExpandCalendarUnit);

    /// <summary>Spec DifferenceISODateTime. Both date-times are within the limits.</summary>
    public static InternalDuration DifferenceIsoDateTime(IsoDateTime one, IsoDateTime two, string calendar, TemporalUnit largestUnit)
    {
        BigInteger timeNs = TemporalMath.DifferenceTime(one.Time, two.Time);
        var timeSign = timeNs.Sign;
        var dateSign = TemporalMath.CompareIsoDate(two.Date, one.Date);
        var adjusted = two.Date;
        if (timeSign == -dateSign)
        {
            adjusted = TemporalMath.BalanceIsoDate(adjusted.Year, adjusted.Month, adjusted.Day + timeSign);
            timeNs -= timeSign * TemporalMath.NsPerDay;
        }

        var dateLargestUnit = TemporalMath.LargerOfTwoTemporalUnits(TemporalUnit.Day, largestUnit);
        var dateDifference = TemporalCalendar.CalendarDateUntil(calendar, one.Date, adjusted, dateLargestUnit);
        if (largestUnit != dateLargestUnit)
        {
            timeNs += new BigInteger(dateDifference.Days) * TemporalMath.NsPerDay;
            dateDifference = dateDifference with { Days = 0 };
        }

        return new InternalDuration(dateDifference, timeNs);
    }

    /// <summary>Spec DifferencePlainDateTimeWithRounding.</summary>
    public static InternalDuration DifferencePlainDateTimeWithRounding(JsRealm realm, IsoDateTime one, IsoDateTime two,
        string calendar, TemporalUnit largestUnit, long increment, TemporalUnit smallestUnit, RoundingMode mode)
    {
        if (TemporalMath.CompareIsoDateTime(one, two) == 0)
        {
            return new InternalDuration(default, BigInteger.Zero);
        }

        if (!TemporalMath.IsoDateTimeWithinLimits(one) || !TemporalMath.IsoDateTimeWithinLimits(two))
        {
            throw TemporalBuiltins.RangeError(realm, "date-time is outside the supported range");
        }

        var diff = DifferenceIsoDateTime(one, two, calendar, largestUnit);
        if (smallestUnit == TemporalUnit.Nanosecond && increment == 1)
        {
            return diff;
        }

        return RoundRelativeDuration(realm, diff, TemporalMath.GetUtcEpochNanoseconds(one),
            TemporalMath.GetUtcEpochNanoseconds(two), one, null, calendar, largestUnit, increment, smallestUnit, mode);
    }

    /// <summary>Spec DifferencePlainDateTimeWithTotal.</summary>
    public static double DifferencePlainDateTimeWithTotal(JsRealm realm, IsoDateTime one, IsoDateTime two, string calendar,
        TemporalUnit unit)
    {
        if (TemporalMath.CompareIsoDateTime(one, two) == 0)
        {
            return 0;
        }

        if (!TemporalMath.IsoDateTimeWithinLimits(one) || !TemporalMath.IsoDateTimeWithinLimits(two))
        {
            throw TemporalBuiltins.RangeError(realm, "date-time is outside the supported range");
        }

        var diff = DifferenceIsoDateTime(one, two, calendar, unit);
        if (unit == TemporalUnit.Nanosecond)
        {
            return TemporalMath.ToDouble(diff.TimeNs);
        }

        return TotalRelativeDuration(realm, diff, TemporalMath.GetUtcEpochNanoseconds(one),
            TemporalMath.GetUtcEpochNanoseconds(two), one, null, calendar, unit);
    }

    /// <summary>Spec RoundRelativeDuration: rounds <paramref name="duration"/>,
    /// which runs from <paramref name="isoDateTime"/> to
    /// <paramref name="destEpochNs"/>, then bubbles carries up to
    /// <paramref name="largestUnit"/>.</summary>
    public static InternalDuration RoundRelativeDuration(JsRealm realm, InternalDuration duration, BigInteger originEpochNs,
        BigInteger destEpochNs, IsoDateTime isoDateTime, TimeZoneId? timeZone, string calendar, TemporalUnit largestUnit, long increment,
        TemporalUnit smallestUnit, RoundingMode mode)
    {
        var irregularLengthUnit = TemporalMath.IsCalendarUnit(smallestUnit)
            || (timeZone is not null && smallestUnit == TemporalUnit.Day);
        var sign = InternalDurationSign(duration) < 0 ? -1 : 1;
        NudgeResult nudge;
        if (irregularLengthUnit)
        {
            nudge = NudgeToCalendarUnit(realm, sign, duration, originEpochNs, destEpochNs, isoDateTime, timeZone, calendar,
                increment, smallestUnit, mode).Nudge;
        }
        else if (timeZone is not null)
        {
            nudge = NudgeToZonedTime(realm, sign, duration, isoDateTime, timeZone, calendar, increment, smallestUnit, mode);
        }
        else
        {
            nudge = NudgeToDayOrTime(realm, duration, destEpochNs, largestUnit, increment, smallestUnit, mode);
        }

        if (nudge.DidExpandCalendarUnit && smallestUnit != TemporalUnit.Week)
        {
            var startUnit = TemporalMath.LargerOfTwoTemporalUnits(smallestUnit, TemporalUnit.Day);
            return BubbleRelativeDuration(realm, sign, nudge.Duration, nudge.NudgedEpochNs, isoDateTime, timeZone, calendar,
                largestUnit, startUnit);
        }

        return nudge.Duration;
    }

    /// <summary>Spec TotalRelativeDuration: the duration as a Number of
    /// <paramref name="unit"/>, measured from <paramref name="isoDateTime"/>.</summary>
    public static double TotalRelativeDuration(JsRealm realm, InternalDuration duration, BigInteger originEpochNs,
        BigInteger destEpochNs, IsoDateTime isoDateTime, TimeZoneId? timeZone, string calendar, TemporalUnit unit)
    {
        if (TemporalMath.IsCalendarUnit(unit) || (timeZone is not null && unit == TemporalUnit.Day))
        {
            var sign = InternalDurationSign(duration) < 0 ? -1 : 1;
            return NudgeToCalendarUnit(realm, sign, duration, originEpochNs, destEpochNs, isoDateTime, timeZone, calendar, 1,
                unit, RoundingMode.Trunc).Total;
        }

        var timeNs = duration.TimeNs + (new BigInteger(duration.Date.Days) * TemporalMath.NsPerDay);
        return TemporalMath.TotalTimeDuration(timeNs, unit);
    }

    private static int InternalDurationSign(InternalDuration d)
    {
        var dateSign = TemporalMath.DateDurationSign(d.Date);
        return dateSign != 0 ? dateSign : d.TimeNs.Sign;
    }

    /// <summary>Spec NudgeToCalendarUnit, with the exact total.</summary>
    private static (NudgeResult Nudge, double Total) NudgeToCalendarUnit(JsRealm realm, int sign, InternalDuration duration,
        BigInteger originEpochNs, BigInteger destEpochNs, IsoDateTime isoDateTime, TimeZoneId? timeZone, string calendar,
        long increment, TemporalUnit unit, RoundingMode mode)
    {
        var didExpandCalendarUnit = false;
        var window = ComputeNudgeWindow(realm, sign, duration, originEpochNs, isoDateTime, timeZone, calendar, increment, unit,
            false);
        if (!IsWithinWindow(sign, window, destEpochNs))
        {
            window = ComputeNudgeWindow(realm, sign, duration, originEpochNs, isoDateTime, timeZone, calendar, increment, unit,
                true);
            didExpandCalendarUnit = true;
        }

        if (!IsWithinWindow(sign, window, destEpochNs) || window.EndEpochNs == window.StartEpochNs)
        {
            throw TemporalBuiltins.RangeError(realm, "the duration cannot be rounded relative to this date");
        }

        // total = r1 + progress × increment × sign, kept as an exact fraction over the span. At progress 1 the
        // numerator is r2 × span, so every rounding mode gives r2, as the spec requires.
        var span = BigInteger.Abs(window.EndEpochNs - window.StartEpochNs);
        var numerator = (new BigInteger(window.R1) * span)
            + (BigInteger.Abs(destEpochNs - window.StartEpochNs) * increment * sign);
        var total = TemporalMath.DivideToDouble(numerator, span);
        var rounded = TemporalMath.RoundRationalToIncrement(numerator, span, increment, mode);
        var expanded = rounded == new BigInteger(window.R2);
        didExpandCalendarUnit |= expanded;
        var result = new InternalDuration(expanded ? window.EndDuration : window.StartDuration, BigInteger.Zero);
        var nudgedEpochNs = expanded ? window.EndEpochNs : window.StartEpochNs;
        return (new NudgeResult(result, nudgedEpochNs, didExpandCalendarUnit), total);
    }

    private static bool IsWithinWindow(int sign, NudgeWindow window, BigInteger destEpochNs) =>
        sign > 0
            ? window.StartEpochNs <= destEpochNs && destEpochNs <= window.EndEpochNs
            : window.EndEpochNs <= destEpochNs && destEpochNs <= window.StartEpochNs;

    private readonly record struct NudgeWindow
    {
        public required double R1 { get; init; }

        public required double R2 { get; init; }

        public required BigInteger StartEpochNs { get; init; }

        public required BigInteger EndEpochNs { get; init; }

        public required DateDuration StartDuration { get; init; }

        public required DateDuration EndDuration { get; init; }
    }

    /// <summary>Spec ComputeNudgeWindow.</summary>
    private static NudgeWindow ComputeNudgeWindow(JsRealm realm, int sign, InternalDuration duration, BigInteger originEpochNs,
        IsoDateTime isoDateTime, TimeZoneId? timeZone, string calendar, long increment, TemporalUnit unit, bool additionalShift)
    {
        var d = duration.Date;
        var truncated = unit switch
        {
            TemporalUnit.Year => Truncate(d.Years, increment),
            TemporalUnit.Month => Truncate(d.Months, increment),
            TemporalUnit.Week => Truncate(d.Weeks + WeeksInDays(realm, d, isoDateTime, calendar), increment),
            _ => Truncate(d.Days, increment),
        };
        var shifted = additionalShift && unit is TemporalUnit.Year or TemporalUnit.Month;
        var r1 = shifted ? truncated + (increment * sign) : truncated;
        var r2 = r1 + (increment * sign);
        var startDuration = NudgeWindowDuration(realm, d, unit, r1);
        var endDuration = NudgeWindowDuration(realm, d, unit, r2);
        // The spec text tests r1 = 0; the reference polyfill and test262 test the whole start duration, which
        // differs when a week or day window starts after a nonzero year or month part.
        var startEpochNs = TemporalMath.DateDurationSign(startDuration) == 0
            ? originEpochNs
            : EpochNsAfter(realm, isoDateTime, startDuration, timeZone, calendar);
        var endEpochNs = EpochNsAfter(realm, isoDateTime, endDuration, timeZone, calendar);
        return new NudgeWindow
        {
            R1 = r1,
            R2 = r2,
            StartEpochNs = startEpochNs,
            EndEpochNs = endEpochNs,
            StartDuration = startDuration,
            EndDuration = endDuration,
        };
    }

    /// <summary>The weeks in the days of <paramref name="d"/>, counted after its years and months.</summary>
    private static double WeeksInDays(JsRealm realm, DateDuration d, IsoDateTime isoDateTime, string calendar)
    {
        var weeksStart = TemporalCalendar.CalendarDateAdd(realm, calendar, isoDateTime.Date,
            CheckedDateDuration(realm, d.Years, d.Months, 0, 0), Overflow.Constrain);
        var weeksEnd = TemporalMath.BalanceIsoDate(weeksStart.Year, weeksStart.Month, weeksStart.Day + d.Days);
        return TemporalCalendar.CalendarDateUntil(calendar, weeksStart, weeksEnd, TemporalUnit.Week).Weeks;
    }

    /// <summary>The window bound with <paramref name="value"/> in <paramref name="unit"/>
    /// (CreateDateDurationRecord or AdjustDateDurationRecord).</summary>
    private static DateDuration NudgeWindowDuration(JsRealm realm, DateDuration d, TemporalUnit unit, double value) =>
        unit switch
        {
            TemporalUnit.Year => CheckedDateDuration(realm, value, 0, 0, 0),
            TemporalUnit.Month => CheckedDateDuration(realm, d.Years, value, 0, 0),
            TemporalUnit.Week => CheckedDateDuration(realm, d.Years, d.Months, value, 0),
            _ => CheckedDateDuration(realm, d.Years, d.Months, d.Weeks, value),
        };

    /// <summary>Spec CreateDateDurationRecord: a RangeError for an invalid date duration.</summary>
    private static DateDuration CheckedDateDuration(JsRealm realm, double years, double months, double weeks, double days)
    {
        var record = new DurationRecord
        {
            Years = years,
            Months = months,
            Weeks = weeks,
            Days = days,
            Hours = 0,
            Minutes = 0,
            Seconds = 0,
            Milliseconds = 0,
            Microseconds = 0,
            Nanoseconds = 0,
        };
        if (!TemporalMath.IsValidDuration(record))
        {
            throw TemporalBuiltins.RangeError(realm, "the date duration is out of range");
        }

        return new DateDuration(years, months, weeks, days);
    }

    /// <summary>Spec NudgeToZonedTime.</summary>
    private static NudgeResult NudgeToZonedTime(JsRealm realm, int sign, InternalDuration duration, IsoDateTime isoDateTime,
        TimeZoneId timeZone, string calendar, long increment, TemporalUnit unit, RoundingMode mode)
    {
        var start = TemporalCalendar.CalendarDateAdd(realm, calendar, isoDateTime.Date, duration.Date, Overflow.Constrain);
        var endDate = TemporalMath.BalanceIsoDate(start.Year, start.Month, start.Day + sign);
        var startEpochNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, new IsoDateTime(start, isoDateTime.Time),
            Disambiguation.Compatible);
        var endEpochNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, new IsoDateTime(endDate, isoDateTime.Time),
            Disambiguation.Compatible);
        var daySpan = endEpochNs - startEpochNs;
        var rounded = RoundTimeDuration(realm, duration.TimeNs, increment, unit, mode);
        var beyondDaySpan = rounded - daySpan;
        var dayDelta = 0;
        BigInteger nudgedEpochNs;
        if (beyondDaySpan.Sign != -sign)
        {
            dayDelta = sign;
            rounded = RoundTimeDuration(realm, beyondDaySpan, increment, unit, mode);
            nudgedEpochNs = endEpochNs + rounded;
        }
        else
        {
            nudgedEpochNs = startEpochNs + rounded;
        }

        var dateDuration = duration.Date with { Days = duration.Date.Days + dayDelta };
        return new NudgeResult(new InternalDuration(dateDuration, rounded), nudgedEpochNs, dayDelta != 0);
    }

    /// <summary>Spec NudgeToDayOrTime.</summary>
    private static NudgeResult NudgeToDayOrTime(JsRealm realm, InternalDuration duration, BigInteger destEpochNs,
        TemporalUnit largestUnit, long increment, TemporalUnit smallestUnit, RoundingMode mode)
    {
        var timeNs = duration.TimeNs + (new BigInteger(duration.Date.Days) * TemporalMath.NsPerDay);
        var rounded = RoundTimeDuration(realm, timeNs, increment, smallestUnit, mode);
        var diffTime = rounded - timeNs;
        var wholeDays = BigInteger.Divide(timeNs, TemporalMath.NsPerDay);
        var roundedWholeDays = BigInteger.Divide(rounded, TemporalMath.NsPerDay);
        var dayDeltaSign = (roundedWholeDays - wholeDays).Sign;
        var didExpandDays = dayDeltaSign == timeNs.Sign;
        var nudgedEpochNs = destEpochNs + diffTime;
        BigInteger days = 0;
        var remainder = rounded;
        if (TemporalMath.IsDateUnit(largestUnit))
        {
            days = roundedWholeDays;
            remainder = rounded - (roundedWholeDays * TemporalMath.NsPerDay);
        }

        var dateDuration = duration.Date with { Days = (double)days };
        return new NudgeResult(new InternalDuration(dateDuration, remainder), nudgedEpochNs, didExpandDays);
    }

    /// <summary>Spec BubbleRelativeDuration.</summary>
    private static InternalDuration BubbleRelativeDuration(JsRealm realm, int sign, InternalDuration duration,
        BigInteger nudgedEpochNs, IsoDateTime isoDateTime, TimeZoneId? timeZone, string calendar, TemporalUnit largestUnit,
        TemporalUnit smallestUnit)
    {
        if (smallestUnit == largestUnit)
        {
            return duration;
        }

        for (var unit = smallestUnit - 1; unit >= largestUnit; unit--)
        {
            if (unit == TemporalUnit.Week && largestUnit != TemporalUnit.Week)
            {
                continue;
            }

            var d = duration.Date;
            var endDuration = unit switch
            {
                TemporalUnit.Year => CheckedDateDuration(realm, d.Years + sign, 0, 0, 0),
                TemporalUnit.Month => CheckedDateDuration(realm, d.Years, d.Months + sign, 0, 0),
                _ => CheckedDateDuration(realm, d.Years, d.Months, d.Weeks + sign, 0),
            };
            var endEpochNs = EpochNsAfter(realm, isoDateTime, endDuration, timeZone, calendar);
            var beyondEndSign = (nudgedEpochNs - endEpochNs).Sign;
            if (beyondEndSign == -sign)
            {
                break;
            }

            duration = new InternalDuration(endDuration, BigInteger.Zero);
        }

        return duration;
    }

    /// <summary>The epoch nanoseconds of <paramref name="isoDateTime"/> after
    /// adding <paramref name="dateDuration"/> to its date.</summary>
    private static BigInteger EpochNsAfter(JsRealm realm, IsoDateTime isoDateTime, DateDuration dateDuration, TimeZoneId? timeZone,
        string calendar)
    {
        var date = TemporalCalendar.CalendarDateAdd(realm, calendar, isoDateTime.Date, dateDuration, Overflow.Constrain);
        var dateTime = new IsoDateTime(date, isoDateTime.Time);
        return timeZone is null
            ? TemporalMath.GetUtcEpochNanoseconds(dateTime)
            : TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, dateTime, Disambiguation.Compatible);
    }

    private static BigInteger RoundTimeDuration(JsRealm realm, BigInteger timeNs, long increment, TemporalUnit unit, RoundingMode mode) =>
        TemporalMath.TryRoundTimeDuration(timeNs, increment, unit, mode, out var result)
            ? result
            : throw TemporalBuiltins.RangeError(realm, "rounded duration is out of range");

    /// <summary>RoundNumberToIncrement with trunc on an integral Number.</summary>
    private static double Truncate(double value, long increment) => Math.Truncate(value / increment) * increment;
}
