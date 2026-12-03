using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>JS-surface tests for the Date intrinsic (B4-2). Uses the invariant
/// UTC locale; getTimezoneOffset always returns 0 here, so local + UTC getters
/// produce identical values.</summary>
[TestClass]
public class DateTests
{
    [TestMethod]
    public void Date_now_returns_finite_number()
    {
        var v = Run("Date.now();");
        v.IsNumber.Should().BeTrue();
        double.IsFinite(v.AsNumber).Should().BeTrue();
    }

    [TestMethod]
    public void Date_epoch_isoString_is_1970()
    {
        Run("new Date(0).toISOString();").AsString.Should().Be("1970-01-01T00:00:00.000Z");
    }

    [TestMethod]
    public void Date_parse_iso_and_getter()
    {
        Run("new Date('2024-01-15T10:30:00Z').getUTCFullYear();").AsNumber.Should().Be(2024);
        Run("new Date('2024-01-15T10:30:00Z').getUTCHours();").AsNumber.Should().Be(10);
    }

    [TestMethod]
    public void Date_parse_invalid_string_is_NaN()
    {
        double.IsNaN(Run("new Date('not a date').getTime();").AsNumber).Should().BeTrue();
    }

    [TestMethod]
    public void Date_parse_empty_string_is_NaN()
    {
        double.IsNaN(Run("Date.parse('');").AsNumber).Should().BeTrue();
    }

    [TestMethod]
    public void Date_year_month_day_constructor()
    {
        Run("new Date(2024, 0, 15).getMonth();").AsNumber.Should().Be(0);
        Run("new Date(2024, 0, 15).getDate();").AsNumber.Should().Be(15);
        Run("new Date(2024, 11, 31).getMonth();").AsNumber.Should().Be(11);
        Run("new Date(2024, 0, 15).getFullYear();").AsNumber.Should().Be(2024);
    }

    [TestMethod]
    public void Date_parse_matches_constructor_string_overload()
    {
        Run("Date.parse('2024-01-15') - new Date('2024-01-15').getTime();").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Date_getDay_returns_weekday()
    {
        // 2024-01-15 is a Monday.
        Run("new Date('2024-01-15T00:00:00Z').getUTCDay();").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Date_setFullYear_mutates_and_returns_new_timestamp()
    {
        Run("var d = new Date(0); d.setFullYear(2030); d.getUTCFullYear();").AsNumber.Should().Be(2030);
    }

    [TestMethod]
    public void Date_setTime_replaces_time_value()
    {
        Run("var d = new Date(0); d.setTime(86400000); d.getUTCDate();").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Date_json_stringify_emits_isoString()
    {
        Run("JSON.stringify(new Date(0));").AsString.Should().Be("\"1970-01-01T00:00:00.000Z\"");
    }

    [TestMethod]
    public void Date_json_stringify_invalid_date_returns_null()
    {
        Run("JSON.stringify({ date: new Date(NaN) });").AsString.Should().Be("{\"date\":null}");
    }

    [TestMethod]
    public void Date_toString_starts_with_weekday()
    {
        var s = Run("new Date(0).toString();").AsString;
        s.Should().StartWith("Thu Jan 01 1970");
        s.Should().Contain("GMT+0000");
    }

    [TestMethod]
    public void Date_toUTCString_includes_GMT()
    {
        var s = Run("new Date(0).toUTCString();").AsString;
        s.Should().Be("Thu, 01 Jan 1970 00:00:00 GMT");
    }

    [TestMethod]
    public void Date_UTC_equals_iso_z_string_parse()
    {
        Run("Date.UTC(2024, 0, 15) === new Date('2024-01-15T00:00:00Z').getTime();").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Date_toISOString_throws_on_invalid()
    {
        Action act = () => Run("new Date('not a date').toISOString();");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Date_valueOf_returns_ms()
    {
        Run("new Date(12345).valueOf();").AsNumber.Should().Be(12345);
    }

    [TestMethod]
    public void Date_call_without_new_returns_string()
    {
        Run("typeof Date();").AsString.Should().Be("string");
    }

    [TestMethod]
    public void Date_getTimezoneOffset_is_zero()
    {
        Run("new Date(0).getTimezoneOffset();").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Date_toDateString_format()
    {
        Run("new Date(0).toDateString();").AsString.Should().Be("Thu Jan 01 1970");
    }

    [TestMethod]
    public void Date_toTimeString_format()
    {
        var s = Run("new Date(0).toTimeString();").AsString;
        s.Should().StartWith("00:00:00");
        s.Should().Contain("GMT+0000");
    }

    [TestMethod]
    public void Date_invalid_date_string_methods_return_Invalid_Date()
    {
        Run("new Date(NaN).toString();").AsString.Should().Be("Invalid Date");
        Run("new Date(NaN).toDateString();").AsString.Should().Be("Invalid Date");
        Run("new Date(NaN).toTimeString();").AsString.Should().Be("Invalid Date");
        Run("new Date(NaN).toLocaleString();").AsString.Should().Be("Invalid Date");
        Run("new Date(NaN).toLocaleDateString();").AsString.Should().Be("Invalid Date");
        Run("new Date(NaN).toLocaleTimeString();").AsString.Should().Be("Invalid Date");
    }

    [TestMethod]
    public void Date_toLocale_methods_format_through_DateTimeFormat()
    {
        Run("new Date(0).toLocaleString();").AsString.Should().Be("1/1/1970, 12:00:00 AM");
        Run("new Date(0).toLocaleDateString();").AsString.Should().Be("1/1/1970");
        Run("new Date(0).toLocaleTimeString();").AsString.Should().Be("12:00:00 AM");
    }

    [TestMethod]
    public void Date_with_only_year_yyyy_mm_dd()
    {
        // YYYY-MM-DD parses as UTC midnight.
        Run("new Date('2024-01-15').getUTCFullYear();").AsNumber.Should().Be(2024);
        Run("new Date('2024-01-15').getUTCHours();").AsNumber.Should().Be(0);
    }

    private const string DateParseUrl = "https://tc39.es/ecma262/#sec-date.parse";

    // Expected values are what V8 returns with the time zone set to UTC.
    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_reads_iso_like_strings_with_a_space_and_short_fields()
    {
        ParseResults(
            ("1997-03-08 1:1:1.01", 857782861010),
            ("1997-3-8 11:19:20", 857819960000),
            ("+001997-3-8 11:19:20", 857819960000),
            ("1997-03-08 11:19", 857819940000),
            ("1997-03-08 11:19:10-07", 857845150000),
            ("2016-11-01 10:00:00.123456", 1477994400123),
            ("2016/11/01 10:00:00", 1477994400000),
            ("1997-03-08 11", double.NaN),
            ("1997-03-08T11:19:10-07", double.NaN),
            ("1997-3-8T11:19:20", double.NaN),
            ("1997-03-08T1:19", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_maps_two_digit_years_and_orders_numeric_dates()
    {
        ParseResults(
            ("1/2/99", 915235200000),
            ("1/2/0", 946771200000),
            ("12/31/49", 2524521600000),
            ("5/1/50", -620784000000),
            ("99/1/2", 915235200000),
            ("32/1/2", 1956614400000),
            ("13/13/13", double.NaN),
            ("99/1/99", double.NaN),
            ("0/10/0", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_accepts_a_month_name_in_any_position()
    {
        ParseResults(
            ("may 1 1999", 925516800000),
            ("1 may 1999", 925516800000),
            ("1 1999 may", 925516800000),
            ("may 1999 1", 925516800000),
            ("1999 may 1", 925516800000),
            ("1999 1 may", 925516800000),
            ("May 1, 49", 2503440000000),
            ("Sept 9 2001", 999993600000),
            ("may 1999 1999", double.NaN),
            ("may 0 0", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_applies_zone_names_offsets_and_am_pm()
    {
        ParseResults(
            ("Tue, 01 Nov 2016 01:23:45 EST", 1477981425000),
            ("Tue, 1 Nov 2016 01:23:45 +0530", 1477943625000),
            ("Tue Nov 01 2016 01:23:45 GMT+05:30", 1477943625000),
            ("Nov 1 2016 01:23:45 UTC+2", 1477956225000),
            ("Nov 1 2016 01:23:45 PDT", 1477988625000),
            ("11/01/2016 10:30 PM", 1478039400000),
            ("11/01/2016 12:00 AM", 1477958400000),
            ("10:30 pm 11/01/2016", 1478039400000),
            ("11/01/2016 10:30:15.5 am", 1477996215500),
            ("1/1/2000 13:00 PM", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_returns_NaN_for_garbage_and_out_of_range_numbers()
    {
        ParseResults(
            ("(comment) Nov 1 2016", 1477958400000),
            ("1/1/2016 10:00:00:00", 1451642400000),
            ("hello", double.NaN),
            ("2016 hello", double.NaN),
            ("hello2016", double.NaN),
            ("1/1/1 99999999999:00", double.NaN),
            ("99999999999/1/1", double.NaN),
            ("Nov 1 2016 + 5", double.NaN),
            ("Nov 1 2016 )", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_keeps_a_line_terminator_inside_a_word()
    {
        // U+2028 and U+2029 do not end a word, so "Nov\u2028em" is a month name; U+3000 does end it.
        ParseResults(
            ("1 Nov\\u2028em 2000", 973036800000),
            ("1 Nov\\u2029em 2000", 973036800000),
            ("1 Nov\\u3000em 2000", double.NaN),
            ("\\u20281 Nov 2000", double.NaN),
            ("1 Nov 2000\\u2029", double.NaN),
            ("\\n2000-01-01", 946684800000),
            (" 2000-01-01T10:00Z", double.NaN)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_round_trips_toString_and_toUTCString_for_years_0_to_99()
    {
        Run("""
            const out = [];
            for (const y of [0, 1, 49, 50, 99]) {
              const d = new Date(0);
              d.setUTCFullYear(y, 0, 1);
              out.push(Date.parse(d.toString()) === d.valueOf(), Date.parse(d.toUTCString()) === d.valueOf());
            }
            out.join()
            """).AsString.Should().Be(string.Join(',', Enumerable.Repeat("true", 10)));

        // One or two written digits keep the legacy two-digit year mapping.
        ParseResults(
            ("1/1/49", 2493072000000),
            ("1/1/50", -631152000000),
            ("Jan 1 99", 915148800000),
            ("1/1/0049", -60620832000000),
            ("Jan 1 099", -59042995200000)).Should().BeEmpty();
    }

    [Spec("ecma262", DateParseUrl, "21.4.3.2 Date.parse")]
    [SpecFact]
    public void Date_parse_rejects_an_offset_too_large_to_represent()
    {
        // V8 wraps this offset in 32-bit arithmetic and returns a date; Starling returns NaN.
        Run("Date.parse('Jan 1 2000 00:00 +1193047:00');").AsNumber.Should().Be(double.NaN);
    }

    private static List<string> ParseResults(params (string Input, double Expected)[] cases)
    {
        var mismatches = new List<string>();
        foreach (var (input, expected) in cases)
        {
            var actual = Run($"Date.parse('{input}');").AsNumber;
            if (!actual.Equals(expected))
            {
                mismatches.Add($"{input}: expected {expected}, got {actual}");
            }
        }

        return mismatches;
    }

    private static JsValue Run(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
