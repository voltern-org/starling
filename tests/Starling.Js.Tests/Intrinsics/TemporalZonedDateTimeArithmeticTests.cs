// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Temporal.ZonedDateTime rounding, day length and transitions
/// through script. Expected instants come from the IANA rules of zones whose
/// rules have not changed for these dates.</summary>
[TestClass]
public class TemporalZonedDateTimeArithmeticTests
{
    private const string Url = "https://tc39.es/proposal-temporal/#sec-";

    private static string Run(string src)
    {
        const string prelude = """
            function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
            function z(text) { return Temporal.ZonedDateTime.from(text); }
            """;
        var program = new JsParser(prelude + src).ParseProgram();
        return new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", Url + "get-temporal.zoneddatetime.prototype.hoursinday", "6.3.23 get Temporal.ZonedDateTime.prototype.hoursInDay")]
    [SpecFact]
    [DataRow("2024-03-10T12:00[America/New_York]", "23")]
    [DataRow("2024-11-03T12:00[America/New_York]", "25")]
    [DataRow("2024-03-11T12:00[America/New_York]", "24")]
    [DataRow("2024-04-07T12:00[Australia/Lord_Howe]", "24.5")]
    [DataRow("2024-10-06T12:00[Australia/Lord_Howe]", "23.5")]
    [DataRow("2024-03-10T12:00[+05:30]", "24")]
    public void HoursInDay_is_the_length_between_two_starts_of_day(string text, string expected)
    {
        Run($"String(z('{text}').hoursInDay)").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.zoneddatetime.prototype.startofday", "6.3.45 Temporal.ZonedDateTime.prototype.startOfDay")]
    [SpecFact]
    [DataRow("2024-03-10T12:00[America/New_York]", "2024-03-10T00:00:00-05:00[America/New_York]")]
    [DataRow("2010-10-17T12:00[America/Sao_Paulo]", "2010-10-17T01:00:00-02:00[America/Sao_Paulo]")]
    public void StartOfDay_skips_a_midnight_gap(string text, string expected)
    {
        Run($"z('{text}').startOfDay().toString()").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.zoneddatetime.prototype.round", "6.3.39 Temporal.ZonedDateTime.prototype.round")]
    [SpecFact]
    [DataRow("z('2024-03-10T13:45[America/New_York]').round('day')", "2024-03-11T00:00:00-04:00[America/New_York]")]
    [DataRow("z('2024-03-10T11:45[America/New_York]').round('day')", "2024-03-10T00:00:00-05:00[America/New_York]")]
    [DataRow("z('2024-03-10T01:50[America/New_York]').round({ smallestUnit: 'hour' })", "2024-03-10T03:00:00-04:00[America/New_York]")]
    [DataRow("z('2024-11-03T01:40-04:00[America/New_York]').round({ smallestUnit: 'minute', roundingIncrement: 30 })", "2024-11-03T01:30:00-04:00[America/New_York]")]
    [DataRow("z('2024-11-03T01:40-05:00[America/New_York]').round({ smallestUnit: 'minute', roundingIncrement: 30 })", "2024-11-03T01:30:00-05:00[America/New_York]")]
    // Antarctica/Casey moved from +11:00 to +08:00 at 2010-03-05T02:00, so 23:10+08:00 on 03-04 comes after 03-05 starts.
    [DataRow("z('2010-03-04T23:10+08:00[Antarctica/Casey]').round({ smallestUnit: 'day', roundingMode: 'floor' })", "2010-03-04T00:00:00+11:00[Antarctica/Casey]")]
    [DataRow("z('2010-03-04T23:10+08:00[Antarctica/Casey]').round({ smallestUnit: 'day', roundingMode: 'ceil' })", "2010-03-05T00:00:00+11:00[Antarctica/Casey]")]
    [DataRow("z('2024-03-10T12:00[UTC]').round({ smallestUnit: 'day', roundingIncrement: 2 })", "RangeError")]
    [DataRow("z('2024-03-10T12:00[UTC]').round({ smallestUnit: 'month' })", "RangeError")]
    [DataRow("z('2024-03-10T12:00[UTC]').round({})", "RangeError")]
    [DataRow("z('2024-03-10T12:00[UTC]').round()", "TypeError")]
    public void Round_keeps_the_offset_of_a_repeated_time_and_rounds_days_by_their_length(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal.zoneddatetime.prototype.gettimezonetransition", "6.3.46 Temporal.ZonedDateTime.prototype.getTimeZoneTransition")]
    [SpecFact]
    [DataRow("z('2024-01-01T00:00[America/New_York]').getTimeZoneTransition('next')", "2024-03-10T03:00:00-04:00[America/New_York]")]
    [DataRow("z('2024-01-01T00:00[America/New_York]').getTimeZoneTransition({ direction: 'previous' })", "2023-11-05T01:00:00-05:00[America/New_York]")]
    [DataRow("z('2024-03-10T03:00[America/New_York]').getTimeZoneTransition('previous')", "2023-11-05T01:00:00-05:00[America/New_York]")]
    [DataRow("z('2024-01-01T00:00[UTC]').getTimeZoneTransition('next')", "null")]
    [DataRow("z('2024-01-01T00:00[+05:00]').getTimeZoneTransition('previous')", "null")]
    [DataRow("z('2024-01-01T00:00[UTC]').getTimeZoneTransition()", "TypeError")]
    [DataRow("z('2024-01-01T00:00[UTC]').getTimeZoneTransition({})", "RangeError")]
    [DataRow("z('2024-01-01T00:00[UTC]').getTimeZoneTransition('sideways')", "RangeError")]
    public void GetTimeZoneTransition_returns_the_adjacent_transition_or_null(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal-addzoneddatetime", "6.5.5 AddZonedDateTime")]
    [SpecFact]
    [DataRow("z('2024-03-09T02:30[America/New_York]').add({ days: 1 })", "2024-03-10T03:30:00-04:00[America/New_York]")]
    [DataRow("z('2024-03-09T02:30[America/New_York]').add({ hours: 24 })", "2024-03-10T03:30:00-04:00[America/New_York]")]
    [DataRow("z('2024-11-02T01:30[America/New_York]').add({ days: 1 })", "2024-11-03T01:30:00-04:00[America/New_York]")]
    [DataRow("z('2024-11-02T01:30[America/New_York]').add({ hours: 24 })", "2024-11-03T01:30:00-04:00[America/New_York]")]
    [DataRow("z('2024-11-02T01:30[America/New_York]').add({ hours: 25 })", "2024-11-03T01:30:00-05:00[America/New_York]")]
    [DataRow("z('2024-01-31T02:30[America/New_York]').add({ months: 1 })", "2024-02-29T02:30:00-05:00[America/New_York]")]
    [DataRow("z('2024-01-31T02:30[America/New_York]').add({ months: 1 }, { overflow: 'reject' })", "RangeError")]
    [DataRow("z('2024-03-11T02:30[America/New_York]').subtract({ days: 1, minutes: 1 })", "2024-03-10T03:29:00-04:00[America/New_York]")]
    [DataRow("z('+275760-09-13T00:00[UTC]').add({ nanoseconds: 1 })", "RangeError")]
    [DataRow("z('2011-12-29T12:00[Pacific/Apia]').add({ days: 1 })", "2011-12-31T12:00:00+14:00[Pacific/Apia]")]
    [DataRow("z('2011-12-29T12:00[Pacific/Apia]').add({ days: 1 }).hoursInDay", "24")]
    [DataRow("z('-271821-04-20T00:00[UTC]').subtract({ nanoseconds: 1 })", "RangeError")]
    public void Add_moves_the_wall_date_then_the_exact_time(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }

    [Spec("temporal", Url + "temporal-differencetemporalzoneddatetime", "6.5.9 DifferenceTemporalZonedDateTime")]
    [SpecFact]
    [DataRow("z('2024-03-09T12:00[America/New_York]').until(z('2024-03-11T11:00[America/New_York]'), { largestUnit: 'day' })", "P1DT23H")]
    [DataRow("z('2024-03-11T11:00[America/New_York]').until(z('2024-03-09T12:00[America/New_York]'), { largestUnit: 'day' })", "-P1DT22H")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').since(z('2024-03-11T11:00[America/New_York]'), { largestUnit: 'day' })", "-P1DT23H")]
    [DataRow("z('2024-03-09T02:30[America/New_York]').until(z('2024-03-10T03:00[America/New_York]'), { largestUnit: 'day' })", "PT23H30M")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').until(z('2024-03-11T11:00[America/New_York]'))", "PT46H")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').until(z('2024-03-11T11:00[America/New_York]'), { largestUnit: 'day', smallestUnit: 'day', roundingMode: 'halfExpand' })", "P2D")]
    [DataRow("z('2024-01-31T00:00[America/New_York]').until(z('2024-03-01T00:00[America/New_York]'), { largestUnit: 'month' })", "P1M1D")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').until(z('2024-03-11T11:00[Europe/Paris]'), { largestUnit: 'day' })", "RangeError")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').until(z('2024-03-11T11:00[Europe/Paris]'))", "PT41H")]
    [DataRow("z('2011-12-29T12:00[Pacific/Apia]').until(z('2011-12-31T12:00[Pacific/Apia]'), { largestUnit: 'day' })", "P2D")]
    [DataRow("z('2011-12-29T12:00[Pacific/Apia]').until(z('2011-12-31T12:00[Pacific/Apia]'))", "PT24H")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').since(z('2024-03-11T11:00[America/New_York]'), { largestUnit: 'day', smallestUnit: 'day', roundingMode: 'floor' })", "-P2D")]
    [DataRow("z('2024-03-09T12:00[America/New_York]').since(z('2024-03-11T11:00[America/New_York]'), { largestUnit: 'day', smallestUnit: 'day', roundingMode: 'ceil' })", "-P1D")]
    [DataRow("z('-271821-04-20T00:00[UTC]').until(z('+275760-09-13T00:00[UTC]'))", "PT4800000000H")]
    public void Until_counts_calendar_days_by_wall_time_and_hours_by_exact_time(string expr, string expected)
    {
        Run($"errName(() => {expr})").Should().Be(expected);
    }
}
