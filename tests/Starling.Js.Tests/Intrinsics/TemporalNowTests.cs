// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.Now, driven from script.</summary>
[TestClass]
public class TemporalNowTests
{
    private static string Run(string src)
    {
        var runtime = new JsRuntime();
        var program = new JsParser("""
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            """ + src).ParseProgram();
        return new JsVm(runtime).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-now-object", "2 The Temporal.Now Object")]
    [SpecFact]
    public void Now_is_a_plain_object_with_its_tag_and_six_functions() =>
        Run("""
            [Object.prototype.toString.call(Temporal.Now),
             Object.getPrototypeOf(Temporal.Now) === Object.prototype,
             ['timeZoneId', 'instant', 'plainDateTimeISO', 'zonedDateTimeISO', 'plainDateISO', 'plainTimeISO']
               .map(n => n + '/' + Temporal.Now[n].length).join()].join(' ')
            """).Should().Be("[object Temporal.Now] true " +
            "timeZoneId/0,instant/0,plainDateTimeISO/0,zonedDateTimeISO/0,plainDateISO/0,plainTimeISO/0");

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.now.instant", "2.2.2 Temporal.Now.instant")]
    [SpecFact]
    public void Each_function_returns_its_type() =>
        Run("""
            [typeof Temporal.Now.timeZoneId(),
             Temporal.Now.instant() instanceof Temporal.Instant,
             Temporal.Now.plainDateTimeISO('UTC') instanceof Temporal.PlainDateTime,
             Temporal.Now.zonedDateTimeISO('+01:00') instanceof Temporal.ZonedDateTime,
             Temporal.Now.plainDateISO() instanceof Temporal.PlainDate,
             Temporal.Now.plainTimeISO('UTC') instanceof Temporal.PlainTime].join()
            """).Should().Be("string,true,true,true,true,true");

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-systemdatetime", "2.3.4 SystemDateTime")]
    [SpecFact]
    [DataRow("'Mars/Olympus_Mons'", "RangeError")]
    [DataRow("'2020-01-01T00:00+01:00[Europe/Paris]'", "true")]
    [DataRow("'europe/paris'", "true")]
    [DataRow("'-02:30'", "true")]
    [DataRow("'2020-01-01'", "RangeError")]
    [DataRow("42", "TypeError")]
    [DataRow("null", "TypeError")]
    public void A_time_zone_argument_is_validated(string timeZone, string expected) =>
        Run($"errName(() => Temporal.Now.plainDateISO({timeZone}) instanceof Temporal.PlainDate)").Should().Be(expected);

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-systemtimezoneidentifier", "2.3.1 SystemTimeZoneIdentifier")]
    [SpecFact]
    public void Time_zone_id_is_a_primary_identifier() =>
        Run("""
            const id = Temporal.Now.timeZoneId();
            String(id === 'UTC' || Intl.supportedValuesOf('timeZone').includes(id))
            """).Should().Be("true");
}
