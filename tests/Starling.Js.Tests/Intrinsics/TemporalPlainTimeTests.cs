// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.PlainTime through script. The test262 Temporal tag is
/// skipped by default, so these keep the type under CI.</summary>
[TestClass]
public class TemporalPlainTimeTests
{
    private static string Run(string src)
    {
        const string prelude = """
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            """;
        var program = new JsParser(prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime", "4.1.1 Temporal.PlainTime")]
    [SpecFact]
    [DataRow("new Temporal.PlainTime(12, 34.9, 56, 987, 654, 321).toString()", "12:34:56.987654321")]
    [DataRow("new Temporal.PlainTime().toString()", "00:00:00")]
    [DataRow("new Temporal.PlainTime(24)", "RangeError")]
    [DataRow("new Temporal.PlainTime(Infinity)", "RangeError")]
    [DataRow("Temporal.PlainTime(1)", "TypeError")]
    public void Constructor_truncates_fields_and_rejects_invalid_times(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporaltime", "4.5.6 ToTemporalTime")]
    [SpecFact]
    [DataRow("Temporal.PlainTime.from({ hour: 25, minute: 70 }).toString()", "23:59:00")]
    [DataRow("Temporal.PlainTime.from({ hour: 25 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("Temporal.PlainTime.from({})", "TypeError")]
    [DataRow("Temporal.PlainTime.from('T12:30:15.5').toString()", "12:30:15.5")]
    [DataRow("Temporal.PlainTime.from('2020-01-01T08:00[u-ca=iso8601]').toString()", "08:00:00")]
    [DataRow("Temporal.PlainTime.from('12:00Z')", "RangeError")]
    [DataRow("Temporal.PlainTime.from(1200)", "TypeError")]
    public void From_accepts_bags_and_strings(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.prototype.round", "4.3.13 Temporal.PlainTime.prototype.round")]
    [SpecFact]
    [DataRow("'hour'", "13:00:00")]
    [DataRow("{ smallestUnit: 'minutes', roundingIncrement: 15, roundingMode: 'floor' }", "12:30:00")]
    [DataRow("{ smallestUnit: 'minute', roundingIncrement: 7 }", "RangeError")]
    [DataRow("{ smallestUnit: 'day' }", "RangeError")]
    [DataRow("{}", "RangeError")]
    [DataRow("undefined", "TypeError")]
    public void Round_uses_unit_increment_and_mode(string arg, string expected)
    {
        Run($"errName(() => new Temporal.PlainTime(12, 34, 56).round({arg}).toString())").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.prototype.tostring", "4.3.17 Temporal.PlainTime.prototype.toString")]
    [SpecFact]
    [DataRow("{ fractionalSecondDigits: 2 }", "23:59:59.99")]
    [DataRow("{ smallestUnit: 'minute', roundingMode: 'ceil' }", "00:00")]
    [DataRow("{ smallestUnit: 'hour' }", "RangeError")]
    [DataRow("null", "TypeError")]
    public void ToString_rounds_to_the_requested_precision_and_wraps(string options, string expected)
    {
        Run($"errName(() => new Temporal.PlainTime(23, 59, 59, 999, 999, 999).toString({options}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.prototype.with", "4.3.5 Temporal.PlainTime.prototype.with")]
    [SpecFact]
    [DataRow("{ minute: 5 }", "12:05:56")]
    [DataRow("{ second: 60 }", "12:34:59")]
    [DataRow("{ second: 60 }, { overflow: 'reject' }", "RangeError")]
    [DataRow("{ calendar: 'iso8601', hour: 1 }", "TypeError")]
    [DataRow("{ days: 1 }", "TypeError")]
    public void With_merges_partial_fields(string args, string expected)
    {
        Run($"errName(() => new Temporal.PlainTime(12, 34, 56).with({args}).toString())").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.compare", "4.2.3 Temporal.PlainTime.compare")]
    [SpecFact]
    public void Compare_and_equals_order_times()
    {
        Run("""
            const a = new Temporal.PlainTime(1, 2, 3), b = Temporal.PlainTime.from('01:02:03.000000001');
            [Temporal.PlainTime.compare(a, b), Temporal.PlainTime.compare(b, a), a.equals('01:02:03'), errName(() => a.valueOf())].join()
            """).Should().Be("-1,1,true,TypeError");
    }
}
