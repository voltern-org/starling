// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class IntlTemporalFormatTests
{
    // Expected strings follow the CLDR 49 en patterns yMd "M/d/y", yM "M/y", Md "M/d" and Hms "HH:mm:ss".
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.plaindate.prototype.tolocalestring", "15.12 Temporal toLocaleString")]
    [SpecFact]
    public void ToLocaleString_formats_plain_types_as_wall_clock_values()
    {
        Eval("new Temporal.PlainDate(2021, 8, 4).toLocaleString('en', { timeZone: 'Pacific/Apia' });").AsString.Should().Be("8/4/2021");
        Eval("new Temporal.PlainYearMonth(2021, 8, 'gregory').toLocaleString('en');").AsString.Should().Be("8/2021");
        Eval("new Temporal.PlainMonthDay(8, 4, 'gregory').toLocaleString('en');").AsString.Should().Be("8/4");
        Eval("new Temporal.PlainTime(0, 30, 45).toLocaleString('en', { hourCycle: 'h23', timeZone: 'Pacific/Apia' });")
            .AsString.Should().Be("00:30:45");
        Eval("new Temporal.Duration(0, 0, 0, 0, 1, 2).toLocaleString('en', { style: 'long' });").AsString.Should().Be("1 hour, 2 minutes");
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal.zoneddatetime.prototype.tolocalestring", "15.12 Temporal toLocaleString")]
    [SpecFact]
    public void ToLocaleString_rejects_a_time_zone_option_and_a_calendar_mismatch()
    {
        Eval("try { new Temporal.ZonedDateTime(0n, 'UTC').toLocaleString('en', { timeZone: 'UTC' }); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("TypeError");
        Eval("try { new Temporal.PlainYearMonth(2000, 1).toLocaleString('en'); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("RangeError");
        Eval("new Temporal.ZonedDateTime(0n, '+01:00').toLocaleString('en').includes('GMT+1');").AsBool.Should().BeTrue();
    }

    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-handledatetimevalue", "15.6 HandleDateTimeValue")]
    [SpecFact]
    public void DateTimeFormat_throws_when_the_options_share_no_field_with_the_type()
    {
        Eval("try { new Intl.DateTimeFormat('en', { year: 'numeric' }).format(new Temporal.PlainTime(1)); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("TypeError");
        Eval("new Intl.DateTimeFormat('en', { year: 'numeric' }).format(new Temporal.PlainDate(2024, 9, 19));").AsString.Should().Be("2024");
        Eval("try { new Intl.DateTimeFormat('en').formatRange(new Temporal.PlainDate(2024, 1, 1), 0); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("TypeError");
    }

    // CLDR en skeleton H gives the pattern HH, so the resolved hour width is 2-digit.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-intl.datetimeformat.prototype.resolvedoptions", "11.3.7 Intl.DateTimeFormat.prototype.resolvedOptions")]
    [SpecFact]
    public void DateTimeFormat_resolves_the_hour_width_it_formats()
    {
        Eval("var f = new Intl.DateTimeFormat('en', { hour: 'numeric', hourCycle: 'h23', timeZone: 'UTC' }); f.format(0) + '|' + f.resolvedOptions().hour;")
            .AsString.Should().Be("00|2-digit");
        Eval("var f = new Intl.DateTimeFormat('en', { hour: 'numeric', hourCycle: 'h12', timeZone: 'UTC' }); f.formatToParts(0)[0].value + '|' + f.resolvedOptions().hour;")
            .AsString.Should().Be("12|numeric");
        Eval("new Temporal.PlainTime(7, 5).toLocaleString('en', { hour: 'numeric', minute: 'numeric', hourCycle: 'h23' });")
            .AsString.Should().Be("07:05");
    }

    // CLDR 49: ar-EG has the default numbering system arab; ar has latn.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-resolvelocale", "9.2.7 ResolveLocale")]
    [SpecFact]
    public void DateTimeFormat_uses_the_locale_default_numbering_system()
    {
        const string Describe = "function d(f) { var o = f.resolvedOptions(); return f.format(Date.UTC(2024, 0, 13)) + '|' + o.locale + '|' + o.numberingSystem; }";
        const string Opts = "{ day: 'numeric', timeZone: 'UTC' }";
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-EG', " + Opts + "));").AsString.Should().Be("\u0661\u0663|ar-EG|arab");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-EG', { localeMatcher: 'lookup', day: 'numeric', timeZone: 'UTC' }));").AsString.Should().Be("\u0661\u0663|ar-EG|arab");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-EG', { localeMatcher: 'best fit', day: 'numeric', timeZone: 'UTC' }));").AsString.Should().Be("\u0661\u0663|ar-EG|arab");
        Eval(Describe + "d(new Intl.DateTimeFormat(new Intl.DateTimeFormat('ar-EG').resolvedOptions().locale, " + Opts + "));").AsString.Should().Be("\u0661\u0663|ar-EG|arab");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar', " + Opts + "));").AsString.Should().Be("13|ar|latn");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-EG', { numberingSystem: 'latn', day: 'numeric', timeZone: 'UTC' }));").AsString.Should().Be("13|ar-EG|latn");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-EG-u-nu-latn', " + Opts + "));").AsString.Should().Be("13|ar-EG-u-nu-latn|latn");
        Eval(Describe + "d(new Intl.DateTimeFormat('ar-u-nu-arab', " + Opts + "));").AsString.Should().Be("\u0661\u0663|ar-u-nu-arab|arab");
    }

    // 2024-03-10 is 1 Ramadan 1445 in the tabular astronomical-epoch calendar.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-formatdatetimepattern", "11.5.6 FormatDateTimePattern")]
    [SpecFact]
    public void DateTimeFormat_converts_month_and_day_for_islamic_calendars()
    {
        Eval("new Intl.DateTimeFormat('en-u-ca-islamic-tbla', { month: 'long', day: 'numeric', timeZone: 'UTC' }).format(Date.UTC(2024, 2, 10));")
            .AsString.Should().Be("Ramadan 1");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
