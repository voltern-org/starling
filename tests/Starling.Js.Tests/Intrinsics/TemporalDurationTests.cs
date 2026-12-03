// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.Duration through script. The test262 Temporal tag is
/// skipped by default, so these keep the type under CI.</summary>
[TestClass]
public class TemporalDurationTests
{
    private static string Run(string src)
    {
        const string prelude = """
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            var D = Temporal.Duration;
            """;
        var program = new JsParser(prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration", "7.1.1 Temporal.Duration")]
    [SpecFact]
    [DataRow("new D(1, 2, 3, 4, 5, 6, 7, 8, 9, 10).toString()", "P1Y2M3W4DT5H6M7.00800901S")]
    [DataRow("new D().toString()", "PT0S")]
    [DataRow("Object.is(new D(-0).years, 0)", "true")]
    [DataRow("new D(1, -1)", "RangeError")]
    [DataRow("new D(0.5)", "RangeError")]
    [DataRow("new D(2 ** 32)", "RangeError")]
    [DataRow("D(1)", "TypeError")]
    public void Constructor_requires_integers_of_one_sign_within_limits(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporalduration", "7.5.12 ToTemporalDuration")]
    [SpecFact]
    [DataRow("D.from({ hours: 1, minutes: -0 }).toString()", "PT1H")]
    [DataRow("D.from('P1Y2DT3.5S').toString()", "P1Y2DT3.5S")]
    [DataRow("D.from('PT1.5H').toString()", "PT1H30M")]
    [DataRow("D.from({})", "TypeError")]
    [DataRow("D.from({ hours: 1.5 })", "RangeError")]
    [DataRow("D.from('P1Y-2D')", "RangeError")]
    [DataRow("D.from(5)", "TypeError")]
    public void From_accepts_durations_strings_and_bags(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporalduration", "7.5.12 ToTemporalDuration")]
    [SpecFact]
    public void From_reads_bag_fields_in_alphabetical_order()
    {
        Run("""
            var log = [];
            var bag = {};
            for (const k of ['years', 'hours', 'days', 'nanoseconds', 'minutes']) {
              Object.defineProperty(bag, k, { get() { log.push(k); return 0; } });
            }
            errName(() => D.from(bag));
            log.join();
            """).Should().Be("days,hours,minutes,nanoseconds,years");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.compare", "7.2.3 Temporal.Duration.compare")]
    [SpecFact]
    [DataRow("D.compare({ hours: 25 }, { days: 1 })", "1")]
    [DataRow("D.compare('PT1H', { minutes: 60 })", "0")]
    [DataRow("D.compare({ seconds: -1 }, { nanoseconds: 1 })", "-1")]
    [DataRow("D.compare({ months: 1 }, { days: 30 })", "RangeError")]
    public void Compare_uses_exact_time_and_24_hour_days(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-adddurations", "7.5.41 AddDurations")]
    [SpecFact]
    [DataRow("D.from({ hours: 23 }).add({ hours: 2 }).toString()", "PT25H")]
    [DataRow("D.from({ days: 1 }).add({ hours: 1 }).toString()", "P1DT1H")]
    [DataRow("D.from({ hours: 1 }).subtract({ minutes: 90 }).toString()", "-PT30M")]
    [DataRow("D.from({ months: 1 }).add({ days: 1 })", "RangeError")]
    [DataRow("D.from({ seconds: Number.MAX_SAFE_INTEGER }).add({ seconds: 1 })", "RangeError")]
    public void Add_and_subtract_balance_up_to_the_larger_largest_unit(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.prototype.round", "7.3.20 Temporal.Duration.prototype.round")]
    [SpecFact]
    [DataRow("D.from({ hours: 1, minutes: 30 }).round('hour').toString()", "PT2H")]
    [DataRow("D.from({ minutes: 44 }).round({ smallestUnit: 'minute', roundingIncrement: 15, roundingMode: 'floor' }).toString()", "PT30M")]
    [DataRow("D.from({ hours: 36 }).round({ largestUnit: 'day' }).toString()", "P1DT12H")]
    [DataRow("D.from({ hours: 36 }).round({ smallestUnit: 'day' }).toString()", "P2D")]
    [DataRow("D.from({ hours: 1 }).round({})", "RangeError")]
    [DataRow("D.from({ days: 1 }).round({ largestUnit: 'month' })", "RangeError")]
    [DataRow("D.from({ hours: 1 }).round({ smallestUnit: 'minute', roundingIncrement: 7 })", "RangeError")]
    [DataRow("D.from({ hours: 1 }).round()", "TypeError")]
    public void Round_without_relativeTo_rounds_time_and_24_hour_days(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.prototype.total", "7.3.21 Temporal.Duration.prototype.total")]
    [SpecFact]
    [DataRow("D.from({ hours: 1, minutes: 30 }).total('hour')", "1.5")]
    [DataRow("D.from({ days: 1 }).total({ unit: 'minute' })", "1440")]
    [DataRow("D.from({ nanoseconds: 1 }).total('hour') === 1 / 3.6e12", "true")]
    [DataRow("D.from({ months: 1 }).total('day')", "RangeError")]
    [DataRow("D.from({ hours: 1 }).total({})", "RangeError")]
    [DataRow("D.from({ hours: 1 }).total()", "TypeError")]
    public void Total_without_relativeTo_is_the_exact_quotient(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.prototype.tostring", "7.3.22 Temporal.Duration.prototype.toString")]
    [SpecFact]
    [DataRow("D.from({ seconds: 1, milliseconds: 500 }).toString({ fractionalSecondDigits: 0 })", "PT1S")]
    [DataRow("D.from({ seconds: 1, milliseconds: 500 }).toString({ smallestUnit: 'second', roundingMode: 'halfExpand' })", "PT2S")]
    [DataRow("D.from({ minutes: 1, seconds: 59, milliseconds: 999 }).toString({ smallestUnit: 'second', roundingMode: 'ceil' })", "PT2M0S")]
    [DataRow("new D().toString({ fractionalSecondDigits: 2 })", "PT0.00S")]
    [DataRow("D.from({ hours: -1 }).toString()", "-PT1H")]
    [DataRow("D.from({ weeks: 1 }).toJSON()", "P1W")]
    [DataRow("D.from({ hours: 1 }).toString({ smallestUnit: 'minute' })", "RangeError")]
    public void ToString_applies_precision_and_rounding(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.prototype.with", "7.3.15 Temporal.Duration.prototype.with")]
    [SpecFact]
    [DataRow("D.from({ hours: 1 }).with({ minutes: 5 }).toString()", "PT1H5M")]
    [DataRow("D.from({ minutes: 5 }).with({ hours: -1 })", "RangeError")]
    [DataRow("D.from({ minutes: 5 }).with({})", "TypeError")]
    public void With_replaces_the_given_fields(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.duration.prototype.negated", "7.3.16 Temporal.Duration.prototype.negated")]
    [SpecFact]
    [DataRow("D.from({ days: 2 }).negated().toString()", "-P2D")]
    [DataRow("Object.is(new D().negated().hours, 0)", "true")]
    [DataRow("D.from({ days: -2 }).abs().toString()", "P2D")]
    [DataRow("D.from({ days: -2 }).sign", "-1")]
    [DataRow("new D().blank", "true")]
    public void Negated_abs_and_sign(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-gettemporalrelativetooption", "13.19 GetTemporalRelativeToOption")]
    [SpecFact]
    [DataRow("D.compare({ months: 1 }, { days: 30 }, { relativeTo: '2021-02-01' })", "-1")]
    [DataRow("D.compare({ months: 1 }, { days: 30 }, { relativeTo: '2021-01-01' })", "1")]
    [DataRow("D.from({ days: 45 }).round({ largestUnit: 'month', relativeTo: '2020-01-01' }).toString()", "P1M14D")]
    [DataRow("D.from({ hours: 25 }).round({ largestUnit: 'day', relativeTo: { year: 2020, month: 1, day: 1 } }).toString()", "P1DT1H")]
    [DataRow("D.from({ months: 1 }).total({ unit: 'day', relativeTo: '2020-02-01' })", "29")]
    [DataRow("D.from({ days: 29 }).total({ unit: 'month', relativeTo: '2020-01-31' })", "1")]
    [DataRow("D.from({ months: 1 }).total({ unit: 'day', relativeTo: 5 })", "TypeError")]
    [DataRow("D.from({ months: 1 }).total({ unit: 'day', relativeTo: 'garbage' })", "RangeError")]
    [DataRow("D.from({ days: 45 }).round({ smallestUnit: 'month', relativeTo: '2020-01-01' }).toString()", "P1M")]
    [DataRow("D.from({ hours: 25 }).round({ largestUnit: 'day', smallestUnit: 'hour', roundingIncrement: 2, relativeTo: '2020-01-01' }).toString()", "P1DT2H")]
    [DataRow("D.compare({ days: 1 }, { days: 2 }, { relativeTo: { year: 2020, month: 1, day: 1, timeZone: 'UTC' } })", "-1")]
    [DataRow("D.compare({ days: 1 }, { days: 2 }, { relativeTo: '2020-01-01[UTC]' })", "-1")]
    [DataRow("D.compare({ days: 1 }, { days: 2 }, { relativeTo: '2020-01-01[Not/AZone]' })", "RangeError")]
    [DataRow("D.compare({ days: 1 }, { days: 2 }, { relativeTo: '2020-01-01T00:00Z' })", "RangeError")]
    [DataRow("D.compare({ days: 1 }, { days: 2 }, { relativeTo: { year: 2020, month: 1, day: 1, get calendar() { throw new EvalError(); } } })", "EvalError")]
    public void RelativeTo_a_plain_date_resolves_calendar_units(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    // America/New_York moves from -05:00 to -04:00 at 2024-03-10T02:00, so that day lasts 23 hours,
    // and back to -05:00 at 2024-11-03T02:00, so that day lasts 25 hours.
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-gettemporalrelativetooption", "13.19 GetTemporalRelativeToOption")]
    [SpecFact]
    [DataRow("D.compare({ days: 1 }, { hours: 24 }, { relativeTo: '2024-03-10T00:00[America/New_York]' })", "-1")]
    [DataRow("D.compare({ days: 1 }, { hours: 24 }, { relativeTo: '2024-03-10' })", "0")]
    [DataRow("D.from({ hours: 47 }).total({ unit: 'day', relativeTo: '2024-03-09T12:00[America/New_York]' })", "2")]
    [DataRow("D.from({ hours: 47 }).round({ largestUnit: 'day', relativeTo: '2024-03-09T12:00[America/New_York]' }).toString()", "P2D")]
    [DataRow("D.from({ days: 1 }).total({ unit: 'hour', relativeTo: '2024-03-10T05:00Z[America/New_York]' })", "23")]
    [DataRow("D.from({ days: 1 }).total({ unit: 'hour', relativeTo: { year: 2024, month: 3, day: 10, timeZone: 'America/New_York' } })", "23")]
    [DataRow("D.from({ days: 1 }).total({ unit: 'hour', relativeTo: '2024-03-10T00:00-07:00[America/New_York]' })", "RangeError")]
    [DataRow("D.from({ days: -1 }).total({ unit: 'hour', relativeTo: '2024-11-04T00:00[America/New_York]' })", "-25")]
    [DataRow("D.from({ hours: -25 }).round({ largestUnit: 'day', relativeTo: '2024-11-04T00:00[America/New_York]' }).toString()", "-P1D")]
    public void RelativeTo_a_zoned_date_time_uses_real_day_lengths(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.prototype.add", "4.3.9 Temporal.PlainTime.prototype.add")]
    [SpecFact]
    [DataRow("new Temporal.PlainTime(23, 30).add({ hours: 1 }).toString()", "00:30:00")]
    [DataRow("new Temporal.PlainTime(12).add(D.from('PT45M')).toString()", "12:45:00")]
    [DataRow("new Temporal.PlainTime(12).until(new Temporal.PlainTime(13, 30)).toString()", "PT1H30M")]
    public void PlainTime_arithmetic_uses_durations(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }
}
