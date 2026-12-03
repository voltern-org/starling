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

    // Temporal replaces ToDurationRecord with ToTemporalDuration: a string is
    // parsed, and a Temporal.Duration gives its own fields without calling getters.
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-totemporalduration", "7.5.12 ToTemporalDuration")]
    [SpecFact]
    public void Format_accepts_duration_strings_and_reads_Temporal_Duration_slots()
    {
        Eval("new Intl.DurationFormat('en').format('PT1H30M');").AsString.Should().Be("1 hr, 30 min");
        Eval("new Intl.DurationFormat('en').formatToParts('P2D').length;").AsNumber.Should().Be(3);
        Eval("try { new Intl.DurationFormat('en').format('P1H'); 'ok'; } catch (e) { e.name; }")
            .AsString.Should().Be("RangeError");
        Eval("""
            const d = new Temporal.Duration(0, 0, 0, 0, 2);
            Object.defineProperty(Temporal.Duration.prototype, 'hours', { get() { throw new Error('getter'); } });
            new Intl.DurationFormat('en').format(d);
            """).AsString.Should().Be("2 hr");
    }

    [Spec("ecma402", "https://tc39.es/ecma402/#sec-Intl.DurationFormat", "13.1.1 Intl.DurationFormat")]
    [SpecFact]
    public void Locales_without_duration_unit_names_resolve_to_the_default_locale()
    {
        Eval("new Intl.DurationFormat('fr', { style: 'long' }).resolvedOptions().locale;").AsString.Should().Be("en");
        Eval("new Intl.DurationFormat('fr', { style: 'long' }).format({ hours: 2 });").AsString.Should().Be("2 hours");
        Eval("Intl.DurationFormat.supportedLocalesOf(['fr', 'en-US', 'sr-Thai-RS', 'de', 'zh-CN']).join();")
            .AsString.Should().Be("en-US,sr-Thai-RS,de,zh-CN");
        Eval("new Intl.DurationFormat('en-u-nu-arab').resolvedOptions().locale;").AsString.Should().Be("en-u-nu-arab");
    }

    // Expected strings come from the CLDR 49 de and sr unit and list patterns.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-partitiondurationformatpattern", "13.5.7 PartitionDurationFormatPattern")]
    [SpecFact]
    public void Format_uses_the_locale_unit_plural_list_and_decimal_data()
    {
        Eval("new Intl.DurationFormat('de', { style: 'long' }).format({ hours: 1, minutes: 2, seconds: 3 });")
            .AsString.Should().Be("1 Stunde, 2 Minuten und 3 Sekunden");
        Eval("new Intl.DurationFormat('de', { style: 'digital' }).format({ hours: 1, minutes: 2, seconds: 3, milliseconds: 400 });")
            .AsString.Should().Be("1:02:03,4");
        Eval("new Intl.DurationFormat('sr', { style: 'long' }).format({ years: 21, months: 3, days: 5 });")
            .AsString.Should().Be("21 година, 3 месеца и 5 дана");
        Eval("[1234, 12345].map(n => new Intl.NumberFormat('es').format(n)).join(' ');")
            .AsString.Should().Be("1234 12.345");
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
