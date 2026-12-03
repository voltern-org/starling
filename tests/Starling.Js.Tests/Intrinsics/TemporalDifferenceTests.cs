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
        var realm = new JsRuntime().Realm;
        var origin = new IsoDateTime(new IsoDate(2023, 1, 1), IsoTime.Midnight);
        var dest = new IsoDateTime(new IsoDate(year, month, day), IsoTime.Midnight);
        var largestUnit = Enum.Parse<TemporalUnit>(unit) == TemporalUnit.Hour ? TemporalUnit.Hour : TemporalUnit.Year;
        var duration = TemporalDifference.DifferenceIsoDateTime(origin, dest, "iso8601", largestUnit);
        TemporalDifference.TotalRelativeDuration(realm, duration, TemporalMath.GetUtcEpochNanoseconds(origin),
            TemporalMath.GetUtcEpochNanoseconds(dest), origin, null, "iso8601", Enum.Parse<TemporalUnit>(unit))
            .Should().Be(expected);
    }
}
