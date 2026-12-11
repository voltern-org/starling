using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>
/// End-to-end coverage for the ES2024 String constructor and String.prototype
/// surface installed by <c>StringCtor.Install</c>.
/// </summary>
[TestClass]
public class StringTests
{
    [TestMethod]
    public void Constructor_call_and_construct_coerce_values()
    {
        Eval("String();").AsString.Should().Be(string.Empty);
        Eval("String(123);").AsString.Should().Be("123");
        Eval("String(true);").AsString.Should().Be("true");
        Eval("var s = new String('abc'); s.toString();").AsString.Should().Be("abc");
        Eval("var s = new String('abc'); s.valueOf();").AsString.Should().Be("abc");
        Eval("var s = new String('abc'); s.length;").AsNumber.Should().Be(3);
        Eval("var s = new String('abc'); s[1];").AsString.Should().Be("b");
    }

    [TestMethod]
    public void Static_fromCharCode_and_fromCodePoint_handle_code_units_and_scalars()
    {
        Eval("String.fromCharCode(65, 66, 67);").AsString.Should().Be("ABC");
        Eval("String.fromCharCode(65537);").AsString.Should().Be("\u0001");
        Eval("String.fromCharCode(NaN);").AsString.Should().Be("\u0000");
        Eval("String.fromCodePoint(0x41, 0x1F600);").AsString.Should().Be("A😀");
        Eval("String.fromCodePoint();").AsString.Should().Be(string.Empty);
    }

    [TestMethod]
    public void Static_raw_interleaves_raw_segments_and_substitutions()
    {
        Eval("String.raw({ raw: { '0': 'a', '1': 'c', length: 2 } }, 'b');").AsString.Should().Be("abc");
        Eval("String.raw({ raw: { '0': 'x', length: 1 } });").AsString.Should().Be("x");
    }

    [TestMethod]
    public void Code_unit_and_code_point_accessors_cover_edges()
    {
        Eval("'abc'.at(1);").AsString.Should().Be("b");
        Eval("'abc'.at(-1);").AsString.Should().Be("c");
        Eval("'abc'.at(9);").IsUndefined.Should().BeTrue();
        Eval("'abc'.charAt(9);").AsString.Should().Be(string.Empty);
        Eval("'abc'.charCodeAt(1);").AsNumber.Should().Be(98);
        double.IsNaN(Eval("'abc'.charCodeAt(9);").AsNumber).Should().BeTrue();
        Eval("'😀'.codePointAt(0);").AsNumber.Should().Be(0x1F600);
        Eval("'😀'.codePointAt(1);").AsNumber.Should().Be(0xDE00);
        Eval("'😀'.codePointAt(2);").IsUndefined.Should().BeTrue();
    }

    [TestMethod]
    public void Search_and_position_methods_use_string_patterns()
    {
        Eval("'hello'.includes('ell');").AsBool.Should().BeTrue();
        Eval("'hello'.includes('ell', 2);").AsBool.Should().BeFalse();
        Eval("'hello'.startsWith('he');").AsBool.Should().BeTrue();
        Eval("'hello'.startsWith('el', 1);").AsBool.Should().BeTrue();
        Eval("'hello'.endsWith('lo');").AsBool.Should().BeTrue();
        Eval("'hello'.endsWith('l', 3);").AsBool.Should().BeTrue();
        Eval("'banana'.indexOf('na');").AsNumber.Should().Be(2);
        Eval("'banana'.indexOf('na', 3);").AsNumber.Should().Be(4);
        Eval("'banana'.lastIndexOf('na');").AsNumber.Should().Be(4);
        Eval("'banana'.lastIndexOf('na', 3);").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void IndexOf_empty_pattern_clamps_position_to_string_length()
    {
        Eval("''.indexOf('', 0);").AsNumber.Should().Be(0);
        Eval("''.indexOf('', 1);").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Mixed_type_addition_evaluates_left_to_right()
    {
        Eval("2.0 + 3.0 + 'm';").AsString.Should().Be("5m");
        Eval("2 + 3 + 'm';").AsString.Should().Be("5m");
        Eval("2.0 + 3.0 + 'm' + 'x';").AsString.Should().Be("5mx");
        Eval("1 + 2 + 3 + '4';").AsString.Should().Be("64");
        Eval("'m' + 2 + 3;").AsString.Should().Be("m23");
        Eval("2 + 'm' + 3;").AsString.Should().Be("2m3");
    }

    [TestMethod]
    public void String_concatenation_compound_assignment_preserves_references()
    {
        var r = Eval(@"
            var foo = 'foo';
            foo += 'foo';
            var bar = foo;
            bar += 'bar';
            foo + ',' + bar;
        ");

        r.AsString.Should().Be("foofoo,foofoobar");
    }

    [TestMethod]
    public void Long_concatenations_keep_order_equality_and_map_identity()
    {
        // Strings past 256 code units are built from lazy concatenation
        // nodes; this mixes prepends and appends, nodes of nodes, a length
        // read before flattening, and a Map key built two different ways.
        var r = Eval(@"
            var s = '';
            for (var i = 0; i < 300; i++) { s = (i % 10) + s + 'x'; }
            var len = s.length;
            var t = s + s;
            var m = new Map();
            m.set('k'.repeat(400), 1);
            var k = '';
            for (var j = 0; j < 400; j++) { k += 'k'; }
            [len, s.slice(0, 12), s.slice(-3), t.length, t.indexOf('x9'), t === s.concat(s), m.get(k)].join('|');
        ");

        r.AsString.Should().Be("600|987654321098|xxx|1200|599|true|1");
    }

    [TestMethod]
    public void Slicing_and_substring_methods_clamp_and_swap_indices()
    {
        Eval("'abcdef'.slice(1, 4);").AsString.Should().Be("bcd");
        Eval("'abcdef'.slice(-3, -1);").AsString.Should().Be("de");
        Eval("'abcdef'.slice(4, 1);").AsString.Should().Be(string.Empty);
        Eval("'abcdef'.substring(4, 1);").AsString.Should().Be("bcd");
        Eval("'abcdef'.substring(-2, 2);").AsString.Should().Be("ab");

        // Long substrings share the source's characters until read; they must
        // read the right range alone, nested and inside concatenations.
        var digits = string.Concat(Enumerable.Range(0, 1000).Select(i => (char)('0' + (i % 10))));
        const string Long = "var d = ''; for (var i = 0; i < 1000; i++) { d += i % 10; } ";
        Eval(Long + "d.slice(3, 700);").AsString.Should().Be(digits[3..700]);
        Eval(Long + "d.substring(900, 1);").AsString.Should().Be(digits[1..900]);
        Eval(Long + "d.substr(-600, 500);").AsString.Should().Be(digits.Substring(400, 500));
        Eval(Long + "d.slice(5, 905).slice(300).substring(1, 400);").AsString.Should().Be(digits[306..705]);
        Eval(Long + "var a = d.slice(1, 400); var b = d.slice(600, 999); (b + 'x' + a + (a + b)).split('x').join('|');")
            .AsString.Should().Be(digits[600..999] + "|" + digits[1..400] + digits[1..400] + digits[600..999]);
    }

    [TestMethod]
    public void Concatenation_padding_repeat_and_case_mapping_work()
    {
        Eval("'a'.concat('b', 3);").AsString.Should().Be("ab3");
        Eval("'x'.padStart(4, 'ab');").AsString.Should().Be("abax");
        Eval("'x'.padEnd(4, 'ab');").AsString.Should().Be("xaba");
        Eval("'x'.padStart(2, '');").AsString.Should().Be("x");
        Eval("'ha'.repeat(3);").AsString.Should().Be("hahaha");
        Eval("'AbC'.toLowerCase();").AsString.Should().Be("abc");
        Eval("'AbC'.toUpperCase();").AsString.Should().Be("ABC");
        Eval("'AbC'.toLocaleLowerCase();").AsString.Should().Be("abc");
        Eval("'AbC'.toLocaleUpperCase();").AsString.Should().Be("ABC");
    }

    [TestMethod]
    public void Trimming_normalization_and_locale_compare_are_invariant()
    {
        Eval("'  hi  '.trim();").AsString.Should().Be("hi");
        Eval("'  hi  '.trimStart();").AsString.Should().Be("hi  ");
        Eval("'  hi  '.trimEnd();").AsString.Should().Be("  hi");
        Eval("''.trimLeft === ''.trimStart;").AsBool.Should().BeTrue();
        Eval("''.trimRight === ''.trimEnd;").AsBool.Should().BeTrue();
        Eval("'  hi  '.trimLeft();").AsString.Should().Be("hi  ");
        Eval("'  hi  '.trimRight();").AsString.Should().Be("  hi");
        Eval("'\uFEFFhi\uFEFF'.trim();").AsString.Should().Be("hi");
        Eval("'abc'.normalize();").AsString.Should().Be("abc");
        Eval("'abc'.normalize('NFD');").AsString.Should().Be("abc");
        Eval("'a'.localeCompare('a');").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Replace_and_replaceAll_support_string_patterns_and_substitutions()
    {
        Eval("'banana'.replace('na', 'NA');").AsString.Should().Be("baNAna");
        Eval("'banana'.replaceAll('na', 'NA');").AsString.Should().Be("baNANA");
        Eval("'abc'.replace('b', \"$&-$`-$'\");").AsString.Should().Be("ab-a-cc");
        Eval("'abc'.replace('b', function(m, i, s) { return m + i + s; });").AsString.Should().Be("ab1abcc");
        Eval("'ab'.replaceAll('', '.');").AsString.Should().Be(".a.b.");
    }

    [TestMethod]
    public void Split_supports_string_separators_limits_and_empty_separator()
    {
        Eval("var a = 'a,b,c'.split(','); a[0] + a[1] + a[2] + a.length;").AsString.Should().Be("abc3");
        Eval("var a = 'a,b,c'.split(',', 2); a[0] + a[1] + a.length;").AsString.Should().Be("ab2");
        Eval("var a = 'abc'.split(''); a[0] + a[1] + a[2] + a.length;").AsString.Should().Be("abc3");
        Eval("var a = 'abc'.split(); a[0] + a.length;").AsString.Should().Be("abc1");
        Eval("'abc'.split('', 0).length;").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Split_returns_a_real_array_with_array_prototype_methods()
    {
        // Regression: split returned a bare array-like (no Array.prototype), so
        // the ubiquitous `.split(x).join(y)` / `.map(...)` failed with
        // "join is not a function". §22.1.3.21 mandates a genuine Array.
        Eval("Array.isArray('a,b,c'.split(','));").AsBool.Should().BeTrue();
        Eval("'a,b,c'.split(',').join('-');").AsString.Should().Be("a-b-c");
        Eval("'1,2,3'.split(',').map(function(x){return x+x;}).join('');").AsString.Should().Be("112233");
        Eval("'a,b,c'.split(',') instanceof Array;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Template_literals_stringify_arrays()
    {
        Eval("var a = [1,2,'three',true]; 'test ' + a;").AsString.Should().Be("test 1,2,three,true");
        Eval("var a = [1,2,'three',true]; `test ${a}`;").AsString.Should().Be("test 1,2,three,true");
    }

    [TestMethod]
    public void Template_literal_can_be_computed_object_key()
    {
        Eval("({ [`key`]: 'value' }).key;").AsString.Should().Be("value");
    }

    [TestMethod]
    public void String_iterator_has_proper_iterator_prototype_chain()
    {
        var r = Eval(@"
            var iterator = ''[Symbol.iterator]();
            var proto1 = Object.getPrototypeOf(iterator);
            var proto2 = Object.getPrototypeOf(proto1);
            proto2.hasOwnProperty(Symbol.iterator) + ','
                + proto1.hasOwnProperty(Symbol.iterator) + ','
                + iterator.hasOwnProperty(Symbol.iterator) + ','
                + (iterator[Symbol.iterator]() === iterator);
        ");

        r.AsString.Should().Be("true,false,false,true");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string.prototype.localecompare", "String.prototype.localeCompare")]
    public void LocaleCompare_accepts_lone_surrogates()
    {
        Eval("['\\uD800'.localeCompare('a') > 0, 'a'.localeCompare('\\uDC00') < 0, '\\uD800'.localeCompare('\\uD800')].join()")
            .AsString.Should().Be("true,true,0");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string.prototype.normalize", "String.prototype.normalize")]
    public void Normalize_keeps_lone_surrogates()
    {
        Eval("var s = 'e\\u0301\\uD800x\\uDC00'; [s.normalize('NFC') === '\\u00E9\\uD800x\\uDC00', s.normalize('NFD') === s, '\\uDC00'.normalize('NFKC').length].join()")
            .AsString.Should().Be("true,true,1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-sv", "Static Semantics: SV")]
    public void Braced_escape_of_a_lone_surrogate_is_one_code_unit()
    {
        Eval("var s = '\\u{d83e}\\u{dd21}'; [s === '\\u{1f921}', '\\u{1f921}'.at(0) === '\\u{d83e}', '\\u{dc00}'.length].join()")
            .AsString.Should().Be("true,true,1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string.prototype.repeat", "String.prototype.repeat")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-stringpad", "StringPad")]
    public void Repeat_and_pad_build_strings_of_many_millions_of_code_units()
    {
        Eval("var s = '0'.repeat(2 ** 24) + '1234'; [s.length, s.charAt(2 ** 24 - 1), s.slice(-4), 'a'.padEnd(2 ** 21, 'xy').length].join()")
            .AsString.Should().Be("16777220,0,1234,2097152");
        Eval("try { 'a'.padStart(2 ** 53 - 1, 'b'); 'no throw'; } catch (e) { e.constructor.name; }")
            .AsString.Should().Be("RangeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string.prototype.touppercase", "String.prototype.toUpperCase")]
    public void Case_conversion_maps_dotless_i_long_s_and_unicode_17_pairs()
    {
        // Expected values come from Node.js.
        Eval("['\\u0131', '\\u017F', '\\uA7CF', '\\uA7D3', '\\uA7D5'].map(function (c) { return c.toUpperCase().charCodeAt(0).toString(16); }).join() + '|'"
            + " + ['\\uA7CE', '\\uA7D2', '\\uA7D4'].map(function (c) { return c.toLowerCase().charCodeAt(0).toString(16); }).join() + '|' + '\\u0131\\u017F\\u00DF'.toUpperCase()")
            .AsString.Should().Be("49,53,a7ce,a7d2,a7d4|a7cf,a7d3,a7d5|ISSS");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getsubstitution", "GetSubstitution")]
    public void Replacement_tokens_substitute_and_stop_at_the_longest_string()
    {
        // 2^15 "$1" tokens that each copy 2^20 code units ask for 2^35 code
        // units. Expected values come from Node.js.
        Eval("var x = '1'.repeat(2 ** 20); try { x.replace(/(.+)/g, '$1'.repeat(2 ** 15)); 'no throw'; } catch (e) { e.constructor.name; }")
            .AsString.Should().Be("RangeError");
        Eval("'xabcy'.replace(/(b)(c)?/g, '[$1$2$&$`$\\'$$$<n>$9]') + '|' + 'aXbXc'.replace(/X/g, '$`')")
            .AsString.Should().Be("xa[bcbcxay$$<n>$9]y|aabaXbc");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
