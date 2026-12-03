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

    // America/Los_Angeles: 2020-03-08 02:00 to 03:00 is skipped (gap);
    // 2020-11-01 01:00 to 02:00 happens twice (overlap). Epoch seconds from tzdata.
    private const string Gap = "'2020-03-08T02:30[America/Los_Angeles]'";

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-disambiguatepossibleepochnanoseconds", "DisambiguatePossibleEpochNanoseconds")]
    [DataRow("compatible", "1583663400")]
    [DataRow("later", "1583663400")]
    [DataRow("earlier", "1583659800")]
    [DataRow("reject", "RangeError")]
    public void From_resolves_a_wall_time_in_a_gap(string disambiguation, string expected) =>
        Run($"errName(() => Temporal.ZonedDateTime.from({Gap}, {{ disambiguation: '{disambiguation}' }}).epochMilliseconds / 1000)")
            .Should().Be(expected);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-interpretisodatetimeoffset", "InterpretISODateTimeOffset")]
    [DataRow("-08:00", "use", "1604223000")]
    [DataRow("-08:00", "prefer", "1604223000")]
    [DataRow("-08:00", "reject", "1604223000")]
    [DataRow("-08:00", "ignore", "1604219400")]
    [DataRow("-06:00", "use", "1604215800")]
    [DataRow("-06:00", "prefer", "1604219400")]
    [DataRow("-06:00", "ignore", "1604219400")]
    [DataRow("-06:00", "reject", "RangeError")]
    public void From_applies_the_offset_option_in_an_overlap(string offset, string option, string expected) =>
        Run($"errName(() => Temporal.ZonedDateTime.from('2020-11-01T01:30{offset}[America/Los_Angeles]', {{ offset: '{option}' }}).epochMilliseconds / 1000)")
            .Should().Be(expected);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.with", "Temporal.ZonedDateTime.prototype.with")]
    [DataRow("prefer", "1604223000")]
    [DataRow("use", "1604223000")]
    [DataRow("ignore", "1604219400")]
    public void With_keeps_the_offset_in_an_overlap_by_option(string option, string expected) =>
        Run($"String(new Temporal.ZonedDateTime(1604223000000000000n, 'America/Los_Angeles').with({{ minute: 30 }}, {{ offset: '{option}' }}).epochMilliseconds / 1000)")
            .Should().Be(expected);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.with", "Temporal.ZonedDateTime.prototype.with")]
    public void With_into_a_gap_follows_disambiguation()
    {
        const string Start = "new Temporal.ZonedDateTime(1583654400000000000n, 'America/Los_Angeles')";
        Run($"String({Start}.with({{ hour: 2, minute: 30 }}).epochMilliseconds / 1000)").Should().Be("1583663400");
        Run($"String({Start}.with({{ hour: 2, minute: 30 }}, {{ disambiguation: 'earlier' }}).epochMilliseconds / 1000)")
            .Should().Be("1583659800");
        Run($"errName(() => {Start}.with({{ hour: 2, minute: 30 }}, {{ disambiguation: 'reject' }}))").Should().Be("RangeError");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.equals", "Temporal.ZonedDateTime.prototype.equals")]
    public void Equals_treats_a_link_as_its_primary_zone()
    {
        Run("String(new Temporal.ZonedDateTime(0n, 'Asia/Calcutta').equals(new Temporal.ZonedDateTime(0n, 'Asia/Kolkata')))")
            .Should().Be("true");
        Run("new Temporal.ZonedDateTime(0n, 'asia/calcutta').timeZoneId").Should().Be("Asia/Calcutta");
        Run("String(new Temporal.ZonedDateTime(0n, 'Asia/Calcutta').equals(new Temporal.ZonedDateTime(0n, 'Asia/Colombo')))")
            .Should().Be("false");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.epochmilliseconds", "get Temporal.ZonedDateTime.prototype.epochMilliseconds")]
    public void Epoch_milliseconds_round_toward_negative_infinity()
    {
        Run("String(new Temporal.ZonedDateTime(-1n, 'UTC').epochMilliseconds)").Should().Be("-1");
        Run("String(new Temporal.ZonedDateTime(-1000001n, 'UTC').epochMilliseconds)").Should().Be("-2");
        Run("String(new Temporal.Instant(-1n).epochMilliseconds)").Should().Be("-1");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.withplaintime", "Temporal.ZonedDateTime.prototype.withPlainTime")]
    public void With_plain_time_defaults_to_the_start_of_day()
    {
        const string Day = "new Temporal.ZonedDateTime(1583663400000000000n, 'America/Los_Angeles')";
        Run($"String({Day}.withPlainTime().epochMilliseconds / 1000)").Should().Be("1583654400");
        Run($"String({Day}.withPlainTime('12:00').epochMilliseconds / 1000)").Should().Be("1583694000");
        Run($"String({Day}.toPlainTime() instanceof Temporal.PlainTime)").Should().Be("true");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-roundtemporalinstant", "RoundTemporalInstant")]
    [DataRow("halfExpand", "-1000000000")]
    [DataRow("trunc", "-2000000000")]
    [DataRow("expand", "-1000000000")]
    [DataRow("floor", "-2000000000")]
    public void Round_treats_negative_instants_as_if_positive(string mode, string expected) =>
        Run($"String(new Temporal.Instant(-1500000000n).round({{ smallestUnit: 'second', roundingMode: '{mode}' }}).epochNanoseconds)")
            .Should().Be(expected);

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.instant.prototype.tostring", "Temporal.Instant.prototype.toString")]
    public void ToString_rounds_negative_instants_down()
    {
        Run("new Temporal.Instant(-1500000000n).toString({ smallestUnit: 'second' })").Should().Be("1969-12-31T23:59:58Z");
        Run("new Temporal.Instant(-1n).toString({ timeZone: '-01:00' })").Should().Be("1969-12-31T22:59:59.999999999-01:00");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-differencetemporalinstant", "DifferenceTemporalInstant")]
    public void Until_and_since_cross_the_epoch()
    {
        Run("new Temporal.Instant(-1000000000n).until(new Temporal.Instant(500000000n)).toString()").Should().Be("PT1.5S");
        Run("new Temporal.Instant(-1000000000n).since(new Temporal.Instant(500000000n)).toString()").Should().Be("-PT1.5S");
        Run("new Temporal.Instant(-1000000000n).until(new Temporal.Instant(500000000n), { smallestUnit: 'second' }).toString()")
            .Should().Be("PT1S");
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-adddurationtoinstant", "AddDurationToInstant")]
    public void Add_checks_the_instant_limits()
    {
        const string Max = "new Temporal.Instant(8640000000000000000000n)";
        const string Min = "new Temporal.Instant(-8640000000000000000000n)";
        Run($"errName(() => {Max}.add({{ nanoseconds: 1 }}))").Should().Be("RangeError");
        Run($"String({Max}.add({{ nanoseconds: -1 }}).epochNanoseconds)").Should().Be("8639999999999999999999");
        Run($"errName(() => {Min}.subtract({{ nanoseconds: 1 }}))").Should().Be("RangeError");
        Run($"errName(() => {Min}.add({{ days: 1 }}))").Should().Be("RangeError");
        Run($"String({Min}.add({{ hours: 1 }}).epochNanoseconds)").Should().Be("-8639999996400000000000");
    }
}
