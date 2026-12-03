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

    // 2024-03-10 is 1 Ramadan 1445 in the tabular astronomical-epoch calendar.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-formatdatetimepattern", "11.5.6 FormatDateTimePattern")]
    [SpecFact]
    public void DateTimeFormat_converts_month_and_day_for_islamic_calendars()
    {
        Eval("new Intl.DateTimeFormat('en-u-ca-islamic-tbla', { month: 'long', day: 'numeric', timeZone: 'UTC' }).format(Date.UTC(2024, 2, 10));")
            .AsString.Should().Be("Ramadan 1");
    }

    // Published dates: 1 Muharram 1446 AH (Umm al-Qura) is 2024-07-07; 2023-03-22 starts
    // the leap second month of the Chinese year 2023; Hebrew 5784 Adar I starts 2024-02-10
    // and Adar II starts 2024-03-11.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-formatdatetimepattern", "11.5.6 FormatDateTimePattern")]
    [SpecFact]
    public void Lunar_and_lunisolar_calendars_match_Temporal()
    {
        const string Parts = "dtf.formatToParts(Date.UTC({0})).filter(p => p.type !== 'literal').map(p => p.type + '=' + p.value).join(' ')";
        string Fmt(string calendar, string date) =>
            $"const dtf = new Intl.DateTimeFormat('en', {{ calendar: '{calendar}', timeZone: 'UTC', year: 'numeric', month: 'numeric', day: 'numeric' }}); "
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Parts, date);

        Eval(Fmt("islamic-umalqura", "2024, 6, 7")).AsString.Should().Be("month=1 day=1 year=1446");
        Eval(Fmt("chinese", "2023, 2, 22")).AsString.Should().Be("month=2bis day=1 relatedYear=2023");
        Eval(Fmt("hebrew", "2024, 1, 10")).AsString.Should().Be("month=Adar I day=1 year=5784");
        Eval(Fmt("hebrew", "2024, 2, 11")).AsString.Should().Be("month=Adar II day=1 year=5784");
    }

    // CLDR 49 en hebrew: availableFormats yMd is "d MMM y", so a numeric month is
    // abbreviated and resolves as "short"; narrow names are the month keys
    // (6 is Adar I, 7 is Adar and Adar II).
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-createdatetimeformat", "11.1.2 CreateDateTimeFormat")]
    [SpecFact]
    public void Hebrew_months_use_the_CLDR_width_and_resolve_it()
    {
        const string Month = ".formatToParts({0}).find(p => p.type === 'month').value";
        string Get(string options, string value) =>
            $"const dtf = new Intl.DateTimeFormat('en', {{ calendar: 'hebrew', timeZone: 'UTC'{options} }}); dtf.resolvedOptions().month + ' ' + dtf"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Month, value);

        Eval(Get(", month: 'numeric', day: 'numeric'", "Date.UTC(2024, 1, 10)")).AsString.Should().Be("short Adar I");
        Eval(Get(", month: '2-digit'", "Date.UTC(2024, 2, 11)")).AsString.Should().Be("short Adar II");
        Eval(Get("", "Date.UTC(2023, 1, 10)")).AsString.Should().Be("short Shevat");
        Eval(Get("", "Temporal.PlainDate.from('2024-02-10[u-ca=hebrew]')")).AsString.Should().Be("short Adar I");
        Eval(Get(", month: 'narrow'", "Date.UTC(2024, 1, 10)")).AsString.Should().Be("narrow 6");
        Eval(Get(", month: 'narrow'", "Date.UTC(2024, 2, 11)")).AsString.Should().Be("narrow 7");
        Eval(Get(", month: 'narrow'", "Date.UTC(2025, 2, 11)")).AsString.Should().Be("narrow 7");
        Eval(Get(", month: 'narrow'", "Date.UTC(2024, 3, 9)")).AsString.Should().Be("narrow 8");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
