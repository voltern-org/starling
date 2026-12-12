// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Calendar arithmetic behind Temporal. Expected values come from
/// test262 (intl402/Temporal/PlainDate/from/extreme-dates.js and
/// persian-new-year-dates.js) and from published ISO week tables, not from
/// the implementation.</summary>
[TestClass]
public class TemporalCalendarTests
{
    // Epoch days of -271821-04-19 and +275760-09-13, the PlainDate limits (one day
    // past the Instant limit of ±10^8 days on the low side).
    private const long MinDays = -100_000_001;
    private const long MaxDays = 100_000_000;

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-isodatewithinlimits", "ISODateWithinLimits")]
    [DataRow("iso8601", -271821, 4, 19, 275760, 9, 13)]
    [DataRow("gregory", -271821, 4, 19, 275760, 9, 13)]
    [DataRow("buddhist", -271278, 4, 19, 276303, 9, 13)]
    [DataRow("roc", -273732, 4, 19, 273849, 9, 13)]
    [DataRow("coptic", -272099, 3, 23, 275471, 5, 22)]
    [DataRow("ethioaa", -266323, 3, 23, 281247, 5, 22)]
    [DataRow("ethiopic", -271823, 3, 23, 275747, 5, 22)]
    [DataRow("indian", -271899, 1, 29, 275682, 6, 22)]
    [DataRow("islamic-civil", -280804, 3, 21, 283583, 5, 23)]
    [DataRow("islamic-tbla", -280804, 3, 22, 283583, 5, 24)]
    [DataRow("persian", -272442, 1, 9, 275139, 7, 12)]
    public void Limits_convert_both_ways(string id, int minY, int minM, int minD, int maxY, int maxM, int maxD)
    {
        var cal = CalendarSystem.ForId(id)!;
        cal.FromEpochDays(MinDays).Should().Be(new CalendarYmd(minY, minM, minD));
        cal.FromEpochDays(MaxDays).Should().Be(new CalendarYmd(maxY, maxM, maxD));
        cal.ToEpochDays(minY, minM, minD).Should().Be(MinDays);
        cal.ToEpochDays(maxY, maxM, maxD).Should().Be(MaxDays);
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-calendardatearithmeticyearforerayear", "CalendarDateArithmeticYearForEraYear")]
    [DataRow("gregory", -271821, "bce", 271822)]
    [DataRow("roc", -273732, "broc", 273733)]
    [DataRow("ethiopic", -271823, "aa", -266323)]
    [DataRow("ethiopic", 1, "am", 1)]
    [DataRow("islamic-civil", 0, "bh", 1)]
    [DataRow("islamic-civil", 1, "ah", 1)]
    [DataRow("japanese", -99, "bce", 100)]
    [DataRow("japanese", 1870, "ce", 1870)]
    public void Era_of_year(string id, int year, string era, int eraYear)
    {
        var cal = CalendarSystem.ForId(id)!;
        cal.EraOf(new CalendarYmd(year, 6, 1)).Should().Be((era, eraYear));
        cal.YearFromEra(era, eraYear).Should().Be(year);
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-calendarsupportsera", "CalendarSupportsEra")]
    public void Japanese_eras_start_on_their_first_day()
    {
        var cal = CalendarSystem.ForId("japanese")!;
        cal.EraOf(new CalendarYmd(1989, 1, 7)).Should().Be(("showa", 64));
        cal.EraOf(new CalendarYmd(1989, 1, 8)).Should().Be(("heisei", 1));
        cal.EraOf(new CalendarYmd(2019, 5, 1)).Should().Be(("reiwa", 1));
        cal.YearFromEra("heisei", 37).Should().Be(2025);
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-calendardatearithmeticyear", "CalendarDateArithmeticYear")]
    public void Persian_new_year_matches_official_dates()
    {
        var cal = CalendarSystem.ForId("persian")!;
        // A sample across the table, including 20, 21 and 22 March starts.
        foreach (var (year, marchDay) in new[] { (1206, 22), (1243, 20), (1281, 22), (1375, 20), (1403, 20), (1474, 20), (1498, 21) })
        {
            var days = cal.ToEpochDays(year, 1, 1);
            TemporalMath.EpochDaysToIsoDate(days).Should().Be(new IsoDate(year + 621, 3, marchDay));
            cal.FromEpochDays(days).Should().Be(new CalendarYmd(year, 1, 1));
            cal.FromEpochDays(days - 1).Should().Be(new CalendarYmd(year - 1, 12, cal.DaysInMonth(year - 1, 12)));
        }
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendarisotodate", "CalendarISOToDate")]
    public void Every_calendar_round_trips_day_by_day()
    {
        foreach (var id in new[] { "iso8601", "gregory", "buddhist", "roc", "japanese", "coptic", "ethiopic", "ethioaa", "indian", "persian", "islamic-civil", "islamic-tbla" })
        {
            AssertDailyRoundTrips(id);
        }
    }

    internal static void AssertDailyRoundTrips(string id)
    {
        var cal = CalendarSystem.ForId(id);
        var prev = cal.FromEpochDays(-800_000);
        for (var d = -800_000L + 1; d < 400_000; d++)
        {
            var ymd = cal.FromEpochDays(d);
            if (cal.ToEpochDays(ymd) != d || ymd.Day < 1 || ymd.Day > cal.DaysInMonth(ymd.Year, ymd.Month))
            {
                Assert.Fail($"{id}: epoch day {d} gives {ymd}, which does not convert back");
            }

            if (ymd.Day == 1 && ymd.Month == 1 &&
                (prev.Month != cal.MonthsInYear(prev.Year) || prev.Day != cal.DaysInMonth(prev.Year, prev.Month)))
            {
                Assert.Fail($"{id}: the day before {ymd} is {prev}, not the last day of its year");
            }

            prev = ymd;
        }
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-isoweekofyear", "ISOWeekOfYear")]
    [DataRow(2021, 1, 3, 53, 2020)]
    [DataRow(2021, 1, 4, 1, 2021)]
    [DataRow(2024, 12, 30, 1, 2025)]
    [DataRow(2026, 12, 31, 53, 2026)]
    [DataRow(2027, 1, 1, 53, 2026)]
    [DataRow(2005, 1, 1, 53, 2004)]
    [DataRow(2006, 1, 1, 52, 2005)]
    [DataRow(2008, 12, 29, 1, 2009)]
    [DataRow(2010, 1, 3, 53, 2009)]
    public void Iso_week_of_year(int y, int m, int d, int week, int weekYear) =>
        TemporalMath.IsoWeekOfYear(new IsoDate(y, m, d)).Should().Be((week, weekYear));

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-canonicalizecalendar", "CanonicalizeCalendar")]
    [DataRow("ISO8601", "iso8601")]
    [DataRow("islamicc", "islamic-civil")]
    [DataRow("ethiopic-amete-alem", "ethioaa")]
    [DataRow("Gregory", "gregory")]
    [DataRow("hebrew", "hebrew")]
    [DataRow("gregorian", null)]
    [DataRow("islamic", null)]
    [DataRow("islamic-rgsa", null)]
    [DataRow("", null)]
    [DataRow("\u0130so8601", null)]
    public void Canonicalize_calendar_id(string id, string? expected) =>
        CalendarSystem.Canonicalize(id).Should().Be(expected);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-parsemonthcode", "ParseMonthCode")]
    [DataRow("M01", 1, false)]
    [DataRow("M13", 13, false)]
    [DataRow("M05L", 5, true)]
    [DataRow("M00L", 0, true)]
    public void Parse_month_code(string s, int number, bool leap)
    {
        MonthCode.TryParse(s, out var code).Should().BeTrue();
        code.Should().Be(new MonthCode(number, leap));
        code.ToString().Should().Be(s);
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-parsemonthcode", "ParseMonthCode")]
    [DataRow("M00")]
    [DataRow("M1")]
    [DataRow("m01")]
    [DataRow("M01X")]
    [DataRow("M001")]
    public void Reject_bad_month_code(string s) => MonthCode.TryParse(s, out _).Should().BeFalse();

    private static IsoDate D(int y, int m, int d) => new(y, m, d);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendardateuntil", "CalendarDateUntil")]
    [DataRow(2020, 1, 31, 2020, 3, 1, "month", 0, 1, 0, 1)]
    [DataRow(2020, 3, 31, 2020, 2, 29, "month", 0, -1, 0, 0)]
    [DataRow(2020, 2, 29, 2021, 2, 28, "year", 0, 11, 0, 30)]
    [DataRow(2020, 2, 29, 2024, 2, 29, "year", 4, 0, 0, 0)]
    [DataRow(2021, 1, 1, 2021, 1, 11, "week", 0, 0, 1, 3)]
    [DataRow(2021, 1, 11, 2021, 1, 1, "week", 0, 0, -1, -3)]
    [DataRow(2021, 1, 11, 2021, 1, 1, "day", 0, 0, 0, -10)]
    public void Iso_date_until(int y1, int m1, int d1, int y2, int m2, int d2, string unit, int years, int months, int weeks, int days) =>
        TemporalCalendar.CalendarDateUntil("iso8601", D(y1, m1, d1), D(y2, m2, d2), Enum.Parse<TemporalUnit>(unit, ignoreCase: true))
            .Should().Be(new DateDuration(years, months, weeks, days));

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendardateadd", "CalendarDateAdd")]
    public void Iso_date_add_constrains_or_rejects()
    {
        var cal = TemporalCalendar.Get("iso8601");
        cal.TryDateAdd(D(2019, 1, 31), new DateDuration(0, 1, 0, 0), Overflow.Constrain, out var r).Should().BeTrue();
        r.Should().Be(D(2019, 2, 28));
        cal.TryDateAdd(D(2019, 1, 31), new DateDuration(0, 1, 0, 0), Overflow.Reject, out _).Should().BeFalse();
        cal.TryDateAdd(D(2020, 2, 29), new DateDuration(-1, -13, -1, -2), Overflow.Constrain, out r).Should().BeTrue();
        r.Should().Be(D(2018, 1, 20));
        cal.TryDateAdd(D(275760, 9, 13), new DateDuration(0, 0, 0, 1), Overflow.Constrain, out _).Should().BeFalse();
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendarresolvefields", "CalendarResolveFields")]
    public void Resolve_fields_orders_type_errors_before_range_errors()
    {
        var gregory = TemporalCalendar.Get("gregory");
        var conflictNoYear = new TemporalFields { MonthCode = "M05", Month = 6, Day = 1 };
        var act = () => gregory.ResolveFields(TemporalCalendar.ToCalendarFields(conflictNoYear), CalendarFieldsType.Date);
        act.Should().Throw<CalendarException>().Which.IsRangeError.Should().BeFalse();

        var conflict = conflictNoYear with { Year = 2020 };
        gregory.TryDateToIso(conflict, Overflow.Constrain, out _).Should().BeFalse();
        act = () => gregory.ResolveFields(TemporalCalendar.ToCalendarFields(conflict), CalendarFieldsType.Date);
        act.Should().Throw<CalendarException>().Which.IsRangeError.Should().BeTrue();
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-calendardatearithmeticyearforerayear", "CalendarDateArithmeticYearForEraYear")]
    public void Era_year_zero_remaps_to_the_other_era()
    {
        var gregory = TemporalCalendar.Get("gregory");
        gregory.TryDateToIso(new TemporalFields { Era = "ce", EraYear = 0, MonthCode = "M04", Day = 1 }, Overflow.Reject, out var r).Should().BeTrue();
        r.Should().Be(D(0, 4, 1));
        gregory.IsoToDate(r).Should().Match<CalendarDateRecord>(c => c.Era == "bce" && c.EraYear == 1);
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendarmonthdaytoisoreferencedate", "CalendarMonthDayToISOReferenceDate")]
    public void Month_day_reference_dates()
    {
        var iso = TemporalCalendar.Get("iso8601");
        iso.TryMonthDayToIsoReferenceDate(new TemporalFields { MonthCode = "M02", Day = 29 }, Overflow.Reject, out var r).Should().BeTrue();
        r.Should().Be(D(1972, 2, 29));
        iso.TryMonthDayToIsoReferenceDate(new TemporalFields { Year = 2021, Month = 2, Day = 29 }, Overflow.Constrain, out r).Should().BeTrue();
        r.Should().Be(D(1972, 2, 28));
        iso.TryMonthDayToIsoReferenceDate(new TemporalFields { Year = 2021, Month = 2, Day = 29 }, Overflow.Reject, out _).Should().BeFalse();

        // 2**53 - 1 is not a leap year, so its 29 February regulates like 2021's.
        iso.TryMonthDayToIsoReferenceDate(new TemporalFields { Year = 9007199254740991, MonthCode = "M02", Day = 29 }, Overflow.Constrain, out r).Should().BeTrue();
        r.Should().Be(D(1972, 2, 28));
        iso.TryMonthDayToIsoReferenceDate(new TemporalFields { Year = 9007199254740991, MonthCode = "M02", Day = 29 }, Overflow.Reject, out _).Should().BeFalse();

        var coptic = TemporalCalendar.Get("coptic");
        coptic.TryMonthDayToIsoReferenceDate(new TemporalFields { MonthCode = "M13", Day = 6 }, Overflow.Reject, out r).Should().BeTrue();
        TemporalCalendar.ToEpochDays(r).Should().BeLessThanOrEqualTo(TemporalCalendar.ToEpochDays(D(1972, 12, 31)));
        var c = coptic.IsoToDate(r);
        (c.MonthCode, c.Day).Should().Be(("M13", 6));
        c.InLeapYear.Should().BeTrue();
    }

    private static bool? ResolveAndReferenceThrowsRangeError(string calendar, CalendarFields fields)
    {
        var cal = TemporalCalendar.Get(calendar);
        try
        {
            cal.ResolveFields(fields, CalendarFieldsType.MonthDay);
            cal.MonthDayToReferenceEpochDays(fields, reject: false);
            return null;
        }
        catch (CalendarException e)
        {
            return e.IsRangeError;
        }
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-nonisomonthdaytoisoreferencedate", "NonISOMonthDayToISOReferenceDate")]
    [DataRow("gregory", -999_999, "M02", 29)]
    [DataRow("gregory", 999_999, "M02", 29)]
    [DataRow("coptic", -999_999, "M13", 6)]
    [DataRow("persian", 999_999, "M12", 30)]
    [DataRow("islamic-civil", -999_999, "M12", 30)]
    public void Month_day_with_a_year_outside_the_limits_is_a_range_error(string calendar, int year, string monthCode, int day)
    {
        MonthCode.TryParse(monthCode, out var code);
        ResolveAndReferenceThrowsRangeError(calendar, new CalendarFields { Year = year, MonthCode = code, Day = day })
            .Should().BeTrue();
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-nonisoresolvefields", "NonISOResolveFields")]
    public void Month_day_with_an_ordinal_month_needs_a_year()
    {
        MonthCode.TryParse("M05", out var code);
        ResolveAndReferenceThrowsRangeError("gregory", new CalendarFields { MonthCode = code, Month = 5, Day = 1 })
            .Should().BeFalse();
        ResolveAndReferenceThrowsRangeError("gregory", new CalendarFields { Month = 8, Day = 1 })
            .Should().BeFalse();
        ResolveAndReferenceThrowsRangeError("iso8601", new CalendarFields { MonthCode = code, Month = 5, Day = 1 })
            .Should().BeNull();
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-canonicalizeeraincalendar", "CanonicalizeEraInCalendar")]
    [DataRow("roc", "minguo")]
    [DataRow("roc", "before-roc")]
    [DataRow("roc", "minguo-qian")]
    [DataRow("gregory", "gregorian")]
    public void Era_names_outside_the_era_table_are_rejected(string calendar, string era) =>
        TemporalCalendar.Get(calendar).YearFromEra(era, 1).Should().BeNull();
}
