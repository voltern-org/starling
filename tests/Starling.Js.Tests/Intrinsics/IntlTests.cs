using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class IntlTests
{
    [TestMethod]
    public void Intl_global_exposes_lite_constructors()
    {
        Eval("typeof Intl === 'object';").AsBool.Should().BeTrue();
        Eval("typeof Intl.DateTimeFormat === 'function';").AsBool.Should().BeTrue();
        Eval("typeof Intl.NumberFormat === 'function';").AsBool.Should().BeTrue();
        Eval("typeof Intl.Collator === 'function';").AsBool.Should().BeTrue();
        Eval("typeof Intl.Locale === 'function';").AsBool.Should().BeTrue();
        Eval("typeof Intl.supportedValuesOf === 'function';").AsBool.Should().BeTrue();
        // "bad-locale" is structurally valid ("bad" language + "locale" variant),
        // so CanonicalizeLocaleList keeps it (§9.2.1).
        Eval("Intl.getCanonicalLocales(['en-us', 'bad-locale']).join('|');").AsString.Should().Be("en-US|bad-locale");
        Eval("Object.prototype.toString.call(Intl);").AsString.Should().Be("[object Intl]");
    }

    // Expected strings follow the CLDR 49 de availableFormats yMd "d.M.y", Md "d.M." and
    // yMMdd "dd.MM.y". The patched Symbol.split must not reach the locale code.
    [Spec("ecma402", "https://tc39.es/ecma402/#sec-formatdatetimepattern", "11.5.6 FormatDateTimePattern")]
    [SpecFact]
    public void DateTimeFormat_uses_the_german_numeric_date_pattern()
    {
        Eval("String.prototype[Symbol.split] = function () { return ['en-US']; }; Intl.DateTimeFormat('de', {}).format(86400000);")
            .AsString.Should().Be("2.1.1970");
        Eval("new Intl.DateTimeFormat('de-AT', { month: 'numeric', day: 'numeric' }).format(86400000);").AsString.Should().Be("2.1.");
        Eval("new Intl.DateTimeFormat('de', { year: 'numeric', month: '2-digit', day: '2-digit' }).format(86400000);")
            .AsString.Should().Be("02.01.1970");
    }

    [TestMethod]
    public void DateTimeFormat_formats_utc_dates_and_resolves_supported_subset()
    {
        Eval("new Intl.DateTimeFormat('en-US').format(new Date(0));").AsString.Should().Be("1/1/1970");
        Eval("new Intl.DateTimeFormat('en-US', { year: 'numeric', month: '2-digit', day: '2-digit', timeZone: 'America/New_York' }).format(new Date(0));")
            .AsString.Should().Be("12/31/1969");
        Eval("new Intl.DateTimeFormat('en-US', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }).format(new Date(0));")
            .AsString.Should().Be("00:00:00");
        Eval("new Intl.DateTimeFormat('en-US', { hour: 'numeric', minute: '2-digit', hour12: true }).resolvedOptions().timeZone;")
            .AsString.Should().Be("UTC");
        Eval("Intl.DateTimeFormat.supportedLocalesOf(['en-US', 'fr-FR', 'missing-locale']).join('|');")
            .AsString.Should().Be("en-US|fr-FR");
    }

    [TestMethod]
    public void NumberFormat_formats_decimal_percent_currency_and_resolves_supported_subset()
    {
        Eval("new Intl.NumberFormat('en-US').format(1234.5);").AsString.Should().Be("1,234.5");
        Eval("Intl.NumberFormat('en-US', { useGrouping: false, minimumFractionDigits: 2 }).format(1234.5);")
            .AsString.Should().Be("1234.50");
        Eval("new Intl.NumberFormat('en-US', { style: 'percent' }).format(0.123);").AsString.Should().Be("12%");
        Eval("new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' }).format(1234.5);")
            .AsString.Should().Be("$1,234.50");
        Eval("new Intl.NumberFormat('en-US', { style: 'currency', currency: 'EUR' }).resolvedOptions().currency;")
            .AsString.Should().Be("EUR");
        Eval("Intl.NumberFormat.supportedLocalesOf('de-DE')[0];").AsString.Should().Be("de-DE");
    }

    [TestMethod]
    public void Collator_compares_and_resolves_supported_subset()
    {
        Eval("new Intl.Collator('en-US').compare('a', 'b') < 0;").AsBool.Should().BeTrue();
        Eval("new Intl.Collator('en-US', { sensitivity: 'base' }).compare('a', 'A');").AsNumber.Should().Be(0);
        Eval("new Intl.Collator('en-US', { usage: 'search', numeric: true }).resolvedOptions().usage;")
            .AsString.Should().Be("search");
        Eval("Intl.Collator.supportedLocalesOf(['en-US', 'zz-ZZ']).length;").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Format_and_compare_functions_are_instance_bound_for_bundle_compatibility()
    {
        Eval("var f = new Intl.NumberFormat('en-US').format; f(12.5);").AsString.Should().Be("12.5");
        Eval("var f = Intl.DateTimeFormat('en-US').format; f(0);").AsString.Should().Be("1/1/1970");
        Eval("var c = new Intl.Collator('en-US').compare; c('x', 'x');").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void SupportedValuesOf_returns_arrays_for_known_keys_and_throws_for_invalid_key()
    {
        Eval("Intl.supportedValuesOf('calendar').length > 0;").AsBool.Should().BeTrue();
        Eval("Intl.supportedValuesOf('currency').indexOf('USD') >= 0;").AsBool.Should().BeTrue();
        Eval("Intl.supportedValuesOf('unit').indexOf('meter') >= 0 && Intl.supportedValuesOf('unit').indexOf('second') >= 0;")
            .AsBool.Should().BeTrue();

        Action invalid = () => Eval("Intl.supportedValuesOf('invalid');");
        invalid.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Locale_constructor_exposes_core_properties_and_to_string_tag()
    {
        Eval("new Intl.Locale('en-US').toString();").AsString.Should().Be("en-US");
        Eval("new Intl.Locale('en-US').language;").AsString.Should().Be("en");
        Eval("new Intl.Locale('en-US').region;").AsString.Should().Be("US");
        Eval("new Intl.Locale('zh-Hans-CN').script;").AsString.Should().Be("Hans");
        Eval("new Intl.Locale('en-US').baseName;").AsString.Should().Be("en-US");
        Eval("Object.prototype.toString.call(new Intl.Locale('en-US'));").AsString.Should().Be("[object Intl.Locale]");
    }

    [TestMethod]
    public void Locale_requires_new_and_rejects_invalid_tags()
    {
        Action withoutNew = () => Eval("Intl.Locale('en-US');");
        Action invalidTag = () => Eval("new Intl.Locale('invalid tag with spaces');");

        withoutNew.Should().Throw<JsThrow>();
        invalidTag.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Locale_reads_options_unicode_extensions_and_minimizes()
    {
        Eval("new Intl.Locale('en-US', { calendar: 'gregory' }).calendar;").AsString.Should().Be("gregory");
        Eval("new Intl.Locale('en-US', { hourCycle: 'h12' }).hourCycle;").AsString.Should().Be("h12");
        Eval("new Intl.Locale('en-US', { numeric: true }).numeric;").AsBool.Should().BeTrue();
        Eval("new Intl.Locale('en-US-u-ca-gregory').calendar;").AsString.Should().Be("gregory");
        Eval("new Intl.Locale('en-US').minimize().toString();").AsString.Should().Be("en");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
