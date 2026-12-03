using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>
/// Tests for the <c>JSON</c> intrinsic, §25.5. Each test runs in a fresh runtime.
/// </summary>
[TestClass]
public class JsonTests
{
    // ============================================================
    // JSON.parse — primitives and shapes
    // ============================================================

    [TestMethod]
    public void Parse_null_primitive()
    {
        var v = Eval("JSON.parse('null');");
        v.IsNull.Should().BeTrue();
    }

    [TestMethod]
    public void Parse_true_primitive()
    {
        Eval("JSON.parse('true');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Parse_number_primitive()
    {
        Eval("JSON.parse('42');").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Parse_string_primitive()
    {
        Eval("JSON.parse('\"hi\"');").AsString.Should().Be("hi");
    }

    [TestMethod]
    public void Parse_negative_and_exponent_numbers()
    {
        Eval("JSON.parse('-3.5');").AsNumber.Should().Be(-3.5);
        Eval("JSON.parse('1e3');").AsNumber.Should().Be(1000);
    }

    [TestMethod]
    public void Parse_numbers_cover_safe_integer_fraction_and_signed_forms()
    {
        Eval("JSON.parse('-1');").AsNumber.Should().Be(-1);
        Eval("JSON.parse('-0');").AsNumber.Should().Be(0);
        Eval("JSON.parse('9007199254740991');").AsNumber.Should().Be(9007199254740991d);
        Eval("JSON.parse('0.1');").AsNumber.Should().Be(0.1d);
        Eval("JSON.parse('1E-2');").AsNumber.Should().Be(0.01d);
    }

    [TestMethod]
    public void Parse_escape_sequences()
    {
        // JS source: JSON.parse('"\n\tA"')  — the JS string literal
        // contains literal backslashes, so when JSON.parse receives the text
        // it sees the six characters {", \, n, \, t, \, u, 0, 0, 4, 1, "}
        // and decodes them to {newline, tab, 'A'}.
        Eval("JSON.parse('\"\\\\n\\\\t\\\\u0041\"');").AsString.Should().Be("\n\tA");
    }

    [TestMethod]
    public void Parse_all_json_string_escape_sequences()
    {
        Eval("JSON.parse('{\"a\":\"\\\\\\\"\"}').a;").AsString.Should().Be("\"");
        Eval("JSON.parse('{\"a\":\"\\\\\\\\\"}').a;").AsString.Should().Be("\\");
        Eval("JSON.parse('{\"a\":\"\\\\/\"}').a;").AsString.Should().Be("/");
        Eval("JSON.parse('{\"a\":\"\\\\b\"}').a;").AsString.Should().Be("\b");
        Eval("JSON.parse('{\"a\":\"\\\\f\"}').a;").AsString.Should().Be("\f");
        Eval("JSON.parse('{\"a\":\"\\\\n\"}').a;").AsString.Should().Be("\n");
        Eval("JSON.parse('{\"a\":\"\\\\r\"}').a;").AsString.Should().Be("\r");
        Eval("JSON.parse('{\"a\":\"\\\\t\"}').a;").AsString.Should().Be("\t");
        Eval("JSON.parse('{\"a\":\"\\\\u0000\"}').a;").AsString.Should().Be("\0");
        Eval("JSON.parse('{\"a\":\"\\\\u0001\"}').a;").AsString.Should().Be("\x01");
        Eval("JSON.parse('{\"a\":\"\\\\u003C\"}').a;").AsString.Should().Be("<");
        Eval("JSON.parse('{\"a\":\"\\\\u003e\"}').a;").AsString.Should().Be(">");
    }

    [TestMethod]
    public void Parse_escape_sequences_in_property_names()
    {
        Eval("JSON.parse('{\"abc\\\\tdef\":\"42\"}').hasOwnProperty('abc\\tdef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\ndef\":\"42\"}').hasOwnProperty('abc\\ndef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\fdef\":\"42\"}').hasOwnProperty('abc\\fdef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\bdef\":\"42\"}').hasOwnProperty('abc\\bdef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\rdef\":\"42\"}').hasOwnProperty('abc\\rdef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\r\\\\ndef\":\"42\"}').hasOwnProperty('abc\\r\\ndef');").AsBool.Should().BeTrue();
        Eval("JSON.parse('{\"abc\\\\\\\"def\":\"42\"}').hasOwnProperty('abc\"def');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Parse_object_with_nested_array()
    {
        // Round-trip through stringify since we can't yet index arrays via
        // literal syntax. Verifies structure + value reproduction.
        Eval("JSON.stringify(JSON.parse('{\"a\":[1,2,{\"b\":true}]}'));")
            .AsString.Should().Be("{\"a\":[1,2,{\"b\":true}]}");
    }

    [TestMethod]
    public void Parse_array_indexable_and_has_length()
    {
        Eval("var a = JSON.parse('[10,20,30]'); a.length;").AsNumber.Should().Be(3);
        Eval("var a = JSON.parse('[10,20,30]'); a[1];").AsNumber.Should().Be(20);
    }

    // ============================================================
    // JSON.parse — invalid grammar throws SyntaxError
    // ============================================================

    [TestMethod]
    [DataRow("'{\"a\":1,}'")]      // trailing comma in object
    [DataRow("'[1,2,]'")]           // trailing comma in array
    [DataRow("'{a:1}'")]            // unquoted key
    [DataRow("\"'single'\"")]      // single-quoted strings rejected
    [DataRow("'undefined'")]
    [DataRow("'NaN'")]
    [DataRow("'.5'")]               // bare-fraction number
    public void Parse_invalid_throws_syntax_error(string src)
    {
        var action = () => Eval($"JSON.parse({src});");
        action.Should().Throw<JsThrow>();
    }

    // ============================================================
    // JSON.parse — reviver
    // ============================================================

    [TestMethod]
    public void Parse_reviver_multiplies_numbers()
    {
        var s = Eval(@"
            var a = JSON.parse('[1,2,3]', (k, v) => typeof v === 'number' ? v * 10 : v);
            JSON.stringify(a);
        ");
        s.AsString.Should().Be("[10,20,30]");
    }

    [TestMethod]
    public void Parse_reviver_returning_undefined_drops_key()
    {
        var s = Eval(@"
            var o = JSON.parse('{""a"":1,""b"":2}', (k, v) => k === 'a' ? undefined : v);
            JSON.stringify(o);
        ");
        s.AsString.Should().Be("{\"b\":2}");
    }

    // ============================================================
    // JSON.stringify — primitives, objects, arrays
    // ============================================================

    [TestMethod]
    public void Stringify_flat_object()
    {
        Eval("JSON.stringify({a:1, b:\"x\", c:true, d:null});")
            .AsString.Should().Be("{\"a\":1,\"b\":\"x\",\"c\":true,\"d\":null}");
    }

    [TestMethod]
    public void Stringify_nan_and_infinity_become_null()
    {
        Eval("JSON.stringify(NaN);").AsString.Should().Be("null");
        Eval("JSON.stringify(Infinity);").AsString.Should().Be("null");
        Eval("JSON.stringify(-Infinity);").AsString.Should().Be("null");
    }

    [TestMethod]
    public void Stringify_undefined_in_object_is_omitted()
    {
        Eval("JSON.stringify({a:1, b:undefined, c:3});")
            .AsString.Should().Be("{\"a\":1,\"c\":3}");
    }

    [TestMethod]
    public void Stringify_undefined_in_array_becomes_null()
    {
        // Build an array with an undefined slot through JSON.parse + mutation.
        var s = Eval(@"
            var a = JSON.parse('[0,0,0]');
            a[0] = 1;
            a[1] = undefined;
            a[2] = 3;
            JSON.stringify(a);
        ");
        s.AsString.Should().Be("[1,null,3]");
    }

    [TestMethod]
    public void Stringify_function_value_omitted_from_object()
    {
        Eval("JSON.stringify({a:1, f: function(){}, b:2});")
            .AsString.Should().Be("{\"a\":1,\"b\":2}");
    }

    [TestMethod]
    public void Stringify_function_in_array_becomes_null()
    {
        var s = Eval(@"
            var a = JSON.parse('[0,0]');
            a[0] = function(){};
            a[1] = 7;
            JSON.stringify(a);
        ");
        s.AsString.Should().Be("[null,7]");
    }

    [TestMethod]
    public void Stringify_honors_toJSON()
    {
        Eval("JSON.stringify({ toJSON: function() { return 'custom'; } });")
            .AsString.Should().Be("\"custom\"");
    }

    [TestMethod]
    public void Stringify_cycle_throws_type_error()
    {
        var action = () => Eval("var a = {}; a.self = a; JSON.stringify(a);");
        action.Should().Throw<JsThrow>();
    }

    // ============================================================
    // JSON.stringify — replacer + space
    // ============================================================

    [TestMethod]
    public void Stringify_replacer_array_keeps_allowed_keys_only()
    {
        Eval("JSON.stringify({a:1, b:2, c:3}, ['a', 'c']);")
            .AsString.Should().Be("{\"a\":1,\"c\":3}");
    }

    [TestMethod]
    public void Stringify_replacer_function_drops_key()
    {
        Eval("JSON.stringify({a:1, b:2}, function(k, v) { return k === 'a' ? undefined : v; });")
            .AsString.Should().Be("{\"b\":2}");
    }

    [TestMethod]
    public void Stringify_indent_number_pretty_prints_object()
    {
        Eval("JSON.stringify({a:1}, null, 2);")
            .AsString.Should().Be("{\n  \"a\": 1\n}");
    }

    [TestMethod]
    public void Stringify_indent_number_pretty_prints_nested_arrays()
    {
        Eval("JSON.stringify([[]], null, 2);")
            .AsString.Should().Be("[\n  []\n]");
    }

    [TestMethod]
    public void Stringify_indent_string_pretty_prints_array()
    {
        Eval("JSON.stringify(JSON.parse('[1,2]'), null, '\t');")
            .AsString.Should().Be("[\n\t1,\n\t2\n]");
    }

    [TestMethod]
    public void Stringify_nested_indent_levels_grow()
    {
        // Nested object inside object — indent grows by one gap per level.
        Eval("JSON.stringify({a:{b:1}}, null, 2);")
            .AsString.Should().Be("{\n  \"a\": {\n    \"b\": 1\n  }\n}");
    }

    // ============================================================
    // Helpers
    // ============================================================

    // ============================================================
    // Nesting deeper than the native stack can follow
    // ============================================================

    private const string CatchName = "var r; try { run(); r = 'returned'; } catch (e) { r = e.name; } r;";

    [TestMethod]
    public void Parse_of_very_deep_arrays_throws_a_RangeError()
        => Eval("function run() { JSON.parse('['.repeat(200000) + ']'.repeat(200000)); }" + CatchName)
            .AsString.Should().Be("RangeError");

    [TestMethod]
    public void Parse_of_very_deep_objects_throws_a_RangeError()
        => Eval("function run() { JSON.parse('{\"a\":'.repeat(200000) + '1' + '}'.repeat(200000)); }" + CatchName)
            .AsString.Should().Be("RangeError");

    [TestMethod]
    public void Parse_of_very_deep_arrays_with_a_reviver_throws_a_RangeError()
        => Eval("function run() { JSON.parse('['.repeat(200000) + ']'.repeat(200000), function (k, v) { return v; }); }" + CatchName)
            .AsString.Should().Be("RangeError");

    [TestMethod]
    public void Stringify_of_very_deep_arrays_throws_a_RangeError()
        => Eval("var root = [], tip = root; for (var i = 0; i < 200000; i++) { var next = []; tip.push(next); tip = next; }" +
                "function run() { JSON.stringify(root); }" + CatchName)
            .AsString.Should().Be("RangeError");

    [TestMethod]
    public void Stringify_of_very_deep_objects_throws_a_RangeError()
        => Eval("var root = {}, tip = root; for (var i = 0; i < 200000; i++) { tip.a = {}; tip = tip.a; }" +
                "function run() { JSON.stringify(root, null, 1); }" + CatchName)
            .AsString.Should().Be("RangeError");

    [TestMethod]
    public void Parse_and_stringify_round_trip_ordinary_nesting()
        => Eval("JSON.stringify(JSON.parse('['.repeat(200) + '{\"a\":[1]}' + ']'.repeat(200))).length;")
            .AsNumber.Should().Be(409);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-serializejsonobject", "25.5.4.5 SerializeJSONObject")]
    [SpecFact]
    public void Stringify_reads_each_proxy_property_descriptor_once()
        => Eval("var n = 0; var p = new Proxy({a:1,b:2}, { getOwnPropertyDescriptor: function(t,k){ n++; return Reflect.getOwnPropertyDescriptor(t,k); } });"
                + "JSON.stringify(p) + ' ' + n;")
            .AsString.Should().Be("{\"a\":1,\"b\":2} 2");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-json.parse", "25.5.2 JSON.parse")]
    [SpecFact]
    public void Parse_builds_real_arrays()
        => Eval("var a = JSON.parse('[1,[2]]'); Array.isArray(a) + ',' + Array.isArray(a[1]) + ',' + Object.prototype.toString.call(a);")
            .AsString.Should().Be("true,true,[object Array]");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-quotejsonstring", "25.5.4.3 QuoteJSONString")]
    [SpecFact]
    public void Stringify_leaves_del_and_c1_controls_unescaped()
        => Eval("JSON.stringify('\\u007f\\u0085').length;").AsNumber.Should().Be(4);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-json.rawjson", "25.5.3 JSON.rawJSON")]
    [SpecFact]
    public void RawJSON_accepts_primitive_JSON_text_and_rejects_the_rest()
    {
        Eval("var r = JSON.rawJSON('1e1000'); [Object.getPrototypeOf(r), Object.isFrozen(r), r.rawJSON].join();")
            .AsString.Should().Be(",true,1e1000");
        Eval("[JSON.rawJSON(12).rawJSON, JSON.rawJSON({ toString: function () { return 'true'; } }).rawJSON, JSON.rawJSON(null).rawJSON].join();")
            .AsString.Should().Be("12,true,null");
        Eval(@"
            var bad = ['', ' 1', '1 ', '\t1', '1\t', '\n1', '1\n', '\r1', '1\r', '{}', '[]', 'nul', '""a'];
            bad.map(function (t) { try { JSON.rawJSON(t); return 'ok'; } catch (e) { return e.name; } }).join();
        ").AsString.Should().Be(string.Join(',', Enumerable.Repeat("SyntaxError", 13)));
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-json.israwjson", "25.5.1 JSON.isRawJSON")]
    [SpecFact]
    public void IsRawJSON_is_true_only_for_rawJSON_results()
        => Eval("[JSON.isRawJSON(JSON.rawJSON('1')), JSON.isRawJSON({rawJSON: '1'}), JSON.isRawJSON(Object.freeze(Object.create(null))), JSON.isRawJSON('1')].join();")
            .AsString.Should().Be("true,false,false,false");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-serializejsonproperty", "25.5.4.2 SerializeJSONProperty")]
    [SpecFact]
    public void Stringify_emits_raw_JSON_text_verbatim()
        => Eval("JSON.stringify({big: JSON.rawJSON('12345678901234567890'), s: JSON.rawJSON('\"x\"')});")
            .AsString.Should().Be("{\"big\":12345678901234567890,\"s\":\"x\"}");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-internalizejsonproperty", "25.5.2.4 InternalizeJSONProperty")]
    [SpecFact]
    public void Reviver_context_has_source_only_for_unmodified_primitives()
        => Eval(@"
            var seen = [];
            JSON.parse('{""a"":1.0,""b"":[2e0,""x""],""c"":3}', function (k, v, ctx) {
                if (k === 'a') { this.c = 4; }
                seen.push(k + '=' + ctx.source);
                return v;
            });
            seen.join();
        ").AsString.Should().Be("a=1.0,0=2e0,1=\"x\",b=undefined,c=undefined,=undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-serializejsonobject", "25.5.4.5 SerializeJSONObject")]
    [SpecFact]
    [Timeout(5_000)]
    public void Stringify_indents_deep_nesting_in_linear_time()
        // Node 22 prints the same length. Copying each level's text into its
        // parent took 43 s for this input.
        => Eval(@"
            var o = {}, c = o;
            for (var i = 0; i < 2000; i++) { c.a = {}; c = c.a; }
            var s = JSON.stringify(o, null, 10);
            s.length + ',' + s.slice(0, 18) + ',' + s.slice(-13).trim();
        ").AsString.Should().Be("40018002,{\n          \"a\": {,}\n}");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
