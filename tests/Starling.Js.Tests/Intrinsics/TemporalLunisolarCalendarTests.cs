// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Expected values come from test262 (intl402/Temporal/PlainDate/from/extreme-dates.js)
/// and from published Hebrew, Umm al-Qura, Chinese and Korean dates, not from the implementation.</summary>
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
    [DataRow("chinese", 1900, 1, 1, 1900, 1, 31)]
    [DataRow("chinese", 2023, 3, 1, 2023, 3, 22)]
    [DataRow("chinese", 2024, 1, 1, 2024, 2, 10)]
    [DataRow("chinese", 2025, 1, 1, 2025, 1, 29)]
    [DataRow("dangi", 2024, 1, 1, 2024, 2, 10)]
    public void Known_dates(string id, int y, int m, int d, int isoY, int isoM, int isoD)
    {
        var cal = CalendarSystem.ForId(id);
        var days = cal.ToEpochDays(y, m, d);
        TemporalMath.EpochDaysToIsoDate(days).Should().Be(new IsoDate(isoY, isoM, isoD));
        cal.FromEpochDays(days).Should().Be(new CalendarYmd(y, m, d));
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Calendar conversions")]
    public void Lunisolar_calendars_round_trip_day_by_day()
    {
        foreach (var id in new[] { "hebrew", "islamic-umalqura", "chinese", "dangi" })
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
    [DataRow("chinese", "M02L", 1, 1947)]
    [DataRow("chinese", "M03", 30, 1966)]
    [DataRow("dangi", "M03", 30, 1968)]
    [DataRow("chinese", "M11L", 10, 2033)]
    [DataRow("chinese", "M11L", 11, 2034)]
    [DataRow("chinese", "M12", 29, 1972)]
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

    // 2023 has a leap M02L in both calendars; 2024 has no leap month.
    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/", "Chinese and dangi month codes")]
    public void Chinese_leap_month_codes_skip_backward()
    {
        var cal = CalendarSystem.ForId("chinese");
        cal.MonthsInYear(2023).Should().Be(13);
        cal.MonthCodeOf(2023, 3).Should().Be(new MonthCode(2, true));
        cal.MonthCodeOf(2023, 4).Should().Be(new MonthCode(3, false));
        cal.TryMonthFromCode(2023, new MonthCode(2, true), out var month).Should().BeTrue();
        month.Should().Be(3);
        cal.TryMonthFromCode(2024, new MonthCode(2, true), out month).Should().BeFalse();
        month.Should().Be(2);
        cal.BalanceYearMonth(2023, 14).Should().Be((2024L, 1));
        cal.BalanceYearMonth(2024, 0).Should().Be((2023L, 13));
    }

    [TestMethod]
    [Spec("intl-era-monthcode", "https://tc39.es/proposal-intl-era-monthcode/#sec-temporal-nonisomonthdaytoisoreferencedate", "NonISOMonthDayToISOReferenceDate")]
    [DataRow("{ monthCode: 'M01L', day: 1 }", "undefined", "M01,1972-02-15")]
    [DataRow("{ monthCode: 'M01L', day: 1 }", "{ overflow: 'reject' }", "RangeError")]
    [DataRow("{ monthCode: 'M08L', day: 30 }", "undefined", "M08,1971-10-18")]
    [DataRow("{ monthCode: 'M05', day: 31 }", "{ overflow: 'reject' }", "RangeError")]
    public void Chinese_month_day_without_reference_year(string bag, string options, string expected)
    {
        var src = $"try {{ const d = Temporal.PlainMonthDay.from({{ ...{bag}, calendar: 'chinese' }}, {options}); d.monthCode + ',' + d.toString({{ calendarName: 'never' }}) }} catch (e) {{ e.constructor.name }}";
        new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram())).AsString.Should().Be(expected);
    }
}
