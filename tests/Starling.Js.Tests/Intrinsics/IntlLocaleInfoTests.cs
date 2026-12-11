// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class IntlLocaleInfoTests
{
    [Spec("intl-locale-info", "https://tc39.es/proposal-intl-locale-info/#sec-Intl.Locale.prototype.getWeekInfo", "Intl.Locale.prototype.getWeekInfo")]
    [SpecFact]
    public void GetWeekInfo_follows_the_region_week_data()
    {
        Eval("JSON.stringify(new Intl.Locale('en-US').getWeekInfo());").AsString.Should().Be("""{"firstDay":7,"weekend":[6,7]}""");
        Eval("JSON.stringify(new Intl.Locale('en-GB').getWeekInfo());").AsString.Should().Be("""{"firstDay":1,"weekend":[6,7]}""");
        Eval("JSON.stringify(new Intl.Locale('zh-CN').getWeekInfo());").AsString.Should().Be("""{"firstDay":1,"weekend":[6,7]}""");
        Eval("JSON.stringify(new Intl.Locale('ar-AE').getWeekInfo());").AsString.Should().Be("""{"firstDay":1,"weekend":[6,7]}""");
        Eval("JSON.stringify(new Intl.Locale('he-IL').getWeekInfo());").AsString.Should().Be("""{"firstDay":7,"weekend":[5,6]}""");
        Eval("JSON.stringify(new Intl.Locale('is-IS').getWeekInfo());").AsString.Should().Be("""{"firstDay":7,"weekend":[6,7]}""");
        Eval("JSON.stringify(new Intl.Locale('en-US-u-fw-wed').getWeekInfo());").AsString.Should().Be("""{"firstDay":3,"weekend":[6,7]}""");
    }

    [Spec("intl-locale-info", "https://tc39.es/proposal-intl-locale-info/#sec-intl.locale", "Intl.Locale firstDayOfWeek option")]
    [SpecFact]
    public void FirstDayOfWeek_option_maps_numbers_to_weekday_keywords()
    {
        Eval("new Intl.Locale('en', { firstDayOfWeek: 0 }).toString();").AsString.Should().Be("en-u-fw-sun");
        Eval("new Intl.Locale('en', { firstDayOfWeek: '2' }).firstDayOfWeek;").AsString.Should().Be("tue");
        Eval("try { new Intl.Locale('en', { firstDayOfWeek: 'mo' }); 'ok'; } catch (e) { e.name; }").AsString.Should().Be("RangeError");
    }

    [Spec("intl-locale-info", "https://tc39.es/proposal-intl-locale-info/#sec-Intl.Locale.prototype.getCalendars", "Intl.Locale.prototype.get* info methods")]
    [SpecFact]
    public void Info_methods_return_region_preferences_or_the_extension_value()
    {
        Eval("new Intl.Locale('th-TH').getCalendars().join();").AsString.Should().Be("buddhist,gregory");
        Eval("new Intl.Locale('th-TH-u-ca-japanese').getCalendars().join();").AsString.Should().Be("japanese");
        Eval("new Intl.Locale('en-US').getHourCycles().join();").AsString.Should().Be("h12");
        Eval("new Intl.Locale('en-GB').getHourCycles().join();").AsString.Should().Be("h23");
        Eval("new Intl.Locale('bn').getNumberingSystems().join();").AsString.Should().Be("beng");
        Eval("new Intl.Locale('en').getNumberingSystems().join();").AsString.Should().Be("latn");
        Eval("new Intl.Locale('ar-EG').getNumberingSystems().join();").AsString.Should().Be("arab");
        Eval("new Intl.Locale('ar').getNumberingSystems().join();").AsString.Should().Be("latn,arab");
        Eval("new Intl.Locale('bn-IN').getNumberingSystems().join();").AsString.Should().Be("latn,beng");
        Eval("new Intl.Locale('ar').getTextInfo().direction;").AsString.Should().Be("rtl");
        Eval("new Intl.Locale('en').getTextInfo().direction;").AsString.Should().Be("ltr");
        Eval("new Intl.Locale('en-NZ').getTimeZones().join();").AsString.Should().Be("Pacific/Auckland,Pacific/Chatham");
        Eval("new Intl.Locale('en').getTimeZones();").IsUndefined.Should().BeTrue();
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-intl.supportedvaluesof", "8.3.2 Intl.supportedValuesOf")]
    [SpecFact]
    public void SupportedValuesOf_lists_sorted_primary_values()
    {
        Eval("Intl.supportedValuesOf('calendar').join();").AsString.Should().Be(
            "buddhist,chinese,coptic,dangi,ethioaa,ethiopic,gregory,hebrew,indian,islamic-civil,islamic-tbla,islamic-umalqura,iso8601,japanese,persian,roc");
        Eval("var z = Intl.supportedValuesOf('timeZone'); [z.includes('Asia/Kolkata'), z.includes('Asia/Calcutta'), z.includes('Factory'), z.includes('UTC'), z.includes('Etc/UTC'), z.join() === z.slice().sort().join()].join();")
            .AsString.Should().Be("true,false,false,true,false,true");
        Eval("var c = Intl.supportedValuesOf('currency'); [c.includes('USD'), c.join() === c.slice().sort().join()].join();")
            .AsString.Should().Be("true,true");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-use-of-iana-time-zone-database", "6.5.2 Use of the IANA Time Zone Database")]
    [SpecFact]
    public void DateTimeFormat_keeps_link_names_and_formats_with_the_zone_rules()
    {
        Eval("new Intl.DateTimeFormat('en', { timeZone: 'asia/calcutta' }).resolvedOptions().timeZone;").AsString.Should().Be("Asia/Calcutta");
        Eval("new Intl.DateTimeFormat('en', { timeZone: 'Asia/Calcutta', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(0);")
            .AsString.Should().Be("05:30");
        Eval("try { new Intl.DateTimeFormat('en', { timeZone: 'Factory' }); 'ok'; } catch (e) { e.name; }").AsString.Should().Be("RangeError");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sup-array.prototype.tolocalestring", "19.5.1 Array.prototype.toLocaleString")]
    [SpecFact]
    public void Array_toLocaleString_passes_only_locales_and_options_to_elements()
    {
        Eval("var seen; [{ toLocaleString() { seen = arguments.length; return ''; } }].toLocaleString('en', {}, 'extra'); seen;")
            .AsNumber.Should().Be(2);
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
