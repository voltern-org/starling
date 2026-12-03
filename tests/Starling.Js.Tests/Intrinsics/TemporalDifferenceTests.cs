// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Differences between ISO date-times, rounded relative to the start.</summary>
[TestClass]
public class TemporalDifferenceTests
{
    private static DateDuration Difference(IsoDate one, IsoDate two, TemporalUnit largestUnit, TemporalUnit smallestUnit,
        string mode)
    {
        var realm = new JsRuntime().Realm;
        var noon = new IsoTime { Hour = 12, Minute = 0, Second = 0, Millisecond = 0, Microsecond = 0, Nanosecond = 0 };
        var result = TemporalDifference.DifferencePlainDateTimeWithRounding(realm, new IsoDateTime(one, noon),
            new IsoDateTime(two, noon), "iso8601", largestUnit, 1, smallestUnit, Enum.Parse<RoundingMode>(mode));
        result.TimeNs.IsZero.Should().BeTrue();
        return result.Date;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-nudgetocalendarunit", "7.5.34 NudgeToCalendarUnit")]
    [SpecFact]
    [DataRow("Trunc")]
    [DataRow("Floor")]
    [DataRow("HalfEven")]
    public void Destination_at_the_window_end_rounds_to_the_end(string mode)
    {
        // Jan 31 + 1 month constrains to Feb 28, so the destination is the end of the month window.
        Difference(new IsoDate(2023, 1, 31), new IsoDate(2023, 2, 28), TemporalUnit.Month, TemporalUnit.Month, mode)
            .Should().Be(new DateDuration(0, 1, 0, 0));
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-computenudgewindow", "7.5.33 ComputeNudgeWindow")]
    [SpecFact]
    [DataRow("Ceil")]
    [DataRow("Expand")]
    [DataRow("HalfExpand")]
    public void Week_window_after_whole_months_starts_at_the_months(string mode)
    {
        // The spec text uses the origin when r1 = 0; test262
        // built-ins/Temporal/PlainDateTime/prototype/until/exact-multiple-of-larger-unit.js requires the origin only
        // when the whole start duration is zero, as the reference polyfill does.
        Difference(new IsoDate(2012, 1, 1), new IsoDate(2012, 2, 1), TemporalUnit.Month, TemporalUnit.Week, mode)
            .Should().Be(new DateDuration(0, 1, 0, 0));
        Difference(new IsoDate(2012, 1, 1), new IsoDate(2011, 12, 1), TemporalUnit.Month, TemporalUnit.Week, mode)
            .Should().Be(new DateDuration(0, -1, 0, 0));
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totalrelativeduration", "7.5.39 TotalRelativeDuration")]
    [SpecFact]
    [DataRow(2023, 2, 15, "Month", 1.5)]
    [DataRow(2023, 2, 15, "Year", 45d / 365)]
    [DataRow(2022, 11, 16, "Month", -1.5)]
    [DataRow(2023, 1, 15, "Week", 2)]
    [DataRow(2023, 1, 2, "Hour", 24)]
    public void Total_is_the_fraction_of_the_unit_window(int year, int month, int day, string unit, double expected)
    {
        // From 2023-01-01: 14 of the 28 days after one month is 1.5 months; 45 of 365 days is 45/365 years; 15 of the
        // 30 days before -1 month (Dec 1 back to Nov 1) is -1.5 months; 14 days is 2 weeks; 1 day is 24 hours.
        var realm = new JsRuntime().Realm;
        var origin = new IsoDateTime(new IsoDate(2023, 1, 1), IsoTime.Midnight);
        var dest = new IsoDateTime(new IsoDate(year, month, day), IsoTime.Midnight);
        var largestUnit = Enum.Parse<TemporalUnit>(unit) == TemporalUnit.Hour ? TemporalUnit.Hour : TemporalUnit.Year;
        var duration = TemporalDifference.DifferenceIsoDateTime(origin, dest, "iso8601", largestUnit);
        TemporalDifference.TotalRelativeDuration(realm, duration, TemporalMath.GetUtcEpochNanoseconds(origin),
            TemporalMath.GetUtcEpochNanoseconds(dest), origin, null, "iso8601", Enum.Parse<TemporalUnit>(unit))
            .Should().Be(expected);
    }

    private static IsoDateTime At(int year, int month, int day, int hour) =>
        new(new IsoDate(year, month, day), new IsoTime { Hour = hour, Minute = 0, Second = 0, Millisecond = 0, Microsecond = 0, Nanosecond = 0 });

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-nudgetodayortime", "7.5.36 NudgeToDayOrTime")]
    [SpecFact]
    public void Day_or_time_rounding_uses_the_increment_and_keeps_days()
    {
        // 1 day 19 hours is 43 hours; halfExpand to a multiple of 6 hours gives 42 hours, which is 1 day 18 hours.
        var result = TemporalDifference.DifferencePlainDateTimeWithRounding(new JsRuntime().Realm, At(2023, 1, 1, 0),
            At(2023, 1, 2, 19), "iso8601", TemporalUnit.Day, 6, TemporalUnit.Hour, RoundingMode.HalfExpand);
        result.Date.Should().Be(new DateDuration(0, 0, 0, 1));
        result.TimeNs.Should().Be(TemporalMath.NsPerDay * 18 / 24);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-bubblerelativeduration", "7.5.37 BubbleRelativeDuration")]
    [SpecFact]
    public void Expanded_months_bubble_up_to_a_year()
    {
        // 2023-01-01 to 2023-12-20 is 11 months 19 days; 19 of December's 31 days rounds up to 12 months, which is
        // exactly one year from the origin.
        var result = TemporalDifference.DifferencePlainDateTimeWithRounding(new JsRuntime().Realm, At(2023, 1, 1, 0),
            At(2023, 12, 20, 0), "iso8601", TemporalUnit.Year, 1, TemporalUnit.Month, RoundingMode.HalfExpand);
        result.Date.Should().Be(new DateDuration(1, 0, 0, 0));
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-nudgetocalendarunit", "7.5.34 NudgeToCalendarUnit")]
    [SpecFact]
    public void Destination_past_the_window_shifts_it_by_one_increment()
    {
        // An unbalanced 40 days from 2023-01-01 ends on Feb 10, after the first month window [Jan 1, Feb 1]. The
        // shifted window is [Feb 1, Mar 1], and trunc gives 1 month.
        var origin = At(2023, 1, 1, 0);
        var dest = At(2023, 2, 10, 0);
        var result = TemporalDifference.RoundRelativeDuration(new JsRuntime().Realm,
            new InternalDuration(new DateDuration(0, 0, 0, 40), 0), TemporalMath.GetUtcEpochNanoseconds(origin),
            TemporalMath.GetUtcEpochNanoseconds(dest), origin, null, "iso8601", TemporalUnit.Month, 1, TemporalUnit.Month,
            RoundingMode.Trunc);
        result.Date.Should().Be(new DateDuration(0, 1, 0, 0));
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-differenceplaindatetimewithtotal", "5.5.14 DifferencePlainDateTimeWithTotal")]
    [SpecFact]
    public void Total_between_date_times()
    {
        var realm = new JsRuntime().Realm;
        // 1 month and 14 days 12 hours, of the 28-day February window: 1 + 14.5 / 28.
        TemporalDifference.DifferencePlainDateTimeWithTotal(realm, At(2023, 1, 1, 0), At(2023, 2, 15, 12), "iso8601",
            TemporalUnit.Month).Should().Be(1 + (14.5 / 28));
        TemporalDifference.DifferencePlainDateTimeWithTotal(realm, At(2023, 1, 2, 0), At(2023, 1, 1, 0), "iso8601",
            TemporalUnit.Nanosecond).Should().Be(-86_400_000_000_000d);
        TemporalDifference.DifferencePlainDateTimeWithTotal(realm, At(2023, 1, 1, 0), At(2023, 1, 1, 0), "iso8601",
            TemporalUnit.Year).Should().Be(0);
    }
}
