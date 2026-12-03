// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;
using Starling.Spec;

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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-isodatetoepochdays", "13.1 ISODateToEpochDays")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-isoweekofyear", "12.3.18 ISOWeekOfYear")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-isodatetimewithinlimits", "5.5.4 ISODateTimeWithinLimits")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-regulateisodate", "3.5.7 RegulateISODate")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-balancetime", "4.5.10 BalanceTime")]
    public void Balance_time_carries_negative_values_into_the_previous_day()
    {
        TemporalMath.BalanceTime(0, 0, 0, 0, 0, -1).Should().Be((-1L, T(23, 59, 59, 999, 999, 999)));
        TemporalMath.BalanceTime(49, 0, 0, 0, 0, 0).Should().Be((2L, T(1, 0, 0, 0, 0, 0)));
        TemporalMath.EpochNsToIsoDateTime(-1, 0).Should().Be(new IsoDateTime(new IsoDate(1969, 12, 31), T(23, 59, 59, 999, 999, 999)));
        TemporalMath.EpochNsToIsoDateTime(0, -TemporalMath.NsPerHour * 5).Date.Should().Be(new IsoDate(1969, 12, 31));
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-roundnumbertoincrement", "13.29 RoundNumberToIncrement")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-roundtime", "4.5.16 RoundTime")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totaltimeduration", "7.5.31 TotalTimeDuration")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-isvalidduration", "7.5.16 IsValidDuration")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-temporaldurationfrominternal", "7.5.8 TemporalDurationFromInternal")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-validatetemporalroundingincrement", "13.14 ValidateTemporalRoundingIncrement")]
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
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-formattimestring", "13.26 FormatTimeString")]
    public void Format_years_times_and_offsets()
    {
        TemporalFormat.PadIsoYear(976).Should().Be("0976");
        TemporalFormat.PadIsoYear(-1).Should().Be("-000001");
        TemporalFormat.PadIsoYear(10000).Should().Be("+010000");
        var t = T(1, 2, 3, 450, 0, 0);
        TemporalFormat.FormatTimeString(t, TimePrecision.Auto).Should().Be("01:02:03.45");
        TemporalFormat.FormatTimeString(t, TimePrecision.Digits(0)).Should().Be("01:02:03");
        TemporalFormat.FormatTimeString(t, TimePrecision.Digits(4)).Should().Be("01:02:03.4500");
        TemporalFormat.FormatTimeString(t, TimePrecision.Minute).Should().Be("01:02");
        TemporalFormat.FormatUtcOffsetNanoseconds(-(5 * TemporalMath.NsPerHour)).Should().Be("-05:00");
        TemporalFormat.FormatUtcOffsetNanoseconds((5 * TemporalMath.NsPerHour) + 30 * TemporalMath.NsPerSecond + 1).Should().Be("+05:00:30.000000001");
        TemporalFormat.FormatUtcOffsetRounded(-((4 * TemporalMath.NsPerHour) + (56 * TemporalMath.NsPerMinute) + (30 * TemporalMath.NsPerSecond))).Should().Be("-04:57");
        TemporalFormat.FormatCalendarAnnotation("iso8601", ShowCalendarName.Auto).Should().Be("");
        TemporalFormat.FormatCalendarAnnotation("iso8601", ShowCalendarName.Critical).Should().Be("[!u-ca=iso8601]");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-balanceisoyearmonth", "9.5.4 BalanceISOYearMonth")]
    public void Balance_iso_year_month_wraps_months_into_neighbouring_years()
    {
        TemporalMath.BalanceIsoYearMonth(2020, 13).Should().Be((2021, 1));
        TemporalMath.BalanceIsoYearMonth(2020, 0).Should().Be((2019, 12));
        TemporalMath.BalanceIsoYearMonth(2020, -12).Should().Be((2018, 12));
        TemporalMath.BalanceIsoYearMonth(-1, 25).Should().Be((1, 1));
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-compareisodate", "3.5.13 CompareISODate")]
    public void Compare_iso_date_orders_by_year_then_month_then_day()
    {
        TemporalMath.CompareIsoDate(new(2020, 12, 1), new(2021, 1, 31)).Should().Be(-1);
        TemporalMath.CompareIsoDate(new(2021, 2, 1), new(2021, 1, 31)).Should().Be(1);
        TemporalMath.CompareIsoDate(new(-5, 6, 15), new(-5, 6, 14)).Should().Be(1);
        TemporalMath.CompareIsoDate(new(7, 7, 7), new(7, 7, 7)).Should().Be(0);
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-formatfractionalseconds", "13.25 FormatFractionalSeconds")]
    public void Format_time_auto_drops_a_zero_fraction_and_nine_digits_keep_nanoseconds()
    {
        TemporalFormat.FormatTimeString(T(1, 2, 3, 0, 0, 0), TimePrecision.Auto).Should().Be("01:02:03");
        TemporalFormat.FormatTimeString(T(1, 2, 3, 0, 0, 0), TimePrecision.Digits(9)).Should().Be("01:02:03.000000000");
        TemporalFormat.FormatTimeString(T(1, 2, 3, 0, 0, 7), TimePrecision.Digits(9)).Should().Be("01:02:03.000000007");
        TemporalFormat.FormatTimeString(T(1, 2, 3, 0, 0, 7), TimePrecision.Auto).Should().Be("01:02:03.000000007");
    }
}
