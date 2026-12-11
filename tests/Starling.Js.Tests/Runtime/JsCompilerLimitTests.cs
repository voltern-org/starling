// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// Bytecode addresses a function's constant pool, locals and call arguments
/// with fixed-width operands. Large generated code, such as a lookup table in
/// an array literal, must not use those up without need. Code that is still
/// over a limit must fail with a <see cref="JsParseException"/>, which script
/// sees as a SyntaxError, and not with a .NET exception that script cannot
/// catch.
/// </summary>
[TestClass]
public class JsCompilerLimitTests
{
    // More than the 65,536 entries a 16-bit constant index can address.
    private const int OverU16 = 70_000;

    // ---- Equal number literals share one constant ---------------------------

    [TestMethod]
    public void Comma_expression_with_many_equal_number_literals_evaluates()
        => Eval(Repeat("1,", 100_000) + "7;").AsNumber.Should().Be(7);

    [TestMethod]
    public void Function_body_with_many_equal_number_literals_evaluates()
        => Eval("function f(){var x=0;" + Repeat("x+=3;", OverU16) + "return x}f();")
            .AsNumber.Should().Be(3 * OverU16);

    [TestMethod]
    public void Literals_past_the_16_bit_constant_index_keep_their_values()
    {
        // Distinct literals past 65,536, then names and literals that first
        // appear after them, which still take 16-bit constant indices.
        var source = new StringBuilder("function f() { var s = [");
        for (var i = 0; i < OverU16; i++)
        {
            source.Append("'s").Append(i).Append("',");
        }

        source.Append("], n = [");
        for (var i = 0; i < OverU16; i++)
        {
            source.Append(i).Append(".5,");
        }

        source.Append("]; var tail = { fresh: 'late', other: 123456.25, big: 7n }; ");
        source.Append("return [s.length, s[0], s[69999], s[69999] === 's' + 69999, n[69999], tail.fresh, tail.other, tail.big, n[1] + 0.5].join(); } f();");

        Eval(source.ToString()).AsString.Should().Be("70000,s0,s69999,true,69999.5,late,123456.25,7,2");
    }

    [TestMethod]
    public void Number_literals_keep_their_own_values()
        => Eval("[1, 1.0, 0x1, 1.5, 2.5, 1.5, 1e3, 1000, 0.1, -1, 1/-0 < 0, 1/0 > 0].join();")
            .AsString.Should().Be("1,1,1,1.5,2.5,1.5,1000,1000,0.1,-1,true,true");

    // ---- Array literals do not spend a constant per element -----------------

    [TestMethod]
    public void Array_literal_with_200000_elements_evaluates()
    {
        const int count = 200_000;
        var source = new StringBuilder("var a=[");
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            var value = 1 + (i * 37 % 255);
            sum += value;
            source.Append(value).Append(',');
        }

        source.Append("];var s=0;for(var i=0;i<a.length;i++)s+=a[i];[a.length,a[0],a[" + (count - 1) + "],s].join();");

        Eval(source.ToString()).AsString.Should().Be($"{count},1,{1 + ((count - 1) * 37 % 255)},{sum}");
    }

    [TestMethod]
    public void Array_literal_of_many_zeros_evaluates()
        => Eval("var a=[" + Repeat("0,", OverU16) + "];[a.length,a[0],a[" + (OverU16 - 1) + "]].join();")
            .AsString.Should().Be($"{OverU16},0,0");

    [TestMethod]
    public void Array_literal_with_many_single_holes_evaluates()
        => Eval("var a=[" + Repeat("1,,", OverU16) + "];[a.length,0 in a,1 in a," + (2 * OverU16 - 1) + " in a].join();")
            .AsString.Should().Be($"{2 * OverU16},true,false,false");

    // [length, then "index in array" for each index]
    [TestMethod]
    [DataRow("[1,2,3]", "3,true,true,true")]
    [DataRow("[1,,3]", "3,true,false,true")]
    [DataRow("[,]", "1,false")]
    [DataRow("[,,]", "2,false,false")]
    [DataRow("[1,,]", "2,true,false")]
    [DataRow("[,,5]", "3,false,false,true")]
    [DataRow("[1,...[2],3]", "3,true,true,true")]
    [DataRow("[...[1,2],3]", "3,true,true,true")]
    [DataRow("[...[1],,2]", "3,true,false,true")]
    [DataRow("[...[1,2],3,,]", "4,true,true,true,false")]
    [DataRow("[...[],,]", "1,false")]
    [DataRow("[,...[1]]", "2,false,true")]
    [DataRow("[1,,...[2],3]", "4,true,false,true,true")]
    public void Array_literal_elements_and_holes_land_at_their_index(string literal, string expected)
        => Eval("var a=" + literal + ";var r=[a.length];for(var i=0;i<a.length;i++)r.push(i in a);r.join();")
            .AsString.Should().Be(expected);

    [TestMethod]
    public void Array_literal_values_are_read_back_in_order()
        => Eval("[1,,'b',...[3,4],,5].map(function(v){return v}).join();")
            .AsString.Should().Be("1,,b,3,4,,5");

    // An array literal and an argument list create their elements. They do not
    // assign them, so an inherited setter for an index must not run.
    [TestMethod]
    public void Array_literal_and_spread_call_arguments_do_not_run_inherited_index_setters()
        => Eval("""
            var hits = 0;
            for (var i = 0; i < 3; i++) {
                Object.defineProperty(Array.prototype, String(i), { set: function () { hits++; }, configurable: true });
            }
            function f() { return arguments.length + ":" + arguments[0] + ":" + arguments[1] + ":" + arguments[2]; }
            var a = [5, ...[6], 7];
            var b = f(1, ...[2], 3);
            var c = f(...[], 4, 5, 6);
            var d = new f(1, 2, ...[3]);
            for (var i = 0; i < 3; i++) { delete Array.prototype[i]; }
            [hits, a[0], a[1], a[2], b, c].join();
            """).AsString.Should().Be("0,5,6,7,3:1:2:3,3:4:5:6");

    // ---- Code over a limit is a SyntaxError ---------------------------------

    [TestMethod]
    [DataRow("distinct property names", "var o={};", "o.p{0}=1;", "")]
    [DataRow("local variables", "function f(){", "var v{0};", "}")]
    [DataRow("regular expression literals", "", "/a/;", "")]
    public void Function_over_a_16_bit_operand_limit_is_rejected(string what, string head, string item, string tail)
    {
        var source = new StringBuilder(head);
        for (var i = 0; i < OverU16; i++)
        {
            source.Append(item.Replace("{0}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        source.Append(tail);

        var compile = () => JsCompiler.CompileForEval(new JsParser(source.ToString()).ParseProgram());

        compile.Should().Throw<JsParseException>($"{OverU16} {what} do not fit a 16-bit operand")
            .Which.Position.Line.Should().Be(1, "the error names the source that crossed the limit");
    }

    // ---- Calls with more arguments than the 8-bit count of a call opcode -----

    // The callee reports "count:matches", where matches is the number of
    // arguments that hold their own 1-based position. A dropped, repeated or
    // reordered argument changes it.
    private const string CallPrelude = """
        function check(a, from) {
            var m = 0;
            for (var k = from; k < a.length; k++) { if (a[k] === k - from + 1) { m++; } }
            return (a.length - from) + ":" + m;
        }
        function f() { return check(arguments, 0); }
        var o = { tag: "o", f: function () { return this.tag + ":" + check(arguments, 0); } };
        function C() { this.r = check(arguments, 0); }
        class B { m() { return this.tag + ":" + check(arguments, 0); } }

        """;

    // 255 is the last count the call opcodes hold. 2000 is more values than
    // the evaluation stack of one frame holds.
    private static readonly int[] ArgumentCounts = [255, 256, 300, 2000];

    // ARGS is replaced with "1,2,…,N" and N with the count.
    [TestMethod]
    [DataRow("f(ARGS)", "N:N")]
    [DataRow("f?.(ARGS)", "N:N")]
    [DataRow("(0, f)(ARGS)", "N:N")]
    [DataRow("f(...[1, 2], ARGS_FROM_3)", "N:N")]
    [DataRow("o.f(ARGS)", "o:N:N")]
    [DataRow("o['f'](ARGS)", "o:N:N")]
    [DataRow("o?.f(ARGS)", "o:N:N")]
    [DataRow("o.f?.(ARGS)", "o:N:N")]
    [DataRow("(function () { with (o) { return f(ARGS); } })()", "o:N:N")]
    [DataRow("new C(ARGS).r", "N:N")]
    [DataRow("new (class extends B { tag = 'sub'; m() { return 'own'; } go() { return super.m(ARGS); } })().go()", "sub:N:N")]
    [DataRow("new (class { tag = 'p'; #m() { return this.tag + ':' + check(arguments, 0); } go() { return this.#m(ARGS); } })().go()", "p:N:N")]
    [DataRow("String((0, eval)('1 + 1', ARGS))", "2")]
    public void Call_passes_every_argument_at_any_count(string expression, string expected)
    {
        foreach (var count in ArgumentCounts)
        {
            var n = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var source = CallPrelude + expression
                .Replace("ARGS_FROM_3", string.Join(",", Enumerable.Range(3, count - 2)))
                .Replace("ARGS", string.Join(",", Enumerable.Range(1, count))) + ";";

            Eval(source).AsString.Should().Be(expected.Replace("N", n), $"{expression} with {count} arguments");
        }
    }

    [TestMethod]
    public void Tagged_template_passes_every_substitution_at_any_count()
    {
        foreach (var count in ArgumentCounts)
        {
            var template = string.Concat(Enumerable.Range(1, count).Select(i => "${" + i + "}"));
            var source = CallPrelude
                + "function tag(strings) { return strings.length + ':' + strings.raw.length + ':' + check(arguments, 1); }"
                + "var t = { tag: 't', m: function (strings) { return this.tag + ':' + check(arguments, 1); } };"
                + "tag`" + template + "` + '|' + t.m`" + template + "`;";

            Eval(source).AsString.Should().Be($"{count + 1}:{count + 1}:{count}:{count}|t:{count}:{count}",
                $"a tagged template with {count} substitutions");
        }
    }

    [TestMethod]
    public void Many_arguments_are_evaluated_once_from_left_to_right_after_the_callee()
        => Eval(CallPrelude + """
            var i = 0;
            function pick() { i = 1; return f; }
            pick()(
            """ + Repeat("i++,", 299) + "i++) + '|' + i;")
            .AsString.Should().Be("300:300|301");

    [TestMethod]
    public void A_nullish_optional_call_does_not_evaluate_its_many_arguments()
        => Eval("""
            var i = 0, none = null, obj = {};
            var a = none?.f(
            """ + Repeat("i++,", 299) + "i++); var b = obj.f?.(" + Repeat("i++,", 299) + "i++);"
              + "var c = none?.(" + Repeat("i++,", 299) + "i++); [a, b, c, i].join();")
            .AsString.Should().Be(",,,0");

    [TestMethod]
    public void A_call_of_a_non_function_with_many_arguments_is_a_TypeError()
        => Eval("var x = 1, r; try { x(" + Repeat("1,", 299) + "1); r = 'called'; } catch (e) { r = e.name; } r;")
            .AsString.Should().Be("TypeError");

    // §19.2.1.1 — extra arguments do not stop a direct eval reading its caller's scope.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [TestMethod]
    public void Direct_eval_with_more_than_255_arguments_reads_the_caller_scope()
        => Eval("(function(){ var x = 'local'; return eval('x'," + Repeat("1,", 299) + "1); })();")
            .AsString.Should().Be("local");

    [TestMethod]
    public void Code_over_a_limit_is_a_SyntaxError_that_script_can_catch()
        => Eval("""
            function f() {}
            function attempt(source) {
                try { eval(source); return "evaluated"; }
                catch (e) { return e.name; }
            }
            [attempt("/a/;".repeat(70000)), attempt("eval('1'," + "1,".repeat(299) + "1)"), attempt("f(" + "1,".repeat(299) + "1)")].join();
            """).AsString.Should().Be("SyntaxError,evaluated,evaluated");

    private static string Repeat(string part, int count) => string.Concat(Enumerable.Repeat(part, count));

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
