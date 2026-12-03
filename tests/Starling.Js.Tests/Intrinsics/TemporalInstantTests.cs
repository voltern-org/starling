// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.Instant, Date.prototype.toTemporalInstant and the time-zone-free
/// parts of Temporal.ZonedDateTime, run from script. Expected epoch values are
/// computed from the ISO strings by hand, not by the engine.</summary>
[TestClass]
public class TemporalInstantTests
{
    private const string Prelude = """
        function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
        """;

    private static string Run(string src)
    {
        var program = new JsParser(Prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant.from", "8.2.2 Temporal.Instant.from")]
    public void From_applies_the_offset_and_keeps_nanoseconds()
    {
        Run("String(Temporal.Instant.from('1976-11-18T15:23:30.123456789+05:30').epochNanoseconds)")
            .Should().Be("217158810123456789");
        Run("String(Temporal.Instant.from('2020-01-01T00:00Z').epochMilliseconds)")
            .Should().Be("1577836800000");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant.from", "8.2.2 Temporal.Instant.from")]
    public void From_rejects_bad_strings_with_range_error()
    {
        Run("errName(() => Temporal.Instant.from('2020-01-01T00:00'))").Should().Be("RangeError");
        Run("errName(() => Temporal.Instant.from('2020-13-01T00:00Z'))").Should().Be("RangeError");
        Run("errName(() => Temporal.Instant.from(42))").Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant", "8.1.1 Temporal.Instant")]
    public void Constructor_checks_the_epoch_limits()
    {
        Run("String(new Temporal.Instant(8640000000000000000000n).epochMilliseconds)").Should().Be("8640000000000000");
        Run("errName(() => new Temporal.Instant(8640000000000000000001n))").Should().Be("RangeError");
        Run("errName(() => new Temporal.Instant(-8640000000000000000001n))").Should().Be("RangeError");
        Run("errName(() => Temporal.Instant(0n))").Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant.prototype.tostring", "8.3.10 Temporal.Instant.prototype.toString")]
    public void ToString_formats_utc_with_the_requested_precision()
    {
        Run("new Temporal.Instant(1n).toString()").Should().Be("1970-01-01T00:00:00.000000001Z");
        Run("new Temporal.Instant(-1n).toString()").Should().Be("1969-12-31T23:59:59.999999999Z");
        Run("new Temporal.Instant(1_500_000_000n).toString({ fractionalSecondDigits: 0 })")
            .Should().Be("1970-01-01T00:00:01Z");
        Run("new Temporal.Instant(1_500_000_000n).toString({ smallestUnit: 'millisecond', roundingMode: 'ceil' })")
            .Should().Be("1970-01-01T00:00:01.500Z");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant.compare", "8.2.3 Temporal.Instant.compare")]
    public void Compare_equals_and_value_of()
    {
        Run("String(Temporal.Instant.compare(new Temporal.Instant(2n), '1970-01-01T00:00Z'))").Should().Be("1");
        Run("String(new Temporal.Instant(5n).equals(new Temporal.Instant(5n)))").Should().Be("true");
        Run("errName(() => new Temporal.Instant(0n) < new Temporal.Instant(1n))").Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-date.prototype.totemporalinstant", "Date.prototype.toTemporalInstant")]
    public void Date_to_temporal_instant_scales_milliseconds()
    {
        Run("String(new Date(-1).toTemporalInstant().epochNanoseconds)").Should().Be("-1000000");
        Run("errName(() => new Date(NaN).toTemporalInstant())").Should().Be("RangeError");
        Run("errName(() => Date.prototype.toTemporalInstant.call({}))").Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime", "6.1.1 Temporal.ZonedDateTime")]
    public void Zoned_date_time_constructor_validates_its_arguments()
    {
        Run("String(new Temporal.ZonedDateTime(12n, 'UTC').epochNanoseconds)").Should().Be("12");
        Run("errName(() => new Temporal.ZonedDateTime(0n, 'Mars/Olympus'))").Should().Be("RangeError");
        Run("errName(() => new Temporal.ZonedDateTime(0, 'UTC'))").Should().Be("TypeError");
        Run("errName(() => new Temporal.ZonedDateTime(8640000000000000000001n, 'UTC'))").Should().Be("RangeError");
        Run("errName(() => new Temporal.ZonedDateTime(0n, 'UTC').valueOf())").Should().Be("TypeError");
    }
}
