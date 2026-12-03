// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class IntlDurationFormatTests
{
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-partitiondurationformatpattern", "13.5.7 PartitionDurationFormatPattern")]
    [SpecFact]
    public void Format_joins_units_with_the_style_list_pattern()
    {
        Eval("new Intl.DurationFormat('en', { style: 'long' }).format({ hours: 1, minutes: 2 });")
            .AsString.Should().Be("1 hour, 2 minutes");
        Eval("new Intl.DurationFormat('en').format({ days: 2, hours: 3 });")
            .AsString.Should().Be("2 days, 3 hr");
        Eval("new Intl.DurationFormat('en', { style: 'narrow' }).format({ years: 1, months: 2, weeks: 3 });")
            .AsString.Should().Be("1y 2mo 3w");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-partitiondurationformatpattern", "13.5.7 PartitionDurationFormatPattern")]
    [SpecFact]
    public void Digital_style_pads_minutes_and_folds_subseconds_into_seconds()
    {
        Eval("new Intl.DurationFormat('en', { style: 'digital' }).format({ hours: 1, minutes: 2, seconds: 3, milliseconds: 40 });")
            .AsString.Should().Be("1:02:03.04");
        Eval("new Intl.DurationFormat('en', { style: 'digital' }).format({ days: -1, minutes: -5 });")
            .AsString.Should().Be("-1 day, 0:05:00");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-intl.durationformat.prototype.formattoparts", "13.4.4 Intl.DurationFormat.prototype.formatToParts")]
    [SpecFact]
    public void FormatToParts_tags_each_number_with_its_unit()
    {
        Eval("JSON.stringify(new Intl.DurationFormat('en', { style: 'long' }).formatToParts({ seconds: 2 }));")
            .AsString.Should().Be("""[{"type":"integer","value":"2","unit":"second"},{"type":"literal","value":" ","unit":"second"},{"type":"unit","value":"seconds","unit":"second"}]""");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-todurationrecord", "13.5.3 ToDurationRecord")]
    [SpecFact]
    public void Format_rejects_fractions_mixed_signs_and_empty_records()
    {
        Eval("try { new Intl.DurationFormat('en').format({ hours: 1.5 }); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("RangeError");
        Eval("try { new Intl.DurationFormat('en').format({ hours: 1, minutes: -1 }); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("RangeError");
        Eval("try { new Intl.DurationFormat('en').format({}); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("TypeError");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-Intl.DurationFormat", "13.1.1 Intl.DurationFormat")]
    [SpecFact]
    public void Locales_without_duration_unit_names_resolve_to_the_default_locale()
    {
        Eval("new Intl.DurationFormat('de', { style: 'long' }).resolvedOptions().locale;").AsString.Should().Be("en");
        Eval("new Intl.DurationFormat('de', { style: 'long' }).format({ hours: 2 });").AsString.Should().Be("2 hours");
        Eval("Intl.DurationFormat.supportedLocalesOf(['de', 'en-US', 'fr']).join();").AsString.Should().Be("en-US");
        Eval("new Intl.DurationFormat('en-u-nu-arab').resolvedOptions().locale;").AsString.Should().Be("en-u-nu-arab");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-partitiondurationformatpattern", "13.5.7 PartitionDurationFormatPattern")]
    [SpecFact]
    public void Number_format_options_ignore_Object_prototype()
    {
        Eval("Object.prototype.notation = 'compact'; new Intl.DurationFormat('en', { style: 'long' }).format({ years: 1234 });")
            .AsString.Should().Be("1,234 years");
        Eval("Object.prototype.currencyDisplay = 'bogus'; new Intl.DurationFormat('en').format({ hours: 1 });")
            .AsString.Should().Be("1 hr");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
