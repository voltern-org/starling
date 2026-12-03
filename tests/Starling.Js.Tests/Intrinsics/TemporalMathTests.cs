// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal abstract operations on the ISO calendar
/// (https://tc39.es/proposal-temporal/). Expected values come from the spec
/// text or from an independent oracle, not from the implementation.</summary>
[TestClass]
public class TemporalMathTests
{
    private static IsoTime T(int h, int m, int s, int ms, int us, int ns)
        => new() { Hour = h, Minute = m, Second = s, Millisecond = ms, Microsecond = us, Nanosecond = ns };

    private static DurationRecord D(double y, double mo, double w, double d, double h, double mi, double s, double ms, double us, double ns)
        => new()
        {
            Years = y,
            Months = mo,
            Weeks = w,
            Days = d,
            Hours = h,
            Minutes = mi,
            Seconds = s,
            Milliseconds = ms,
            Microseconds = us,
            Nanoseconds = ns,
        };

    [TestMethod]
    public void Epoch_days_round_trip_across_eras_and_match_DateOnly()
    {
        TemporalMath.IsoDateToEpochDays(1970, 1, 1).Should().Be(0);
        // Year 0 is a leap year, so 0000-01-01 is 366 days before 0001-01-01.
        TemporalMath.IsoDateToEpochDays(1, 1, 1).Should().Be(-719162);
        TemporalMath.IsoDateToEpochDays(0, 1, 1).Should().Be(-719528);
        foreach (var d in new[] { new DateOnly(1, 1, 1), new DateOnly(1600, 2, 29), new DateOnly(1969, 12, 31), new DateOnly(9999, 12, 31) })
        {
            var expected = d.DayNumber - new DateOnly(1970, 1, 1).DayNumber;
            TemporalMath.IsoDateToEpochDays(d.Year, d.Month, d.Day).Should().Be(expected);
            TemporalMath.EpochDaysToIsoDate(expected).Should().Be(new IsoDate(d.Year, d.Month, d.Day));
        }

        TemporalMath.EpochDaysToIsoDate(-100_000_000).Should().Be(new IsoDate(-271821, 4, 20));
        TemporalMath.EpochDaysToIsoDate(100_000_000).Should().Be(new IsoDate(275760, 9, 13));
        // Month 13 of 2019 and month 0 of 2020 balance into the neighbouring years.
        TemporalMath.IsoDateToEpochDays(2019, 13, 1).Should().Be(TemporalMath.IsoDateToEpochDays(2020, 1, 1));
        TemporalMath.IsoDateToEpochDays(2020, 0, 31).Should().Be(TemporalMath.IsoDateToEpochDays(2019, 12, 31));
    }

    [TestMethod]
    public void Week_of_year_crosses_year_boundaries()
    {
        TemporalMath.IsoWeekOfYear(new IsoDate(2021, 1, 3)).Should().Be((53, 2020));
        TemporalMath.IsoWeekOfYear(new IsoDate(2024, 12, 30)).Should().Be((1, 2025));
        TemporalMath.IsoWeekOfYear(new IsoDate(2026, 12, 3)).Should().Be((49, 2026));
        TemporalMath.IsoDayOfWeek(new IsoDate(1970, 1, 1)).Should().Be(4);
        TemporalMath.IsoDayOfWeek(new IsoDate(-1, 12, 31)).Should().Be(5);
        TemporalMath.IsoDayOfYear(new IsoDate(2020, 12, 31)).Should().Be(366);
    }

    [TestMethod]
    public void Date_time_limits_are_one_day_outside_the_instant_limits()
    {
        var t0 = IsoTime.Midnight;
        var t1 = T(0, 0, 0, 0, 0, 1);
        var last = T(23, 59, 59, 999, 999, 999);
        TemporalMath.IsoDateTimeWithinLimits(new(new IsoDate(-271821, 4, 19), t0)).Should().BeFalse();
        TemporalMath.IsoDateTimeWithinLimits(new(new IsoDate(-271821, 4, 19), t1)).Should().BeTrue();
        TemporalMath.IsoDateTimeWithinLimits(new(new IsoDate(275760, 9, 13), last)).Should().BeTrue();
        TemporalMath.IsoDateTimeWithinLimits(new(new IsoDate(275760, 9, 14), t0)).Should().BeFalse();
        TemporalMath.IsoDateWithinLimits(new IsoDate(-271821, 4, 19)).Should().BeTrue();
        TemporalMath.IsoDateWithinLimits(new IsoDate(-271821, 4, 18)).Should().BeFalse();
        TemporalMath.IsoDateWithinLimits(new IsoDate(275760, 9, 14)).Should().BeFalse();
        TemporalMath.IsoYearMonthWithinLimits(-271821, 4).Should().BeTrue();
        TemporalMath.IsoYearMonthWithinLimits(-271821, 3).Should().BeFalse();
        TemporalMath.IsoYearMonthWithinLimits(275760, 10).Should().BeFalse();
        TemporalMath.IsValidEpochNanoseconds(TemporalMath.MaxEpochNs).Should().BeTrue();
        TemporalMath.IsValidEpochNanoseconds(TemporalMath.MinEpochNs - 1).Should().BeFalse();
    }

    [TestMethod]
    public void Regulate_constrains_or_rejects()
    {
        TemporalMath.TryRegulateIsoDate(2021, 2, 31, Overflow.Constrain, out var d).Should().BeTrue();
        d.Should().Be(new IsoDate(2021, 2, 28));
        TemporalMath.TryRegulateIsoDate(2021, 13, 0, Overflow.Constrain, out d).Should().BeTrue();
        d.Should().Be(new IsoDate(2021, 12, 1));
        TemporalMath.TryRegulateIsoDate(2021, 2, 29, Overflow.Reject, out _).Should().BeFalse();
        TemporalMath.TryRegulateTime(24, 60, 60, 1000, -1, 1000, Overflow.Constrain, out var t).Should().BeTrue();
        t.Should().Be(T(23, 59, 59, 999, 0, 999));
        TemporalMath.TryRegulateTime(12, 0, 60, 0, 0, 0, Overflow.Reject, out _).Should().BeFalse();
    }

    [TestMethod]
    public void Balance_time_carries_negative_values_into_the_previous_day()
    {
        TemporalMath.BalanceTime(0, 0, 0, 0, 0, -1).Should().Be((-1L, T(23, 59, 59, 999, 999, 999)));
        TemporalMath.BalanceTime(49, 0, 0, 0, 0, 0).Should().Be((2L, T(1, 0, 0, 0, 0, 0)));
        TemporalMath.EpochNsToIsoDateTime(-1, 0).Should().Be(new IsoDateTime(new IsoDate(1969, 12, 31), T(23, 59, 59, 999, 999, 999)));
        TemporalMath.EpochNsToIsoDateTime(0, -TemporalMath.NsPerHour * 5).Date.Should().Be(new IsoDate(1969, 12, 31));
    }

    [TestMethod]
    public void Round_number_to_increment_applies_each_mode_to_both_signs()
    {
        // Rows: mode, then 2.5, -2.5, 3.5 and 2.4 rounded to an integer.
        var cases = new (RoundingMode Mode, int Pos, int Neg, int Odd, int Low)[]
        {
            (RoundingMode.Ceil, 3, -2, 4, 3),
            (RoundingMode.Floor, 2, -3, 3, 2),
            (RoundingMode.Expand, 3, -3, 4, 3),
            (RoundingMode.Trunc, 2, -2, 3, 2),
            (RoundingMode.HalfCeil, 3, -2, 4, 2),
            (RoundingMode.HalfFloor, 2, -3, 3, 2),
            (RoundingMode.HalfExpand, 3, -3, 4, 2),
            (RoundingMode.HalfTrunc, 2, -2, 3, 2),
            (RoundingMode.HalfEven, 2, -2, 4, 2),
        };
        foreach (var c in cases)
        {
            TemporalMath.RoundRationalToIncrement(5, 2, 1, c.Mode).Should().Be(c.Pos, c.Mode.ToString());
            TemporalMath.RoundRationalToIncrement(-5, 2, 1, c.Mode).Should().Be(c.Neg, c.Mode.ToString());
            TemporalMath.RoundRationalToIncrement(7, 2, 1, c.Mode).Should().Be(c.Odd, c.Mode.ToString());
            TemporalMath.RoundRationalToIncrement(12, 5, 1, c.Mode).Should().Be(c.Low, c.Mode.ToString());
        }

        TemporalMath.RoundNumberToIncrement(-1250, 500, RoundingMode.HalfEven).Should().Be(-1000);
        TemporalMath.RoundNumberToIncrement(1500, 1000, RoundingMode.HalfEven).Should().Be(2000);
    }

    [TestMethod]
    public void Round_time_carries_into_the_next_day()
    {
        TemporalMath.RoundTime(T(23, 59, 59, 500, 0, 0), 1, TemporalUnit.Second, RoundingMode.HalfExpand)
            .Should().Be((1L, IsoTime.Midnight));
        TemporalMath.RoundTime(T(13, 46, 23, 123, 456, 789), 15, TemporalUnit.Minute, RoundingMode.Floor)
            .Should().Be((0L, T(13, 45, 0, 0, 0, 0)));
        TemporalMath.RoundTime(T(12, 0, 0, 0, 0, 0), 1, TemporalUnit.Day, RoundingMode.HalfExpand)
            .Should().Be((1L, IsoTime.Midnight));
        TemporalMath.RoundTime(T(11, 59, 59, 999, 999, 999), 1, TemporalUnit.Day, RoundingMode.HalfExpand)
            .Should().Be((0L, IsoTime.Midnight));
    }

    [TestMethod]
    public void Add_iso_date_constrains_the_month_end_then_adds_days()
    {
        TemporalMath.TryAddIsoDate(new IsoDate(2020, 1, 31), new DateDuration(0, 1, 0, 0), Overflow.Constrain, out var r).Should().BeTrue();
        r.Should().Be(new IsoDate(2020, 2, 29));
        TemporalMath.TryAddIsoDate(new IsoDate(2020, 1, 31), new DateDuration(0, 1, 0, 0), Overflow.Reject, out _).Should().BeFalse();
        TemporalMath.TryAddIsoDate(new IsoDate(2020, 2, 29), new DateDuration(-1, -13, -1, -1), Overflow.Constrain, out r).Should().BeTrue();
        // 2020-02-29 − 1y13m = 2018-01-29, then − 8 days.
        r.Should().Be(new IsoDate(2018, 1, 21));
        TemporalMath.TryAddIsoDate(new IsoDate(275760, 9, 13), new DateDuration(0, 0, 0, 1), Overflow.Constrain, out _).Should().BeFalse();
        TemporalMath.TryAddIsoDate(new IsoDate(2020, 1, 1), new DateDuration(4294967295, 0, 0, 0), Overflow.Constrain, out _).Should().BeFalse();
    }

    [TestMethod]
    public void Difference_iso_date_follows_the_surpass_rule()
    {
        // Spec CalendarDateUntil: the month count stops where one.day would pass two.
        TemporalMath.DifferenceIsoDate(new(2020, 1, 31), new(2020, 2, 29), TemporalUnit.Month).Should().Be(new DateDuration(0, 0, 0, 29));
        TemporalMath.DifferenceIsoDate(new(2020, 1, 31), new(2020, 3, 1), TemporalUnit.Month).Should().Be(new DateDuration(0, 1, 0, 1));
        TemporalMath.DifferenceIsoDate(new(2020, 3, 31), new(2020, 2, 28), TemporalUnit.Month).Should().Be(new DateDuration(0, -1, 0, -1));
        TemporalMath.DifferenceIsoDate(new(2019, 2, 28), new(2021, 3, 1), TemporalUnit.Year).Should().Be(new DateDuration(2, 0, 0, 1));
        TemporalMath.DifferenceIsoDate(new(2019, 2, 28), new(2021, 3, 1), TemporalUnit.Month).Should().Be(new DateDuration(0, 24, 0, 1));
        TemporalMath.DifferenceIsoDate(new(2020, 1, 1), new(2019, 12, 15), TemporalUnit.Week).Should().Be(new DateDuration(0, 0, -2, -3));
        TemporalMath.DifferenceIsoDate(new(2020, 1, 1), new(2021, 1, 1), TemporalUnit.Day).Should().Be(new DateDuration(0, 0, 0, 366));
    }

    [TestMethod]
    public void Total_time_duration_is_the_correctly_rounded_quotient()
    {
        TemporalMath.TotalTimeDuration(1, TemporalUnit.Hour).Should().Be(1.0 / 3.6e12);
        TemporalMath.TotalTimeDuration(-90 * TemporalMath.NsPerMinute, TemporalUnit.Hour).Should().Be(-1.5);
        // 2^60 + 1 is not a double; the nearest double is 2^60.
        TemporalMath.TotalTimeDuration((BigInteger.One << 60) + 1, TemporalUnit.Nanosecond).Should().Be(Math.Pow(2, 60));
        // (2^54 + 3) / 2 = 2^53 + 1.5 lies between doubles 2^53 + 0 and 2^53 + 2; nearest is 2^53 + 2.
        TemporalMath.DivideToDouble((BigInteger.One << 54) + 3, 2).Should().Be(9007199254740994d);
        // (2^54 + 2) / 2 = 2^53 + 1 is a tie; ties go to the even mantissa 2^53.
        TemporalMath.DivideToDouble((BigInteger.One << 54) + 2, 2).Should().Be(9007199254740992d);
    }

    [TestMethod]
    public void Duration_validity_uses_exact_seconds_and_one_sign()
    {
        var maxSeconds = D(0, 0, 0, 0, 0, 0, 9007199254740991, 0, 0, 0);
        TemporalMath.IsValidDuration(maxSeconds).Should().BeTrue();
        TemporalMath.IsValidDuration(maxSeconds with { Nanoseconds = 999_999_999 }).Should().BeTrue();
        TemporalMath.IsValidDuration(maxSeconds with { Milliseconds = 1000 }).Should().BeFalse();
        TemporalMath.IsValidDuration(D(1, 0, 0, 0, -1, 0, 0, 0, 0, 0)).Should().BeFalse();
        TemporalMath.IsValidDuration(D(4294967295, 0, 0, 0, 0, 0, 0, 0, 0, 0)).Should().BeTrue();
        TemporalMath.IsValidDuration(D(4294967296, 0, 0, 0, 0, 0, 0, 0, 0, 0)).Should().BeFalse();
        TemporalMath.IsValidDuration(D(0.5, 0, 0, 0, 0, 0, 0, 0, 0, 0)).Should().BeFalse();
        TemporalMath.DefaultTemporalLargestUnit(D(0, 0, 0, 0, 0, 3, 0, 0, 1, 0)).Should().Be(TemporalUnit.Minute);
    }

    [TestMethod]
    public void Duration_from_internal_balances_up_to_the_largest_unit_without_negative_zero()
    {
        var internalDuration = new InternalDuration(new DateDuration(0, 0, 0, 0), -((TemporalMath.NsPerDay * 2) + TemporalMath.NsPerHour + 5));
        TemporalMath.TryDurationFromInternal(internalDuration, TemporalUnit.Day, out var r).Should().BeTrue();
        r.Should().Be(D(0, 0, 0, -2, -1, 0, 0, 0, 0, -5));
        double.IsNegative(r.Minutes).Should().BeFalse();
        TemporalMath.TryDurationFromInternal(internalDuration, TemporalUnit.Minute, out r).Should().BeTrue();
        r.Should().Be(D(0, 0, 0, 0, 0, -49 * 60, 0, 0, 0, -5));
        TemporalMath.TryDurationFromInternal(new InternalDuration(default, TemporalMath.MaxTimeDuration), TemporalUnit.Second, out _)
            .Should().BeFalse();
    }

    [TestMethod]
    public void Rounding_increment_validation_and_time_duration_limit()
    {
        TemporalMath.IsValidRoundingIncrement(12, 24, inclusive: false).Should().BeTrue();
        TemporalMath.IsValidRoundingIncrement(24, 24, inclusive: false).Should().BeFalse();
        TemporalMath.IsValidRoundingIncrement(7, 24, inclusive: false).Should().BeFalse();
        TemporalMath.IsValidRoundingIncrement(1000, 1000, inclusive: true).Should().BeTrue();
        TemporalMath.TryRoundTimeDuration(TemporalMath.MaxTimeDuration - 1, 1, TemporalUnit.Second, RoundingMode.Ceil, out _).Should().BeFalse();
        TemporalMath.TryRoundTimeDuration(TemporalMath.MaxTimeDuration - 1, 1, TemporalUnit.Second, RoundingMode.Floor, out var r).Should().BeTrue();
        r.Should().Be(TemporalMath.MaxTimeDuration - TemporalMath.NsPerSecond);
    }

    [TestMethod]
    public void Format_years_times_and_offsets()
    {
        TemporalFormat.PadIsoYear(976).Should().Be("0976");
        TemporalFormat.PadIsoYear(-1).Should().Be("-000001");
        TemporalFormat.PadIsoYear(10000).Should().Be("+010000");
        var t = T(1, 2, 3, 450, 0, 0);
        TemporalFormat.FormatTimeString(t, null).Should().Be("01:02:03.45");
        TemporalFormat.FormatTimeString(t, 0).Should().Be("01:02:03");
        TemporalFormat.FormatTimeString(t, 4).Should().Be("01:02:03.4500");
        TemporalFormat.FormatTimeString(t, -1).Should().Be("01:02");
        TemporalFormat.FormatUtcOffsetNanoseconds(-(5 * TemporalMath.NsPerHour)).Should().Be("-05:00");
        TemporalFormat.FormatUtcOffsetNanoseconds((5 * TemporalMath.NsPerHour) + 30 * TemporalMath.NsPerSecond + 1).Should().Be("+05:00:30.000000001");
        TemporalFormat.FormatUtcOffsetRounded(-((4 * TemporalMath.NsPerHour) + (56 * TemporalMath.NsPerMinute) + (30 * TemporalMath.NsPerSecond))).Should().Be("-04:57");
        TemporalFormat.FormatCalendarAnnotation("iso8601", ShowCalendarName.Auto).Should().Be("");
        TemporalFormat.FormatCalendarAnnotation("iso8601", ShowCalendarName.Critical).Should().Be("[!u-ca=iso8601]");
    }
}
