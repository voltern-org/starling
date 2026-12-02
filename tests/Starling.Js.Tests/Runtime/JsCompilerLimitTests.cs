// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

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
    [DataRow("distinct string literals", "var a=[", "'s{0}',", "];")]
    [DataRow("distinct number literals", "var a=[", "{0}.5,", "];")]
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

    // A call opcode holds its argument count in one byte.
    [TestMethod]
    [DataRow("f(ARGS);")]
    [DataRow("o.f(ARGS);")]
    [DataRow("new f(ARGS);")]
    [DataRow("f`TEMPLATE`;")]
    public void More_than_255_arguments_is_rejected(string source)
    {
        source = source
            .Replace("ARGS", Repeat("1,", 299) + "1")
            .Replace("TEMPLATE", Repeat("${1}", 300));

        var compile = () => JsCompiler.CompileForEval(new JsParser(source).ParseProgram());

        compile.Should().Throw<JsParseException>().Which.Position.Column.Should().Be(1, "the error names the call");
    }

    [TestMethod]
    public void Code_over_a_limit_is_a_SyntaxError_that_script_can_catch()
        => Eval("""
            function f() {}
            function attempt(source) {
                try { eval(source); return "evaluated"; }
                catch (e) { return e.name; }
            }
            var strings = [];
            for (var i = 0; i < 70000; i++) { strings.push("'s" + i + "'"); }
            [attempt("[" + strings.join() + "]"), attempt("f(" + "1,".repeat(299) + "1)")].join();
            """).AsString.Should().Be("SyntaxError,SyntaxError");

    private static string Repeat(string part, int count) => string.Concat(Enumerable.Repeat(part, count));

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
