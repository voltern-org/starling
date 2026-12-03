// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Expected values come from test262 (intl402/Temporal/PlainDate/from/extreme-dates.js)
/// and from published Hebrew and Umm al-Qura dates, not from the implementation.</summary>
[TestClass]
public class TemporalLunisolarCalendarTests
{
    private const long MinDays = -100_000_001;
    private const long MaxDays = 100_000_000;

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Calendar limits")]
    [DataRow("hebrew", -268058, 11, 4, 279517, 10, 11)]
    [DataRow("islamic-umalqura", -280804, 3, 21, 283583, 5, 23)]
    public void Limits_convert_both_ways(string id, int minY, int minM, int minD, int maxY, int maxM, int maxD)
    {
        var cal = CalendarSystem.ForId(id);
        cal.FromEpochDays(MinDays).Should().Be(new CalendarYmd(minY, minM, minD));
        cal.FromEpochDays(MaxDays).Should().Be(new CalendarYmd(maxY, maxM, maxD));
        cal.ToEpochDays(minY, minM, minD).Should().Be(MinDays);
        cal.ToEpochDays(maxY, maxM, maxD).Should().Be(MaxDays);
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Calendar conversions")]
    [DataRow("hebrew", 5784, 1, 1, 2023, 9, 16)]
    [DataRow("hebrew", 5784, 6, 1, 2024, 2, 10)]
    [DataRow("hebrew", 5784, 7, 1, 2024, 3, 11)]
    [DataRow("hebrew", 5785, 1, 1, 2024, 10, 3)]
    [DataRow("islamic-umalqura", 1445, 1, 1, 2023, 7, 19)]
    [DataRow("islamic-umalqura", 1445, 9, 1, 2024, 3, 11)]
    [DataRow("islamic-umalqura", 1446, 1, 1, 2024, 7, 7)]
    public void Known_dates(string id, int y, int m, int d, int isoY, int isoM, int isoD)
    {
        var cal = CalendarSystem.ForId(id);
        var days = cal.ToEpochDays(y, m, d);
        TemporalMath.EpochDaysToIsoDate(days).Should().Be(new IsoDate(isoY, isoM, isoD));
        cal.FromEpochDays(days).Should().Be(new CalendarYmd(y, m, d));
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Calendar conversions")]
    public void Both_calendars_round_trip_day_by_day()
    {
        foreach (var id in new[] { "hebrew", "islamic-umalqura" })
        {
            var cal = CalendarSystem.ForId(id);
            var prev = cal.FromEpochDays(-800_000);
            for (var d = -800_000L + 1; d < 400_000; d++)
            {
                var ymd = cal.FromEpochDays(d);
                cal.ToEpochDays(ymd).Should().Be(d, $"{id} {ymd}");
                ymd.Day.Should().BeInRange(1, cal.DaysInMonth(ymd.Year, ymd.Month));
                if (ymd.Day == 1 && ymd.Month == 1)
                {
                    (prev.Month, prev.Day).Should().Be((cal.MonthsInYear(prev.Year), cal.DaysInMonth(prev.Year, prev.Month)), $"{id} {ymd}");
                }

                prev = ymd;
            }
        }
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Hebrew month codes")]
    public void Hebrew_adar_month_codes()
    {
        var cal = CalendarSystem.ForId("hebrew");
        cal.InLeapYear(5784).Should().BeTrue();
        cal.InLeapYear(5785).Should().BeFalse();
        cal.MonthCodeOf(5784, 6).Should().Be(new MonthCode(5, true));
        cal.MonthCodeOf(5784, 7).Should().Be(new MonthCode(6, false));
        cal.MonthCodeOf(5785, 6).Should().Be(new MonthCode(6, false));

        cal.TryMonthFromCode(5784, new MonthCode(5, true), out var month).Should().BeTrue();
        month.Should().Be(6);
        cal.TryMonthFromCode(5785, new MonthCode(5, true), out month).Should().BeFalse();
        month.Should().Be(6);
        cal.TryMonthFromCode(5784, new MonthCode(12, false), out month).Should().BeTrue();
        month.Should().Be(13);
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Hebrew month codes")]
    public void Hebrew_balance_walks_years_of_12_and_13_months()
    {
        var cal = CalendarSystem.ForId("hebrew");
        cal.BalanceYearMonth(5784, 14).Should().Be((5785L, 1));
        cal.BalanceYearMonth(5785, 13).Should().Be((5786L, 1));
        cal.BalanceYearMonth(5785, 0).Should().Be((5784L, 13));
        cal.BalanceYearMonth(5784, 1 + 235).Should().Be((5803L, 1));
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Month-day reference years")]
    [DataRow("hebrew", "M02", 30, 1971)]
    [DataRow("hebrew", "M04", 29, 1972)]
    [DataRow("hebrew", "M05L", 30, 1970)]
    [DataRow("islamic-umalqura", "M07", 30, 1969)]
    [DataRow("islamic-umalqura", "M12", 30, 1971)]
    public void Month_day_reference_years(string id, string monthCode, int day, int isoYear)
    {
        var cal = TemporalCalendar.Get(id);
        cal.TryMonthDayToIsoReferenceDate(new TemporalFields { MonthCode = monthCode, Day = day }, Overflow.Reject, out var r).Should().BeTrue();
        r.Year.Should().Be(isoYear);
        var c = cal.IsoToDate(r);
        (c.MonthCode, c.Day).Should().Be((monthCode, day));
    }

    // Hebrew 5784 is a leap year; ordinal 6 is Adar I (M05L), and 5785 ordinal 6 is Adar (M06).
    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-nonisodatesurpasses", "NonISODateSurpasses")]
    [DataRow(29, "Year", 1, 0, 0)]
    [DataRow(29, "Month", 0, 13, 0)]
    [DataRow(30, "Year", 0, 12, 29)]
    [DataRow(30, "Month", 0, 12, 29)]
    public void Hebrew_until_from_adar_i_constrains_before_comparing(int startDay, string unit, int years, int months, int days)
    {
        var cal = CalendarSystem.ForId("hebrew");
        var one = cal.ToEpochDays(5784, 6, startDay);
        var two = cal.ToEpochDays(5785, 6, 29);
        cal.DateUntil(one, two, Enum.Parse<TemporalUnit>(unit)).Should().Be(new DateDuration(years, months, 0, days));
    }

    // 5784 is a leap year (Adar I is ordinal 6); 5785 is common, where M05L constrains to ordinal 6.
    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-nonisoresolvefields", "NonISOResolveFields")]
    [DataRow("{ year: 5785, month: 5, monthCode: 'M05L', day: 1 }", "undefined", "RangeError")]
    [DataRow("{ year: 5785, month: 7, monthCode: 'M05L', day: 1 }", "undefined", "RangeError")]
    [DataRow("{ year: 5785, month: 6, monthCode: 'M05L', day: 1 }", "undefined", "M06,6")]
    [DataRow("{ year: 5785, month: 6, monthCode: 'M05L', day: 1 }", "{ overflow: 'reject' }", "RangeError")]
    [DataRow("{ year: 5785, monthCode: 'M05L', day: 1 }", "undefined", "M06,6")]
    [DataRow("{ year: 5785, monthCode: 'M05L', day: 1 }", "{ overflow: 'reject' }", "RangeError")]
    [DataRow("{ year: 5784, month: 6, monthCode: 'M05L', day: 1 }", "{ overflow: 'reject' }", "M05L,6")]
    [DataRow("{ year: 5784, month: 7, monthCode: 'M05L', day: 1 }", "undefined", "RangeError")]
    public void Hebrew_month_must_agree_with_constrained_leap_month_code(string bag, string options, string expected)
    {
        var src = $"try {{ const d = Temporal.PlainDate.from({{ ...{bag}, calendar: 'hebrew' }}, {options}); d.monthCode + ',' + d.month }} catch (e) {{ e.constructor.name }}";
        new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram())).AsString.Should().Be(expected);
    }
}
