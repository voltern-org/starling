// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.PlainDate through script. The test262 Temporal tag is
/// skipped by default, so these keep the type under CI.</summary>
[TestClass]
public class TemporalPlainDateTests
{
    private const string Url = "https://tc39.es/proposal-temporal/#sec-";

    private static string Run(string src)
    {
        const string prelude = """
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            var d = new Temporal.PlainDate(2020, 2, 29);
            """;
        var program = new JsParser(prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", Url + "temporal-plaindate-constructor", "3.1 The Temporal.PlainDate Constructor")]
    [SpecFact]
    [DataRow("d.toString()", "2020-02-29")]
    [DataRow("new Temporal.PlainDate(2021, 2, 29)", "RangeError")]
    [DataRow("new Temporal.PlainDate(-1, 1, 1).toString()", "-000001-01-01")]
    [DataRow("new Temporal.PlainDate(10000, 1, 1).toString()", "+010000-01-01")]
    [DataRow("new Temporal.PlainDate(-271821, 4, 18)", "RangeError")]
    [DataRow("new Temporal.PlainDate(-271821, 4, 19).toString()", "-271821-04-19")]
    [DataRow("new Temporal.PlainDate(275760, 9, 14)", "RangeError")]
    [DataRow("new Temporal.PlainDate(2020, 1, 1, 'not-a-calendar')", "RangeError")]
    [DataRow("Temporal.PlainDate(2020, 1, 1)", "TypeError")]
    [DataRow("new Temporal.PlainDate(1e300, 1, 1)", "RangeError")]
    [DataRow("(() => { const nt = function () {}.bind(); Object.defineProperty(nt, 'prototype', { get() { throw new EvalError('read'); } }); return Reflect.construct(Temporal.PlainDate, [275760, 9, 14], nt); })()", "RangeError")]
    public void Constructor_validates_the_date_and_limits(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal-totemporaldate", "3.5.4 ToTemporalDate")]
    [SpecFact]
    [DataRow("Temporal.PlainDate.from({ year: 2021, month: 2, day: 31 }).toString()", "2021-02-28")]
    [DataRow("Temporal.PlainDate.from({ year: 2021, month: 2, day: 31 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainDate.from({ year: 2021, monthCode: 'M03', day: 1 }).toString()", "2021-03-01")]
    [DataRow("Temporal.PlainDate.from({ year: 2021, day: 1 })", "TypeError")]
    [DataRow("Temporal.PlainDate.from('2020-02-29T12:00+01:00[Europe/Paris]').toString()", "2020-02-29")]
    [DataRow("Temporal.PlainDate.from('2020-02-29T12:00Z')", "RangeError")]
    [DataRow("Temporal.PlainDate.from('2020-02-30')", "RangeError")]
    [DataRow("Temporal.PlainDate.from(d) === d", "false")]
    [DataRow("Temporal.PlainDate.from(42)", "TypeError")]
    public void From_reads_bags_and_strings_and_rejects_a_utc_designator(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "get-temporal.plaindate.prototype.weekofyear", "3.3.12 get Temporal.PlainDate.prototype.weekOfYear")]
    [SpecFact]
    [DataRow("[d.dayOfWeek, d.dayOfYear, d.weekOfYear, d.yearOfWeek].join()", "6,60,9,2020")]
    [DataRow("[d.daysInMonth, d.daysInYear, d.monthsInYear, d.inLeapYear, d.monthCode].join()", "29,366,12,true,M02")]
    [DataRow("var x = new Temporal.PlainDate(2021, 1, 1); [x.weekOfYear, x.yearOfWeek].join()", "53,2020")]
    [DataRow("var x = new Temporal.PlainDate(2024, 12, 30); [x.weekOfYear, x.yearOfWeek].join()", "1,2025")]
    public void Getters_follow_the_iso_week_calendar(string expr, string expected)
    {
        Run(expr).Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.plaindate.prototype.with", "3.3.23 Temporal.PlainDate.prototype.with")]
    [SpecFact]
    [DataRow("d.with({ month: 4, day: 31 }).toString()", "2020-04-30")]
    [DataRow("d.with({ month: 4, day: 31 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("d.with({ year: 2021 }).toString()", "2021-02-28")]
    [DataRow("d.with({ calendar: 'iso8601' })", "TypeError")]
    [DataRow("d.with({})", "TypeError")]
    public void With_merges_fields_and_constrains(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.plaindate.compare", "3.2.3 Temporal.PlainDate.compare")]
    [SpecFact]
    [DataRow("Temporal.PlainDate.compare(d, '2020-03-01')", "-1")]
    [DataRow("Temporal.PlainDate.compare('2020-03-01', d)", "1")]
    [DataRow("Temporal.PlainDate.compare(d, d.withCalendar('gregory'))", "0")]
    [DataRow("d.equals('2020-02-29')", "true")]
    [DataRow("d.equals(d.withCalendar('gregory'))", "false")]
    public void Compare_ignores_the_calendar_and_equals_does_not(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.plaindate.prototype.tostring", "3.3.30 Temporal.PlainDate.prototype.toString")]
    [SpecFact]
    [DataRow("d.toString({ calendarName: 'always' })", "2020-02-29[u-ca=iso8601]")]
    [DataRow("d.withCalendar('gregory').toString()", "2020-02-29[u-ca=gregory]")]
    [DataRow("d.withCalendar('gregory').toString({ calendarName: 'never' })", "2020-02-29")]
    [DataRow("d.withCalendar('gregory').toString({ calendarName: 'critical' })", "2020-02-29[!u-ca=gregory]")]
    [DataRow("d.toString({ calendarName: 'sometimes' })", "RangeError")]
    [DataRow("d.toJSON()", "2020-02-29")]
    [DataRow("d.valueOf()", "TypeError")]
    public void ToString_shows_the_calendar_as_asked(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal-differencetemporalplaindate", "3.5.14 DifferenceTemporalPlainDate")]
    [SpecFact]
    [DataRow("d.until('2021-03-01').toString()", "P366D")]
    [DataRow("Temporal.PlainDate.from('2020-01-15').until('2021-03-20', { largestUnit: 'year' }).toString()", "P1Y2M5D")]
    [DataRow("d.until('2020-05-20', { largestUnit: 'month', smallestUnit: 'month', roundingMode: 'halfExpand' }).toString()", "P3M")]
    [DataRow("d.until('2020-05-20', { largestUnit: 'month', smallestUnit: 'month' }).toString()", "P2M")]
    [DataRow("d.since('2020-03-05').toString()", "-P5D")]
    [DataRow("d.since('2020-01-01', { largestUnit: 'week' }).toString()", "P8W3D")]
    [DataRow("d.since('2020-01-01', { smallestUnit: 'week' }).toString()", "P8W")]
    [DataRow("d.since('2020-01-01', { smallestUnit: 'week', roundingMode: 'ceil' }).toString()", "P9W")]
    [DataRow("d.until('2020-03-05', { smallestUnit: 'hour' })", "RangeError")]
    [DataRow("d.until(d.withCalendar('gregory'))", "RangeError")]
    public void Until_and_since_round_relative_to_the_receiver(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal-adddurationtodate", "3.5.15 AddDurationToDate")]
    [SpecFact]
    [DataRow("d.add({ hours: 49 }).toString()", "2020-03-02")]
    [DataRow("d.subtract({ hours: 47 }).toString()", "2020-02-28")]
    [DataRow("d.add({ years: 1 }).toString()", "2021-02-28")]
    [DataRow("d.add({ years: 1 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("new Temporal.PlainDate(2020, 1, 31).add({ months: 1 }).toString()", "2020-02-29")]
    [DataRow("new Temporal.PlainDate(275760, 9, 13).add({ days: 1 })", "RangeError")]
    [DataRow("new Temporal.PlainDate(-271821, 4, 19).subtract({ days: 1 })", "RangeError")]
    public void Add_folds_whole_days_of_time_and_constrains_the_day(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.plaindate.prototype.tozoneddatetime", "3.3.29 Temporal.PlainDate.prototype.toZonedDateTime")]
    [SpecFact]
    [DataRow("new Temporal.PlainDate(2010, 10, 17).toZonedDateTime('America/Sao_Paulo').toString()", "2010-10-17T01:00:00-02:00[America/Sao_Paulo]")]
    [DataRow("d.toZonedDateTime({ timeZone: 'America/New_York', plainTime: { hour: 12, minute: 30 } }).toString()", "2020-02-29T12:30:00-05:00[America/New_York]")]
    [DataRow("new Temporal.PlainDate(2024, 3, 10).toZonedDateTime({ timeZone: 'America/New_York', plainTime: '02:30' }).toString()", "2024-03-10T03:30:00-04:00[America/New_York]")]
    [DataRow("d.toZonedDateTime({ timeZone: 'Mars/Olympus' })", "RangeError")]
    public void ToZonedDateTime_starts_the_day_after_a_midnight_gap(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }
}
