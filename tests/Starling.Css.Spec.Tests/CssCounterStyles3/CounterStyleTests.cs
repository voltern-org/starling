using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.CounterStyle;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;

namespace Starling.Css.Spec.Tests.CssCounterStyles3;

/// <summary>
/// Conformance for <see href="https://www.w3.org/TR/css-counter-styles-3/">CSS
/// Counter Styles Level 3</see> — the <c>@counter-style</c> at-rule, the counter
/// generation systems, and the predefined styles.
/// </summary>
[TestClass]
[Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/")]
public sealed class CounterStyleTests
{
    private static CounterStyleRule ParseOne(string css)
    {
        var sheet = CssParser.ParseStyleSheet(css);
        var at = sheet.Rules.OfType<AtRule>().Single(r => r.Name == "counter-style");
        CounterStyleParser.TryParse(at, out var rule).Should().BeTrue();
        return rule!;
    }

    private static CounterStyleResolver ResolverFor(string css)
    {
        var sheet = CssParser.ParseStyleSheet(css);
        var rules = CounterStyleParser.ParseAll(sheet);
        return new CounterStyleResolver(rules);
    }

    [TestMethod]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#simple-numeric", section: "6.1")]
    [DataRow("arabic-indic", "١٠٢٣٤٥٦٧٨٩", "٢١٤٧٤٨٣٦٤٨")]
    [DataRow("bengali", "১০২৩৪৫৬৭৮৯", "২১৪৭৪৮৩৬৪৮")]
    [DataRow("cambodian", "១០២៣៤៥៦៧៨៩", "២១៤៧៤៨៣៦៤៨")]
    [DataRow("devanagari", "१०२३४५६७८९", "२१४७४८३६४८")]
    [DataRow("gujarati", "૧૦૨૩૪૫૬૭૮૯", "૨૧૪૭૪૮૩૬૪૮")]
    [DataRow("gurmukhi", "੧੦੨੩੪੫੬੭੮੯", "੨੧੪੭੪੮੩੬੪੮")]
    [DataRow("kannada", "೧೦೨೩೪೫೬೭೮೯", "೨೧೪೭೪೮೩೬೪೮")]
    [DataRow("khmer", "១០២៣៤៥៦៧៨៩", "២១៤៧៤៨៣៦៤៨")]
    [DataRow("lao", "໑໐໒໓໔໕໖໗໘໙", "໒໑໔໗໔໘໓໖໔໘")]
    [DataRow("malayalam", "൧൦൨൩൪൫൬൭൮൯", "൨൧൪൭൪൮൩൬൪൮")]
    [DataRow("mongolian", "᠑᠐᠒᠓᠔᠕᠖᠗᠘᠙", "᠒᠑᠔᠗᠔᠘᠓᠖᠔᠘")]
    [DataRow("myanmar", "၁၀၂၃၄၅၆၇၈၉", "၂၁၄၇၄၈၃၆၄၈")]
    [DataRow("oriya", "୧୦୨୩୪୫୬୭୮୯", "୨୧୪୭୪୮୩୬୪୮")]
    [DataRow("persian", "۱۰۲۳۴۵۶۷۸۹", "۲۱۴۷۴۸۳۶۴۸")]
    [DataRow("tamil", "௧௦௨௩௪௫௬௭௮௯", "௨௧௪௭௪௮௩௬௪௮")]
    [DataRow("telugu", "౧౦౨౩౪౫౬౭౮౯", "౨౧౪౭౪౮౩౬౪౮")]
    [DataRow("thai", "๑๐๒๓๔๕๖๗๘๙", "๒๑๔๗๔๘๓๖๔๘")]
    [DataRow("tibetan", "༡༠༢༣༤༥༦༧༨༩", "༢༡༤༧༤༨༣༦༤༨")]
    public void Predefined_numeric_styles_render_their_digits(string name, string digits, string minimumMagnitude)
    {
        var resolver = CounterStyleResolver.Default;

        resolver.RenderCore(name, 1_023_456_789).Should().Be(digits);
        resolver.RenderCore(name, 0).Should().Be(digits[1].ToString());
        resolver.Render(name, int.MinValue).Should().Be("-" + minimumMagnitude + ". ");
    }

    [TestMethod]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#limited-range", section: "7.1.1")]
    [DataRow("japanese-informal", "千十", "マイナス一、", "、", "一〇〇〇〇", "-10000")]
    [DataRow("japanese-formal", "壱阡壱拾", "マイナス壱、", "、", "一〇〇〇〇", "-10000")]
    [DataRow("korean-hangul-formal", "일천일십", "마이너스 일, ", ", ", "일만", "마이너스 일만")]
    [DataRow("korean-hanja-informal", "千十", "마이너스 一, ", ", ", "萬", "마이너스 萬")]
    [DataRow("korean-hanja-formal", "壹仟壹拾", "마이너스 壹, ", ", ", "壹萬", "마이너스 壹萬")]
    [DataRow("simp-chinese-informal", "一千零一十", "负一、", "、", "一〇〇〇〇", "-10000")]
    [DataRow("simp-chinese-formal", "壹仟零壹拾", "负壹、", "、", "一〇〇〇〇", "-10000")]
    [DataRow("trad-chinese-informal", "一千零一十", "負一、", "、", "一〇〇〇〇", "-10000")]
    [DataRow("trad-chinese-formal", "壹仟零壹拾", "負壹、", "、", "一〇〇〇〇", "-10000")]
    public void East_asian_styles_use_their_sign_and_digit_rules(
        string name, string core, string negative, string suffix, string above, string below)
    {
        var resolver = CounterStyleResolver.Default;

        resolver.RenderCore(name, 1010).Should().Be(core);
        resolver.Render(name, -1).Should().Be(negative);
        resolver.Render(name, 10000).Should().Be(above + suffix);
        resolver.Render(name, -10000).Should().Be(below + suffix);
    }

    [TestMethod]
    [Spec("css-counter-styles-3", "https://drafts.csswg.org/css-counter-styles-3/#extended-range", section: "7.1.2")]
    [DataRow("korean-hangul-formal", 10_001, "일만 일")]
    [DataRow("korean-hanja-formal", 10_001, "壹萬 壹")]
    [DataRow("korean-hanja-informal", 10_001, "萬 一")]
    [DataRow("korean-hanja-informal", 100_000_001, "一億 一")]
    [DataRow("korean-hangul", int.MinValue, "마이너스 이십일억 사천칠백사십팔만 삼천육백사십팔")]
    public void Korean_styles_render_four_digit_groups(string name, int value, string expected)
    {
        CounterStyleResolver.Default.RenderRepresentation(name, value).Should().Be(expected);
    }

    [SpecFact]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#extends-system", section: "3.1.7")]
    public void Only_the_participants_in_an_extends_cycle_extend_decimal()
    {
        var resolver = ResolverFor("""
            @counter-style before-cycle { system: extends first; prefix: 'A'; }
            @counter-style first { system: extends second; suffix: 'B'; }
            @counter-style second { system: extends first; pad: 2 'C'; }
            @counter-style invalid { system: extends first; symbols: 'X'; }
            """);

        resolver.Render("before-cycle", 1).Should().Be("A1B");
        resolver.Render("first", 2).Should().Be("2B");
        resolver.Render("second", 3).Should().Be("C3. ");
        resolver.Render("invalid", 4).Should().Be("4. ");
    }

    [TestMethod]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#extends-system", section: "3.1.7")]
    [DataRow("cjk-heavenly-stem", "fallback: lower-roman", 11, "xi、")]
    [DataRow("cjk-earthly-branch", "fallback: decimal", 13, "13、")]
    [DataRow("cjk-earthly-branch", "", 13, "一三、")]
    [DataRow("armenian", "fallback: arabic-indic", -1, "-١. ")]
    [DataRow("georgian", "fallback: thai", 20000, "๒๐๐๐๐. ")]
    [DataRow("hebrew", "fallback: arabic-indic", 11000, "١١٠٠٠. ")]
    public void Extensions_preserve_predefined_ranges_and_honor_authored_fallbacks(
        string baseName, string descriptors, int value, string expected)
    {
        var resolver = ResolverFor($"@counter-style example {{ system: extends {baseName}; {descriptors} }}");

        resolver.Render("example", value).Should().Be(expected);
    }

    // --- §3 at-rule parsing ---

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#the-counter-style-rule", section: "3")]
    [SpecFact]
    public void Parses_counter_style_at_rule_name_and_system()
    {
        var rule = ParseOne("@counter-style thumbs { system: cyclic; symbols: \"\\1F44D\"; suffix: \" \"; }");
        rule.Name.Should().Be("thumbs");
        rule.System.Should().Be(CounterSystem.Cyclic);
        rule.Symbols.Should().ContainSingle();
        rule.Suffix.Should().Be(" ");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-system", section: "3.1")]
    [SpecFact]
    public void Parses_system_descriptor_for_each_keyword()
    {
        ParseOne("@counter-style a { system: numeric; symbols: '0' '1'; }").System.Should().Be(CounterSystem.Numeric);
        ParseOne("@counter-style b { system: alphabetic; symbols: 'a' 'b'; }").System.Should().Be(CounterSystem.Alphabetic);
        ParseOne("@counter-style c { system: symbolic; symbols: '*'; }").System.Should().Be(CounterSystem.Symbolic);
        ParseOne("@counter-style d { system: additive; additive-symbols: 1 'i'; }").System.Should().Be(CounterSystem.Additive);
        var fixedRule = ParseOne("@counter-style e { system: fixed 3; symbols: 'a' 'b'; }");
        fixedRule.System.Should().Be(CounterSystem.Fixed);
        fixedRule.FixedFirstValue.Should().Be(3);
        var ext = ParseOne("@counter-style f { system: extends decimal; }");
        ext.System.Should().Be(CounterSystem.Extends);
        ext.ExtendsName.Should().Be("decimal");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-additive-symbols", section: "3.1.4")]
    [SpecFact]
    public void Parses_additive_symbols_sorted_descending_by_weight()
    {
        var rule = ParseOne("@counter-style x { system: additive; additive-symbols: 1 'I', 5 'V', 10 'X'; }");
        rule.AdditiveSymbols.Select(a => a.Weight).Should().ContainInOrder(10, 5, 1);
        rule.AdditiveSymbols[0].Symbol.Should().Be("X");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-negative", section: "3.2")]
    [SpecFact]
    public void Parses_negative_prefix_and_suffix()
    {
        var rule = ParseOne("@counter-style x { system: numeric; symbols: '0' '1'; negative: '(' ')'; }");
        rule.NegativePrefix.Should().Be("(");
        rule.NegativeSuffix.Should().Be(")");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-prefix", section: "3.3")]
    [SpecFact]
    public void Parses_prefix_and_suffix_descriptors()
    {
        var rule = ParseOne("@counter-style x { system: numeric; symbols: '0' '1'; prefix: '['; suffix: ']'; }");
        rule.Prefix.Should().Be("[");
        rule.Suffix.Should().Be("]");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-range", section: "3.4")]
    [SpecFact]
    public void Parses_range_and_fallback_descriptors()
    {
        var rule = ParseOne("@counter-style x { system: cyclic; symbols: '*'; range: 1 5; fallback: lower-roman; }");
        rule.HasExplicitRange.Should().BeTrue();
        rule.RangeLow.Should().Be(1);
        rule.RangeHigh.Should().Be(5);
        rule.Fallback.Should().Be("lower-roman");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-pad", section: "3.5")]
    [SpecFact]
    public void Parses_pad_descriptor()
    {
        var rule = ParseOne("@counter-style x { system: numeric; symbols: '0' '1'; pad: 4 '0'; }");
        rule.PadLength.Should().Be(4);
        rule.PadSymbol.Should().Be("0");
    }

    // --- §2/§6 generation systems ---

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#cyclic-system", section: "2.1")]
    [SpecFact]
    public void Cyclic_system_repeats_symbols()
    {
        var r = ResolverFor("@counter-style c { system: cyclic; symbols: 'a' 'b' 'c'; suffix: ''; }");
        r.RenderCore("c", 1).Should().Be("a");
        r.RenderCore("c", 3).Should().Be("c");
        r.RenderCore("c", 4).Should().Be("a");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#fixed-system", section: "2.2")]
    [SpecFact]
    public void Fixed_system_uses_symbols_then_falls_back()
    {
        var r = ResolverFor("@counter-style f { system: fixed; symbols: 'a' 'b' 'c'; suffix: ''; fallback: decimal; }");
        r.RenderCore("f", 1).Should().Be("a");
        r.RenderCore("f", 3).Should().Be("c");
        // Past the symbol run, fixed falls back to decimal.
        r.RenderCore("f", 4).Should().Be("4");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#symbolic-system", section: "2.3")]
    [SpecFact]
    public void Symbolic_system_repeats_chosen_symbol()
    {
        var r = ResolverFor("@counter-style s { system: symbolic; symbols: '*' '\\2020'; suffix: ''; }");
        r.RenderCore("s", 1).Should().Be("*");
        // value 3, two symbols: symbol index (3-1)%2 = 0 ('*'), repeated ceil(3/2)=2 times.
        r.RenderCore("s", 3).Should().Be("**");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#alphabetic-system", section: "2.4")]
    [SpecFact]
    public void Alphabetic_system_is_bijective_base_n()
    {
        var r = ResolverFor("@counter-style a { system: alphabetic; symbols: 'a' 'b' 'c'; suffix: ''; }");
        r.RenderCore("a", 1).Should().Be("a");
        r.RenderCore("a", 3).Should().Be("c");
        r.RenderCore("a", 4).Should().Be("aa");
        r.RenderCore("a", 7).Should().Be("ba");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#numeric-system", section: "2.5")]
    [SpecFact]
    public void Numeric_system_is_positional_base_n()
    {
        var r = ResolverFor("@counter-style n { system: numeric; symbols: '0' '1' '2' '3' '4' '5' '6' '7' '8' '9'; suffix: ''; }");
        r.RenderCore("n", 0).Should().Be("0");
        r.RenderCore("n", 12).Should().Be("12");
        r.RenderCore("n", 100).Should().Be("100");
        // Base-2 numeric: 5 -> "101".
        var bin = ResolverFor("@counter-style b { system: numeric; symbols: '0' '1'; suffix: ''; }");
        bin.RenderCore("b", 5).Should().Be("101");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#additive-system", section: "2.6")]
    [SpecFact]
    public void Additive_system_uses_sign_value_notation()
    {
        var r = ResolverFor(
            "@counter-style roman { system: additive; suffix: ''; " +
            "additive-symbols: 1000 'M', 900 'CM', 500 'D', 400 'CD', 100 'C', 90 'XC', " +
            "50 'L', 40 'XL', 10 'X', 9 'IX', 5 'V', 4 'IV', 1 'I'; }");
        r.RenderCore("roman", 4).Should().Be("IV");
        r.RenderCore("roman", 2023).Should().Be("MMXXIII");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-system", section: "3.1")]
    [SpecFact]
    public void Extends_inherits_base_system_and_overrides_descriptors()
    {
        var r = ResolverFor(
            "@counter-style paren { system: extends decimal; prefix: '('; suffix: ') '; }");
        // Core comes from decimal; affixes from this rule.
        r.RenderCore("paren", 3).Should().Be("3");
        r.Render("paren", 3).Should().Be("(3) ");
    }

    // --- §6 prefix / suffix / negative / pad / range / fallback ---

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#generate-a-counter", section: "6")]
    [SpecFact]
    public void Render_wraps_core_with_prefix_and_suffix()
    {
        var r = ResolverFor("@counter-style n { system: numeric; symbols: '0' '1' '2' '3' '4' '5' '6' '7' '8' '9'; prefix: '#'; suffix: ': '; }");
        r.Render("n", 7).Should().Be("#7: ");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-negative", section: "3.2")]
    [SpecFact]
    public void Negative_values_get_negative_prefix_and_suffix()
    {
        var r = ResolverFor("@counter-style n { system: numeric; symbols: '0' '1' '2' '3' '4' '5' '6' '7' '8' '9'; negative: '(' ')'; suffix: ''; }");
        r.Render("n", -12).Should().Be("(12)");
        r.Render("n", 12).Should().Be("12");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-pad", section: "3.5")]
    [SpecFact]
    public void Pad_left_pads_to_minimum_length()
    {
        var r = ResolverFor("@counter-style n { system: numeric; symbols: '0' '1' '2' '3' '4' '5' '6' '7' '8' '9'; pad: 3 '0'; suffix: ''; }");
        r.RenderCore("n", 5).Should().Be("005");
        r.RenderCore("n", 42).Should().Be("042");
        r.RenderCore("n", 1234).Should().Be("1234");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-range", section: "3.4")]
    [SpecFact]
    public void Out_of_range_value_uses_fallback()
    {
        var r = ResolverFor("@counter-style c { system: cyclic; symbols: '*'; range: 1 3; fallback: decimal; suffix: ''; }");
        r.RenderCore("c", 2).Should().Be("*");
        // 5 is outside [1,3], so decimal renders it.
        r.RenderCore("c", 5).Should().Be("5");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-range", section: "3.4")]
    [SpecFact]
    public void Multiple_comma_separated_range_segments_each_match()
    {
        // §3.4: `range` accepts comma-separated segments; a value is in range if
        // it falls within ANY segment. Here [1 3] and [7 9] are accepted; values
        // between/after fall back to decimal.
        var r = ResolverFor("@counter-style m { system: cyclic; symbols: '*'; range: 1 3, 7 9; fallback: decimal; suffix: ''; }");
        r.RenderCore("m", 2).Should().Be("*");   // in [1,3]
        r.RenderCore("m", 8).Should().Be("*");   // in [7,9]
        r.RenderCore("m", 5).Should().Be("5");   // gap between segments → fallback
        r.RenderCore("m", 10).Should().Be("10"); // past last segment → fallback
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#counter-style-range", section: "3.4")]
    [SpecFact]
    public void Range_segment_with_infinite_bound_is_open_ended()
    {
        // `infinite` leaves that side unbounded.
        var r = ResolverFor("@counter-style hi { system: cyclic; symbols: '*'; range: 5 infinite; fallback: decimal; suffix: ''; }");
        r.RenderCore("hi", 4).Should().Be("4");    // below 5 → fallback
        r.RenderCore("hi", 5).Should().Be("*");    // at lower bound
        r.RenderCore("hi", 9999).Should().Be("*"); // open-ended upper
    }

    // --- §7 predefined styles ---

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#simple-numeric", section: "7.1.1")]
    [SpecFact]
    public void Predefined_decimal_and_leading_zero()
    {
        var r = CounterStyleResolver.Default;
        r.RenderCore("decimal", 42).Should().Be("42");
        r.RenderCore("decimal-leading-zero", 1).Should().Be("01");
        r.RenderCore("decimal-leading-zero", 9).Should().Be("09");
        r.RenderCore("decimal-leading-zero", 10).Should().Be("10");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#complex-predefined-counters", section: "7.3")]
    [SpecFact]
    public void Predefined_roman()
    {
        var r = CounterStyleResolver.Default;
        r.RenderCore("lower-roman", 4).Should().Be("iv");
        r.RenderCore("lower-roman", 9).Should().Be("ix");
        r.RenderCore("upper-roman", 2023).Should().Be("MMXXIII");
        // Out of roman range (> 3999) falls back to decimal.
        r.RenderCore("lower-roman", 4000).Should().Be("4000");
    }

    [Spec("css-counter-styles-3", "https://drafts.csswg.org/css-counter-styles-3/#simple-numeric")]
    [SpecFact]
    public void Predefined_additive_styles_respect_their_ranges()
    {
        var resolver = CounterStyleResolver.Default;
        (string Style, int UpperBound, string First, string Last)[] cases =
        [
            ("armenian", 9999, "Ա", "ՔՋՂԹ"),
            ("upper-armenian", 9999, "Ա", "ՔՋՂԹ"),
            ("lower-armenian", 9999, "ա", "քջղթ"),
            ("georgian", 19999, "ა", "ჵჰშჟთ"),
            ("hebrew", 10999, "א", "י׳תתקצט"),
        ];

        foreach (var (style, upperBound, first, last) in cases)
        {
            resolver.RenderCore(style, 1).Should().Be(first, style);
            resolver.RenderCore(style, upperBound).Should().Be(last, style);
            resolver.RenderCore(style, upperBound + 1).Should().Be((upperBound + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), style);
            resolver.RenderCore(style, 0).Should().Be("0", style);
            resolver.RenderCore(style, -15).Should().Be("-15", style);
            resolver.RenderCore(style, int.MinValue).Should().Be("-2147483648", style);
        }
    }

    [Spec("css-counter-styles-3", "https://drafts.csswg.org/css-counter-styles-3/#simple-numeric")]
    [SpecFact]
    public void Hebrew_preserves_traditional_fifteen_and_sixteen_inside_larger_values()
    {
        var resolver = CounterStyleResolver.Default;
        resolver.Render("hebrew", 15).Should().Be("טו. ");
        resolver.RenderCore("hebrew", 1016).Should().Be("א׳טז");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#alphabetic-system", section: "7.1.2")]
    [SpecFact]
    public void Predefined_alpha()
    {
        var r = CounterStyleResolver.Default;
        r.RenderCore("lower-alpha", 1).Should().Be("a");
        r.RenderCore("lower-alpha", 26).Should().Be("z");
        r.RenderCore("lower-alpha", 27).Should().Be("aa");
        r.RenderCore("upper-alpha", 28).Should().Be("AB");
        r.RenderCore("lower-latin", 27).Should().Be("aa");
    }

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#disc", section: "7.4")]
    [SpecFact]
    public void Predefined_glyph_styles_and_full_marker_text()
    {
        var r = CounterStyleResolver.Default;
        r.RenderCore("disc", 1).Should().Be(CounterStyleResolver.Disc);
        r.RenderCore("circle", 1).Should().Be(CounterStyleResolver.Circle);
        r.RenderCore("square", 1).Should().Be(CounterStyleResolver.Square);
        // Numeric predefined styles render with the ". " suffix.
        r.Render("decimal", 3).Should().Be("3. ");
        // Glyph styles have an empty suffix.
        r.Render("disc", 1).Should().Be(CounterStyleResolver.Disc);
    }

    // --- engine integration ---

    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#the-counter-style-rule", section: "3")]
    [SpecFact]
    public void Style_engine_registers_counter_styles_from_sheets()
    {
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet(
            "@counter-style box { system: cyclic; symbols: 'x'; suffix: ''; }"));
        engine.CounterStyles.RenderCore("box", 7).Should().Be("x");
        // Predefined styles are still resolvable through the engine resolver.
        engine.CounterStyles.RenderCore("lower-roman", 4).Should().Be("iv");
    }
}
