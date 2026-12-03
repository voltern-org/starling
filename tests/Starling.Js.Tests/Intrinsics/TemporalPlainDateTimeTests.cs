// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.PlainDateTime through script. The test262 Temporal tag is
/// skipped by default, so these keep the type under CI.</summary>
[TestClass]
public class TemporalPlainDateTimeTests
{
    private static string Run(string src)
    {
        const string prelude = """
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            var dt = new Temporal.PlainDateTime(2020, 2, 29, 12, 34, 56, 987, 654, 321);
            """;
        var program = new JsParser(prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime", "5.1.1 Temporal.PlainDateTime")]
    [SpecFact]
    [DataRow("dt.toString()", "2020-02-29T12:34:56.987654321")]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 1).toString()", "2020-01-01T00:00:00")]
    [DataRow("new Temporal.PlainDateTime(2021, 2, 29)", "RangeError")]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 1, 24)", "RangeError")]
    [DataRow("new Temporal.PlainDateTime(-271821, 4, 19)", "RangeError")]
    [DataRow("new Temporal.PlainDateTime(-271821, 4, 19, 0, 0, 0, 0, 0, 1).toString()", "-271821-04-19T00:00:00.000000001")]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 1, 0, 0, 0, 0, 0, 0, 'not-a-calendar')", "RangeError")]
    [DataRow("Temporal.PlainDateTime(2020, 1, 1)", "TypeError")]
    public void Constructor_validates_fields_and_limits(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-createtemporaldatetime", "5.5.5 CreateTemporalDateTime")]
    [SpecFact]
    public void Constructor_checks_the_limits_before_reading_the_new_target_prototype()
    {
        Run("""
            var read = false;
            var nt = new Proxy(function () {}, { get(t, k, r) { if (k === 'prototype') { read = true; } return Reflect.get(t, k, r); } });
            var name = errName(() => Reflect.construct(Temporal.PlainDateTime, [275760, 9, 14], nt));
            name + ' ' + read
            """).Should().Be("RangeError false");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporaldatetime", "5.5.6 ToTemporalDateTime")]
    [SpecFact]
    [DataRow("Temporal.PlainDateTime.from({ year: 2021, month: 2, day: 31, hour: 25 }).toString()", "2021-02-28T23:00:00")]
    [DataRow("Temporal.PlainDateTime.from({ year: 2021, month: 2, day: 31 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainDateTime.from({ year: 2021, monthCode: 'M03', day: 1 }).toString()", "2021-03-01T00:00:00")]
    [DataRow("Temporal.PlainDateTime.from({ year: 2021, day: 1 })", "TypeError")]
    [DataRow("Temporal.PlainDateTime.from('2021-03-01T08:30[u-ca=iso8601]').toString()", "2021-03-01T08:30:00")]
    [DataRow("Temporal.PlainDateTime.from('2021-03-01T08:30Z')", "RangeError")]
    [DataRow("Temporal.PlainDateTime.from(dt) !== dt", "true")]
    public void From_accepts_bags_strings_and_instances(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.with", "5.3.25 Temporal.PlainDateTime.prototype.with")]
    [SpecFact]
    [DataRow("dt.with({ day: 31 }).toString()", "2020-02-29T12:34:56.987654321")]
    [DataRow("dt.with({ year: 2021 }).toString()", "2021-02-28T12:34:56.987654321")]
    [DataRow("dt.with({ hour: 1, nanosecond: 0 }).toString()", "2020-02-29T01:34:56.987654")]
    [DataRow("dt.with({ year: 2021 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("dt.with({ calendar: 'iso8601' })", "TypeError")]
    [DataRow("dt.with({})", "TypeError")]
    [DataRow("dt.withPlainTime().toString()", "2020-02-29T00:00:00")]
    public void With_merges_fields_and_rejects_partial_objects(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.round", "5.3.32 Temporal.PlainDateTime.prototype.round")]
    [SpecFact]
    [DataRow("'hour'", "2020-02-29T13:00:00")]
    [DataRow("{ smallestUnit: 'day' }", "2020-03-01T00:00:00")]
    [DataRow("{ smallestUnit: 'minutes', roundingIncrement: 15, roundingMode: 'floor' }", "2020-02-29T12:30:00")]
    [DataRow("{ smallestUnit: 'day', roundingIncrement: 2 }", "RangeError")]
    [DataRow("{ smallestUnit: 'month' }", "RangeError")]
    [DataRow("undefined", "TypeError")]
    public void Round_uses_unit_increment_and_mode(string arg, string expected)
    {
        Run($"errName(() => dt.round({arg}).toString())").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.tostring", "5.3.34 Temporal.PlainDateTime.prototype.toString")]
    [SpecFact]
    [DataRow("{ fractionalSecondDigits: 2 }", "2020-02-29T12:34:56.98")]
    [DataRow("{ smallestUnit: 'minute', roundingMode: 'ceil' }", "2020-02-29T12:35")]
    [DataRow("{ calendarName: 'always' }", "2020-02-29T12:34:56.987654321[u-ca=iso8601]")]
    [DataRow("{ calendarName: 'critical', smallestUnit: 'second' }", "2020-02-29T12:34:56[!u-ca=iso8601]")]
    [DataRow("{ smallestUnit: 'hour' }", "RangeError")]
    public void ToString_applies_precision_and_calendar_options(string arg, string expected)
    {
        Run($"errName(() => dt.toString({arg}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.compare", "5.2.3 Temporal.PlainDateTime.compare")]
    [SpecFact]
    [DataRow("Temporal.PlainDateTime.compare(dt, '2020-02-29T12:34:56.987654322')", "-1")]
    [DataRow("Temporal.PlainDateTime.compare('2020-03-01', dt)", "1")]
    [DataRow("Temporal.PlainDateTime.compare(dt, { year: 2020 })", "TypeError")]
    [DataRow("dt.equals('2020-02-29T12:34:56.987654321')", "true")]
    [DataRow("dt.equals({ year: 2020, month: 2, day: 29 })", "false")]
    [DataRow("dt.toPlainTime().toString()", "12:34:56.987654321")]
    [DataRow("dt.valueOf()", "TypeError")]
    public void Compare_and_equals_order_by_date_then_time(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-adddurationtodatetime", "5.5.18 AddDurationToDateTime")]
    [SpecFact]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 1, 1).subtract({ hours: 2 }).toString()", "2019-12-31T23:00:00")]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 31, 23).add({ months: 1, hours: 2 }).toString()", "2020-03-01T01:00:00")]
    [DataRow("new Temporal.PlainDateTime(275760, 9, 13).add({ days: 1 })", "RangeError")]
    [DataRow("new Temporal.PlainDateTime(2020, 1, 31).add({ months: 1 }, { overflow: 'reject' })", "RangeError")]
    public void Add_and_subtract_balance_time_into_days(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-differencetemporalplaindatetime", "5.5.17 DifferenceTemporalPlainDateTime")]
    [SpecFact]
    [DataRow("b.since(a, { smallestUnit: 'hour', roundingMode: 'ceil' }).toString()", "PT2H")]
    [DataRow("b.until(a, { smallestUnit: 'hour', roundingMode: 'ceil' }).toString()", "-PT1H")]
    [DataRow("a.until(b.withCalendar('gregory'))", "RangeError")]
    [DataRow("a.until('2021-03-01T00:00', { largestUnit: 'months' }).toString()", "P14M")]
    public void Until_and_since_round_with_the_negated_mode_for_since(string expr, string expected)
    {
        Run($"var a = new Temporal.PlainDateTime(2020, 1, 1); var b = new Temporal.PlainDateTime(2020, 1, 1, 1, 30); errName(() => {expr})")
            .Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.tozoneddatetime", "5.3.38 Temporal.PlainDateTime.prototype.toZonedDateTime")]
    [SpecFact]
    [DataRow("dt.toZonedDateTime('Europe/Berlin').toString()", "2020-02-29T12:34:56.987654321+01:00[Europe/Berlin]")]
    [DataRow("String(dt.toZonedDateTime('UTC').epochNanoseconds - dt.toZonedDateTime('+05:30').epochNanoseconds)", "19800000000000")]
    [DataRow("dt.toZonedDateTime('UTC', { disambiguation: 'other' })", "RangeError")]
    [DataRow("dt.toZonedDateTime()", "TypeError")]
    public void ToZonedDateTime_rejects_bad_arguments(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.tozoneddatetime", "5.3.38 Temporal.PlainDateTime.prototype.toZonedDateTime")]
    [SpecFact]
    [DataRow("UTC", 0L)]
    [DataRow("+05:30", -19_800L)]
    [DataRow("Europe/Berlin", -3_600L)]
    public void ToZonedDateTime_interprets_the_wall_time_in_the_zone(string zone, long offsetSeconds)
    {
        // 2020-02-29T12:00 UTC is 1582977600 seconds after the epoch; Berlin is at +01:00 in February.
        var program = new JsParser($"new Temporal.PlainDateTime(2020, 2, 29, 12).toZonedDateTime('{zone}')").ParseProgram();
        var zdt = (ZonedDateTimeObject)new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsObject;
        zdt.EpochNs.Should().Be((new BigInteger(1_582_977_600L) + offsetSeconds) * 1_000_000_000);
        zdt.TimeZone.Identifier.Should().Be(zone);
        zdt.Calendar.Should().Be("iso8601");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindatetime.prototype.withcalendar", "5.3.27 Temporal.PlainDateTime.prototype.withCalendar")]
    [SpecFact]
    [DataRow("dt.withCalendar('gregory').calendarId", "gregory")]
    [DataRow("dt.withCalendar('gregory').era", "ce")]
    [DataRow("dt.withCalendar('gregory').equals(dt)", "false")]
    [DataRow("dt.withCalendar('not-a-calendar')", "RangeError")]
    [DataRow("dt.withCalendar()", "TypeError")]
    public void WithCalendar_keeps_the_date_time(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-get-temporal.plaindatetime.prototype.year", "5.3.4 get Temporal.PlainDateTime.prototype.year")]
    [SpecFact]
    [DataRow("[dt.year, dt.month, dt.monthCode, dt.day].join()", "2020,2,M02,29")]
    [DataRow("[dt.dayOfWeek, dt.dayOfYear, dt.weekOfYear, dt.yearOfWeek].join()", "6,60,9,2020")]
    [DataRow("[dt.daysInWeek, dt.daysInMonth, dt.daysInYear, dt.monthsInYear, dt.inLeapYear].join()", "7,29,366,12,true")]
    [DataRow("[dt.hour, dt.minute, dt.second, dt.millisecond, dt.microsecond, dt.nanosecond].join()", "12,34,56,987,654,321")]
    [DataRow("[dt.era, dt.eraYear].join()", ",")]
    [DataRow("Object.getOwnPropertyDescriptor(Temporal.PlainDateTime.prototype, 'year').get.call({})", "TypeError")]
    public void Getters_read_date_calendar_and_time_fields(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }
}
