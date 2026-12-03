// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>The Temporal option and property-bag readers, driven from script
/// so that getters and <c>valueOf</c> observe the read order.</summary>
[TestClass]
public class TemporalOptionsTests
{
    private const string Prelude = """
        var log = [];
        function observe(o) {
          return new Proxy(o, { get(t, k) { log.push(String(k)); return t[k]; } });
        }
        function errName(f) { try { return String(f()); } catch (e) { return e.constructor.name; } }
        """;

    private static string Run(string src)
    {
        var runtime = new JsRuntime();
        var realm = runtime.Realm;
        runtime.RegisterGlobal("option", args =>
        {
            var o = TemporalOptions.GetOptionsObject(realm, args[1]);
            object? result = args[0].AsString switch
            {
                "overflow" => TemporalOptions.GetTemporalOverflowOption(realm, o),
                "disambiguation" => TemporalOptions.GetTemporalDisambiguationOption(realm, o),
                "offset" => TemporalOptions.GetTemporalOffsetOption(realm, o, OffsetOption.Reject),
                "roundingMode" => TemporalOptions.GetRoundingModeOption(realm, o, RoundingMode.Trunc),
                "calendarName" => TemporalOptions.GetTemporalShowCalendarNameOption(realm, o),
                "timeZoneName" => TemporalOptions.GetTemporalShowTimeZoneNameOption(realm, o),
                "showOffset" => TemporalOptions.GetTemporalShowOffsetOption(realm, o),
                "direction" => TemporalOptions.GetDirectionOption(realm, o),
                "roundingIncrement" => TemporalOptions.GetRoundingIncrementOption(realm, o),
                "fractionalSecondDigits" => TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, o)?.ToString() ?? "auto",
                "smallestUnit" => TemporalOptions.GetTemporalUnitValuedOption(realm, o, "smallestUnit", required: true),
                _ => throw new ArgumentException(args[0].AsString),
            };
            return JsValue.String(result!.ToString()!);
        });
        runtime.RegisterGlobal("roundTo", args =>
        {
            var o = TemporalOptions.GetRoundToOptions(realm, args[0]);
            return JsValue.String($"{TemporalOptions.GetTemporalUnitValuedOption(realm, o, "smallestUnit", required: false)}");
        });
        runtime.RegisterGlobal("diff", args =>
        {
            var o = TemporalOptions.GetOptionsObject(realm, args[0]);
            var s = TemporalOptions.GetDifferenceSettings(realm, since: args.Length > 1, o, TemporalUnitGroup.Time,
                [], TemporalUnit.Nanosecond, TemporalUnit.Hour);
            return JsValue.String($"{s.LargestUnit},{s.SmallestUnit},{s.RoundingMode},{s.RoundingIncrement}");
        });
        runtime.RegisterGlobal("bag", args =>
        {
            var f = TemporalOptions.PrepareCalendarFields(realm, "iso8601", args[0].AsObject,
                TemporalFieldNames.Date, TemporalFieldNames.Time | TemporalFieldNames.Offset,
                TemporalFieldNames.Year, partial: args.Length > 1);
            return JsValue.String($"{f.Year},{f.Month},{f.MonthCode},{f.Day},{f.Hour},{f.Nanosecond},{f.Offset}");
        });
        runtime.RegisterGlobal("dateBag", args =>
        {
            var f = TemporalOptions.PrepareCalendarFields(realm, "iso8601", args[0].AsObject,
                TemporalFieldNames.Date, TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            return JsValue.String($"{f.Day},{f.Hour?.ToString() ?? "unset"}");
        });
        runtime.RegisterGlobal("timeRecord", args =>
        {
            var f = TemporalOptions.ToTemporalTimeRecord(realm, args[0].AsObject, partial: args.Length > 1);
            return JsValue.String($"{f.Hour},{f.Minute},{f.Second},{f.Millisecond},{f.Microsecond},{f.Nanosecond}");
        });
        runtime.RegisterGlobal("rejectTemporalLike", args =>
        {
            TemporalOptions.RejectTemporalLikeObject(realm, args[0].AsObject);
            return JsValue.String("ok");
        });
        runtime.RegisterGlobal("precision", args =>
        {
            var o = TemporalOptions.GetOptionsObject(realm, args[0]);
            var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, o);
            var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, o, "smallestUnit", required: false);
            var p = TemporalOptions.ToSecondsStringPrecisionRecord(unit, digits);
            var shown = p.Precision switch
            {
                TimePrecision.DigitsPrecision d => d.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TimePrecision.MinutePrecision => "minute",
                _ => "auto",
            };
            return JsValue.String($"{shown},{p.Unit},{p.Increment}");
        });
        runtime.RegisterGlobal("integral", args => JsValue.Number(TemporalOptions.ToIntegerIfIntegral(realm, args[0])));
        var program = new JsParser(Prelude + src).ParseProgram();
        return new JsVm(runtime).Run(JsCompiler.CompileForEval(program)).AsString;
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-getoption", "14.5.2.1 GetOption")]
    [SpecFact]
    [DataRow("overflow", "undefined", "Constrain")]
    [DataRow("overflow", "{ overflow: 'constrain' }", "Constrain")]
    [DataRow("overflow", "{ overflow: 'reject' }", "Reject")]
    [DataRow("overflow", "{ overflow: 'Reject' }", "RangeError")]
    [DataRow("overflow", "null", "TypeError")]
    [DataRow("disambiguation", "{}", "Compatible")]
    [DataRow("disambiguation", "{ disambiguation: 'compatible' }", "Compatible")]
    [DataRow("disambiguation", "{ disambiguation: 'earlier' }", "Earlier")]
    [DataRow("disambiguation", "{ disambiguation: 'later' }", "Later")]
    [DataRow("disambiguation", "{ disambiguation: 'reject' }", "Reject")]
    [DataRow("offset", "{}", "Reject")]
    [DataRow("offset", "{ offset: 'prefer' }", "Prefer")]
    [DataRow("offset", "{ offset: 'use' }", "Use")]
    [DataRow("offset", "{ offset: 'ignore' }", "Ignore")]
    [DataRow("offset", "{ offset: 'reject' }", "Reject")]
    [DataRow("roundingMode", "{}", "Trunc")]
    [DataRow("roundingMode", "{ roundingMode: 'ceil' }", "Ceil")]
    [DataRow("roundingMode", "{ roundingMode: 'floor' }", "Floor")]
    [DataRow("roundingMode", "{ roundingMode: 'expand' }", "Expand")]
    [DataRow("roundingMode", "{ roundingMode: 'trunc' }", "Trunc")]
    [DataRow("roundingMode", "{ roundingMode: 'halfCeil' }", "HalfCeil")]
    [DataRow("roundingMode", "{ roundingMode: 'halfFloor' }", "HalfFloor")]
    [DataRow("roundingMode", "{ roundingMode: 'halfExpand' }", "HalfExpand")]
    [DataRow("roundingMode", "{ roundingMode: 'halfTrunc' }", "HalfTrunc")]
    [DataRow("roundingMode", "{ roundingMode: 'halfEven' }", "HalfEven")]
    [DataRow("roundingMode", "{ roundingMode: { toString() { return 'expand'; } } }", "Expand")]
    [DataRow("roundingMode", "{ roundingMode: 'HALFEXPAND' }", "RangeError")]
    [DataRow("calendarName", "{}", "Auto")]
    [DataRow("calendarName", "{ calendarName: 'auto' }", "Auto")]
    [DataRow("calendarName", "{ calendarName: 'always' }", "Always")]
    [DataRow("calendarName", "{ calendarName: 'never' }", "Never")]
    [DataRow("calendarName", "{ calendarName: 'critical' }", "Critical")]
    [DataRow("timeZoneName", "{}", "Auto")]
    [DataRow("timeZoneName", "{ timeZoneName: 'auto' }", "Auto")]
    [DataRow("timeZoneName", "{ timeZoneName: 'never' }", "Never")]
    [DataRow("timeZoneName", "{ timeZoneName: 'critical' }", "Critical")]
    [DataRow("timeZoneName", "{ timeZoneName: 'always' }", "RangeError")]
    [DataRow("showOffset", "{}", "Auto")]
    [DataRow("showOffset", "{ offset: 'auto' }", "Auto")]
    [DataRow("showOffset", "{ offset: 'never' }", "Never")]
    [DataRow("showOffset", "{ offset: 'use' }", "RangeError")]
    [DataRow("direction", "{ direction: 'next' }", "True")]
    [DataRow("direction", "{ direction: 'previous' }", "False")]
    [DataRow("direction", "{}", "RangeError")]
    public void Enumerated_option_maps_each_string_and_rejects_others(string reader, string options, string expected)
    {
        Run($"errName(() => option('{reader}', {options}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-getoption", "14.5.2.1 GetOption")]
    [SpecFact]
    public void A_throw_from_an_option_getter_or_its_toString_reaches_the_caller()
    {
        Run("""
            class Marker {}
            function thrown(f) { try { f(); return "none"; } catch (e) { return e instanceof Marker ? "Marker" : String(e); } }
            [
              thrown(() => option('overflow', { get overflow() { throw new Marker(); } })),
              thrown(() => option('roundingMode', { roundingMode: { toString() { throw new Marker(); } } })),
              thrown(() => option('roundingIncrement', { roundingIncrement: { valueOf() { throw new Marker(); } } })),
            ].join()
            """).Should().Be("Marker,Marker,Marker");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-getroundingincrementoption", "14.5.2.3 GetRoundingIncrementOption")]
    [SpecFact]
    [DataRow("{}", "1")]
    [DataRow("{ roundingIncrement: 2.9 }", "2")]
    [DataRow("{ roundingIncrement: 1e9 }", "1000000000")]
    [DataRow("{ roundingIncrement: 0.5 }", "RangeError")]
    [DataRow("{ roundingIncrement: NaN }", "RangeError")]
    [DataRow("{ roundingIncrement: 2n }", "TypeError")]
    public void Rounding_increment_truncates_and_checks_the_range(string options, string expected)
    {
        Run($"errName(() => option('roundingIncrement', {options}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-gettemporalfractionalseconddigitsoption", "GetTemporalFractionalSecondDigitsOption")]
    [SpecFact]
    [DataRow("{}", "auto")]
    [DataRow("{ fractionalSecondDigits: 2.9 }", "2")]
    [DataRow("{ fractionalSecondDigits: 'auto' }", "auto")]
    [DataRow("{ fractionalSecondDigits: '2' }", "RangeError")]
    [DataRow("{ fractionalSecondDigits: 10 }", "RangeError")]
    [DataRow("{ fractionalSecondDigits: -0.5 }", "RangeError")]
    public void Fractional_second_digits_floor_numbers_and_accept_only_auto_strings(string options, string expected)
    {
        Run($"errName(() => option('fractionalSecondDigits', {options}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-gettemporalunitvaluedoption", "GetTemporalUnitValuedOption")]
    [SpecFact]
    public void Unit_valued_option_maps_every_singular_and_plural_name()
    {
        Run("""
            const names = ["year", "month", "week", "day", "hour", "minute", "second", "millisecond", "microsecond", "nanosecond"];
            names.map(n => option('smallestUnit', { smallestUnit: n }) + "=" + option('smallestUnit', { smallestUnit: n + "s" })).join()
            """).Should().Be("Year=Year,Month=Month,Week=Week,Day=Day,Hour=Hour,Minute=Minute,Second=Second,"
            + "Millisecond=Millisecond,Microsecond=Microsecond,Nanosecond=Nanosecond");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-gettemporalunitvaluedoption", "GetTemporalUnitValuedOption")]
    [SpecFact]
    [DataRow("{ smallestUnit: 'auto' }", "Auto")]
    [DataRow("{ smallestUnit: 'Minute' }", "RangeError")]
    [DataRow("{}", "RangeError")]
    public void Unit_valued_option_accepts_auto_and_rejects_others(string options, string expected)
    {
        Run($"errName(() => option('smallestUnit', {options}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaintime.prototype.round", "Temporal.PlainTime.prototype.round")]
    [SpecFact]
    [DataRow("'minutes'", "Minute")]
    [DataRow("{ smallestUnit: 'hour' }", "Hour")]
    [DataRow("undefined", "TypeError")]
    [DataRow("null", "TypeError")]
    [DataRow("'bogus'", "RangeError")]
    public void Round_to_accepts_a_unit_string_or_an_options_object(string arg, string expected)
    {
        Run($"errName(() => roundTo({arg}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-getdifferencesettings", "13.43 GetDifferenceSettings")]
    [SpecFact]
    public void Difference_settings_read_all_options_in_order_before_validation()
    {
        Run("""
            var o = observe({ smallestUnit: "hours", largestUnit: "minute", roundingMode: "ceil", roundingIncrement: 1 });
            errName(() => diff(o)) + ":" + log.join(",")
            """).Should().Be("RangeError:largestUnit,roundingIncrement,roundingMode,smallestUnit");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-getdifferencesettings", "13.43 GetDifferenceSettings")]
    [SpecFact]
    [DataRow("{ smallestUnit: 'seconds', roundingMode: 'ceil', roundingIncrement: 30.9 }, true", "Hour,Second,Floor,30")]
    [DataRow("undefined", "Hour,Nanosecond,Trunc,1")]
    [DataRow("null", "TypeError")]
    [DataRow("{ smallestUnit: 'day' }", "RangeError")]
    [DataRow("{ smallestUnit: 'auto' }", "RangeError")]
    [DataRow("{ smallestUnit: 'minute', roundingIncrement: 60 }", "RangeError")]
    [DataRow("{ smallestUnit: 'minute', roundingIncrement: 7 }", "RangeError")]
    public void Difference_settings_default_and_validate(string args, string expected)
    {
        Run($"errName(() => diff({args}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-tosecondsstringprecisionrecord", "ToSecondsStringPrecisionRecord")]
    [SpecFact]
    [DataRow("{}", "auto,Nanosecond,1")]
    [DataRow("{ smallestUnit: 'minute', fractionalSecondDigits: 5 }", "minute,Minute,1")]
    [DataRow("{ smallestUnit: 'second' }", "0,Second,1")]
    [DataRow("{ smallestUnit: 'millisecond' }", "3,Millisecond,1")]
    [DataRow("{ smallestUnit: 'microsecond' }", "6,Microsecond,1")]
    [DataRow("{ smallestUnit: 'nanosecond' }", "9,Nanosecond,1")]
    [DataRow("{ fractionalSecondDigits: 0 }", "0,Second,1")]
    [DataRow("{ fractionalSecondDigits: 1 }", "1,Millisecond,100")]
    [DataRow("{ fractionalSecondDigits: 5 }", "5,Microsecond,10")]
    [DataRow("{ fractionalSecondDigits: 7 }", "7,Nanosecond,100")]
    [DataRow("{ fractionalSecondDigits: 9 }", "9,Nanosecond,1")]
    public void Seconds_string_precision_prefers_smallest_unit_over_digits(string options, string expected)
    {
        Run($"precision({options})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-tointegerifintegral", "ToIntegerIfIntegral")]
    [SpecFact]
    [DataRow("-3", "-3")]
    [DataRow("'4'", "4")]
    [DataRow("-0", "0")]
    [DataRow("1.5", "RangeError")]
    [DataRow("Infinity", "RangeError")]
    [DataRow("undefined", "RangeError")]
    [DataRow("Symbol()", "TypeError")]
    public void To_integer_if_integral_rejects_fractions(string value, string expected)
    {
        Run($"errName(() => Object.is(integral({value}), -0) ? '-0' : integral({value}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-preparecalendarfields", "12.3.3 PrepareCalendarFields")]
    [SpecFact]
    public void Property_bag_reads_fields_alphabetically_and_converts_each()
    {
        Run("""
            var b = observe({ year: 2020.7, month: 2.2, monthCode: "M05L", day: 3, hour: 4, offset: "+01:00" });
            bag(b) + ":" + log.join(",")
            """).Should().Be("2020,2,M05L,3,4,0,+01:00:day,hour,microsecond,millisecond,minute,month,monthCode,nanosecond,offset,second,year");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-preparecalendarfields", "12.3.3 PrepareCalendarFields")]
    [SpecFact]
    [DataRow("bag({ month: 1 })", "TypeError")]
    [DataRow("bag({ year: 1, month: 0 })", "RangeError")]
    [DataRow("bag({ year: 1, monthCode: 'M00' })", "RangeError")]
    [DataRow("bag({ year: 1, monthCode: 5 })", "TypeError")]
    [DataRow("bag({ year: 1, offset: '+24:00' })", "RangeError")]
    [DataRow("bag({ year: 1, hour: Infinity })", "RangeError")]
    [DataRow("bag({}, true)", "TypeError")]
    [DataRow("bag({ day: 1 }, true)", ",,,1,,,")]
    [DataRow("dateBag({ day: 2, hour: 3 })", "2,unset")]
    public void Property_bag_rejects_missing_required_and_bad_values(string call, string expected)
    {
        Run($"errName(() => {call})").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporaltimerecord", "ToTemporalTimeRecord")]
    [SpecFact]
    [DataRow("{ minute: 5.9 }", "0,5,0,0,0,0")]
    [DataRow("{ minute: 5 }, true", ",5,,,,")]
    [DataRow("{ hours: 5 }", "TypeError")]
    [DataRow("{ second: -Infinity }", "RangeError")]
    public void Time_record_defaults_missing_fields_unless_partial(string args, string expected)
    {
        Run($"errName(() => timeRecord({args}))").Should().Be(expected);
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-ispartialtemporalobject", "IsPartialTemporalObject")]
    [SpecFact]
    [DataRow("{ hour: 1 }", "ok")]
    [DataRow("{ calendar: undefined, timeZone: undefined }", "ok")]
    [DataRow("{ calendar: 'iso8601' }", "TypeError")]
    [DataRow("{ timeZone: 'UTC' }", "TypeError")]
    public void Reject_temporal_like_object_refuses_temporal_values_and_calendar_or_time_zone(string value, string expected)
    {
        Run($"errName(() => rejectTemporalLike({value}))").Should().Be(expected);
    }
}
