// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.PlainYearMonth and Temporal.PlainMonthDay, driven from script.</summary>
[TestClass]
public class TemporalPlainYearMonthTests
{
    private static string Run(string src)
    {
        var program = new JsParser("""
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            """ + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plainyearmonth.from", "9.2.2 Temporal.PlainYearMonth.from")]
    [SpecFact]
    [DataRow("Temporal.PlainYearMonth.from('2019-06')", "2019-06")]
    [DataRow("new Temporal.PlainYearMonth(2019, 6, 'gregory', 15)", "2019-06-15[u-ca=gregory]")]
    [DataRow("Temporal.PlainYearMonth.from({ year: 2021, month: 13 })", "2021-12")]
    [DataRow("Temporal.PlainYearMonth.from({ year: 2021, month: 13 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainYearMonth.from({ era: 'reiwa', eraYear: 2, monthCode: 'M03', calendar: 'japanese' })", "2020-03-01[u-ca=japanese]")]
    [DataRow("Temporal.PlainYearMonth.from({ year: 2021, month: 6, calendar: 'mars' })", "RangeError")]
    [DataRow("Temporal.PlainYearMonth.from({ year: 2021 })", "TypeError")]
    public void Year_month_from(string expression, string expected) =>
        Run($"errName(() => {expression})").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-get-temporal.plainyearmonth.prototype.daysinmonth", "9.3 Properties of the Temporal.PlainYearMonth Prototype Object")]
    [SpecFact]
    public void Year_month_getters_and_comparison() =>
        Run("""
            const ym = Temporal.PlainYearMonth.from('2020-02');
            const coptic = Temporal.PlainYearMonth.from({ year: 1739, monthCode: 'M13', calendar: 'coptic' });
            [ym.year, ym.month, ym.monthCode, ym.daysInMonth, ym.daysInYear, ym.monthsInYear, ym.inLeapYear,
             coptic.monthsInYear, coptic.daysInMonth, coptic.inLeapYear,
             Temporal.PlainYearMonth.compare('2019-06', '2019-07'), ym.equals('2020-02'),
             errName(() => ym.valueOf())].join()
            """).Should().Be("2020,2,M02,29,366,12,true,13,6,true,-1,true,TypeError");

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-plainyearmonth-constructor", "9.1.1 Temporal.PlainYearMonth")]
    [SpecFact]
    [DataRow("new Temporal.PlainYearMonth(2019, 6)", "2019-06")]
    [DataRow("new Temporal.PlainYearMonth(2019, 13)", "RangeError")]
    [DataRow("new Temporal.PlainYearMonth(275760, 10)", "RangeError")]
    [DataRow("new Temporal.PlainYearMonth(-271821, 4)", "-271821-04")]
    [DataRow("new Temporal.PlainYearMonth(2019, 6, 42)", "TypeError")]
    [DataRow("new Temporal.PlainMonthDay(2, 29)", "02-29")]
    [DataRow("new Temporal.PlainMonthDay(2, 29, 'iso8601', 2021)", "RangeError")]
    [DataRow("new Temporal.PlainMonthDay(4, 18, 'iso8601', -271821)", "RangeError")]
    [DataRow("new Temporal.PlainMonthDay(12, 1, 'gregory', 1972)", "1972-12-01[u-ca=gregory]")]
    public void Constructors(string expression, string expected) =>
        Run($"errName(() => String({expression}))").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-adddurationtoyearmonth", "9.5.9 AddDurationToYearMonth")]
    [SpecFact]
    [DataRow("ym.add({ years: 1, months: 7 })", "2021-01")]
    [DataRow("ym.subtract('P1Y13M')", "2017-05")]
    [DataRow("ym.add({ days: 1 })", "RangeError")]
    [DataRow("ym.add({ years: 1, months: -1 })", "RangeError")]
    [DataRow("Temporal.PlainYearMonth.from('275760-09').add({ months: 1 })", "RangeError")]
    [DataRow("Temporal.PlainYearMonth.from({ year: 1738, monthCode: 'M12', calendar: 'coptic' }).add({ months: 2 }).monthCode", "M01")]
    public void Add_and_subtract(string expression, string expected) =>
        Run($"const ym = Temporal.PlainYearMonth.from('2019-06'); errName(() => String({expression}))").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-differencetemporalplainyearmonth", "9.5.8 DifferenceTemporalPlainYearMonth")]
    [SpecFact]
    [DataRow("ym.until('2021-01')", "P1Y7M")]
    [DataRow("ym.until('2021-01', { largestUnit: 'month' })", "P19M")]
    [DataRow("ym.since('2021-01')", "-P1Y7M")]
    [DataRow("ym.until('2021-01', { smallestUnit: 'year', roundingMode: 'halfExpand' })", "P2Y")]
    [DataRow("ym.until('2021-01', { smallestUnit: 'year', roundingMode: 'trunc' })", "P1Y")]
    [DataRow("ym.until('2020-05', { smallestUnit: 'month', roundingIncrement: 5 })", "P10M")]
    [DataRow("ym.until('2020-05', { smallestUnit: 'year', roundingMode: 'ceil' })", "P1Y")]
    [DataRow("ym.since('2018-12', { smallestUnit: 'year', roundingMode: 'floor' })", "PT0S")]
    [DataRow("ym.since('2018-12', { smallestUnit: 'year', roundingMode: 'ceil' })", "P1Y")]
    [DataRow("ym.until('2019-06', { smallestUnit: 'day' })", "RangeError")]
    [DataRow("ym.until(Temporal.PlainYearMonth.from({ year: 2019, month: 6, calendar: 'gregory' }))", "RangeError")]
    public void Until_and_since_with_rounding(string expression, string expected) =>
        Run($"const ym = Temporal.PlainYearMonth.from('2019-06'); errName(() => String({expression}))").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plainyearmonth.prototype.with", "9.3.20 Temporal.PlainYearMonth.prototype.with")]
    [SpecFact]
    [DataRow("ym.with({ month: 12 })", "2019-12")]
    [DataRow("ym.with({ monthCode: 'M01', year: 2020 })", "2020-01")]
    [DataRow("ym.with({ month: 13 })", "2019-12")]
    [DataRow("ym.with({ month: 13 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("ym.with({})", "TypeError")]
    [DataRow("ym.with({ calendar: 'iso8601', month: 1 })", "TypeError")]
    public void With(string expression, string expected) =>
        Run($"const ym = Temporal.PlainYearMonth.from('2019-06'); errName(() => String({expression}))").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plainyearmonth.prototype.tostring", "9.3.24 Temporal.PlainYearMonth.prototype.toString")]
    [SpecFact]
    [DataRow("ym.toString()", "2019-06")]
    [DataRow("ym.toString({ calendarName: 'always' })", "2019-06-01[u-ca=iso8601]")]
    [DataRow("ym.toString({ calendarName: 'critical' })", "2019-06-01[!u-ca=iso8601]")]
    [DataRow("ym.toString({ calendarName: 'never' })", "2019-06")]
    [DataRow("ym.toString({ calendarName: 'bogus' })", "RangeError")]
    [DataRow("md.toString({ calendarName: 'always' })", "1972-02-29[u-ca=iso8601]")]
    [DataRow("ym.toJSON()", "2019-06")]
    [DataRow("Temporal.PlainYearMonth.from('-000001-06').toString()", "-000001-06")]
    public void To_string_options(string expression, string expected) =>
        Run($"const ym = Temporal.PlainYearMonth.from('2019-06'); const md = Temporal.PlainMonthDay.from('--02-29'); errName(() => String({expression}))")
            .Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plainyearmonth.prototype.toplaindate", "9.3.27 Temporal.PlainYearMonth.prototype.toPlainDate")]
    [SpecFact]
    [DataRow("Temporal.PlainYearMonth.from('2019-02').toPlainDate({ day: 31 })", "2019-02-28")]
    [DataRow("Temporal.PlainYearMonth.from('2019-02').toPlainDate({})", "TypeError")]
    [DataRow("Temporal.PlainMonthDay.from('--02-29').toPlainDate({ year: 2021 })", "2021-02-28")]
    [DataRow("Temporal.PlainMonthDay.from('--02-29').toPlainDate({ year: 2024 })", "2024-02-29")]
    [DataRow("Temporal.PlainMonthDay.from('--02-29').toPlainDate(2024)", "TypeError")]
    public void To_plain_date(string expression, string expected) =>
        RunToIsoDate(expression).Should().Be(expected);

    private static string RunToIsoDate(string expression)
    {
        var program = new JsParser($"try {{ {expression} }} catch (e) {{ e.constructor.name }}").ParseProgram();
        var result = new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program));
        if (result.IsString)
        {
            return result.AsString;
        }

        var d = ((PlainDateObject)result.AsObject).Date;
        return $"{d.Year:D4}-{d.Month:D2}-{d.Day:D2}";
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-roundrelativeduration", "7.5.44 RoundRelativeDuration")]
    [SpecFact]
    [DataRow("new Temporal.PlainYearMonth(2019, 6, undefined, 15).until('2019-06', { smallestUnit: 'year' })", "PT0S")]
    [DataRow("new Temporal.PlainYearMonth(2019, 6, undefined, 15).since('2019-06', { smallestUnit: 'month' , roundingIncrement: 2 })", "PT0S")]
    public void Equal_year_months_with_different_reference_days_round_to_zero(string expression, string expected) =>
        Run($"errName(() => {expression})").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plainmonthday.from", "10.2.2 Temporal.PlainMonthDay.from")]
    [SpecFact]
    [DataRow("Temporal.PlainMonthDay.from('--02-29')", "02-29")]
    [DataRow("Temporal.PlainMonthDay.from({ monthCode: 'M02', day: 30 })", "02-29")]
    [DataRow("Temporal.PlainMonthDay.from({ monthCode: 'M02', day: 30 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainMonthDay.from({ year: 2021, month: 2, day: 29 })", "02-28")]
    [DataRow("Temporal.PlainMonthDay.from({ year: 2 ** 53 - 1, monthCode: 'M02', day: 29 })", "02-28")]
    [DataRow("Temporal.PlainMonthDay.from({ year: 2 ** 53 - 1, monthCode: 'M02', day: 29 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainMonthDay.from({ year: 1e300, monthCode: 'M02', day: 29 })", "02-29")]
    [DataRow("Temporal.PlainMonthDay.from({ year: -1e300, monthCode: 'M02', day: 29 }, { overflow: 'reject' })", "02-29")]
    [DataRow("Temporal.PlainMonthDay.from({ month: 8, day: 1, calendar: 'gregory' })", "TypeError")]
    [DataRow("Temporal.PlainMonthDay.from({ monthCode: 'M03', day: 15 }).with({ day: 31 })", "03-31")]
    public void Month_day_from(string expression, string expected) =>
        Run($"errName(() => {expression})").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-calendarmonthdaytoisoreferencedate", "12.3.27 CalendarMonthDayToISOReferenceDate")]
    [SpecFact]
    public void Month_day_in_another_calendar_keeps_its_month_code() =>
        Run("""
            const md = Temporal.PlainMonthDay.from({ monthCode: 'M13', day: 6, calendar: 'coptic' });
            [md.monthCode, md.day, md.calendarId, md.equals(md), errName(() => md.valueOf())].join()
            """).Should().Be("M13,6,coptic,true,TypeError");
}
