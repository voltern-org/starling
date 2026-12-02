// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Tests;

/// <summary>
/// Source text nested far deeper than the native stack can follow. The parser
/// and the compiler passes recurse over the syntax tree, so such input must end
/// in a <see cref="JsParseException"/> (a SyntaxError to script) and never in a
/// stack overflow, which would stop the host process.
/// </summary>
/// <remarks>
/// The cases run on a thread with a small stack. The limit depends on the stack
/// that is left, so a small stack reaches it at a low depth and keeps the
/// unwind short. Each shape runs at several depths because a pass can first run
/// out of stack at a depth that the parser still accepts.
/// </remarks>
[TestClass]
public class DeepNestingTests
{
    private const int SmallStackBytes = 512 * 1024;
    private static readonly int[] Depths = [64, 1_024, 16_384];

    // Each row is head + open×depth + core + close×depth + tail.
    [TestMethod]
    [DataRow("parentheses", "", "(", "1", ")", "")]
    [DataRow("array literals", "", "[", "", "]", "")]
    [DataRow("object literals", "", "({a:", "1", "})", "")]
    [DataRow("computed keys", "", "({[", "1", "]:1})", "")]
    [DataRow("getter bodies", "", "({get a(){return ", "1", "}})", "")]
    [DataRow("spread elements", "", "[...", "a", "]", "")]
    [DataRow("template literals", "", "`${", "1", "}`", "")]
    [DataRow("unary operators", "", "!", "1", "", "")]
    [DataRow("typeof operators", "", "typeof ", "1", "", "")]
    [DataRow("new operators", "", "new ", "f", "", "")]
    [DataRow("binary chain", "", "", "1", "+1", "")]
    [DataRow("logical chain", "", "", "a", "||a", "")]
    [DataRow("coalesce chain", "", "", "a", "??a", "")]
    [DataRow("exponent chain", "", "2**", "2", "", "")]
    [DataRow("conditional chain", "", "a?b:", "c", "", "")]
    [DataRow("assignment chain", "", "a=", "1", "", "")]
    [DataRow("comma chain", "", "", "1", ",1", "")]
    [DataRow("member chain", "", "", "a", ".b", "")]
    [DataRow("computed member chain", "", "", "a", "[0]", "")]
    [DataRow("optional chain", "", "", "a", "?.b", "")]
    [DataRow("call chain", "", "", "f", "()", "")]
    [DataRow("optional call chain", "", "", "f", "?.()", "")]
    [DataRow("tagged template chain", "", "", "f", "``", "")]
    [DataRow("nested calls", "", "f(", "", ")", "")]
    [DataRow("dynamic imports", "", "import(", "'a'", ")", "")]
    [DataRow("arrow functions", "", "()=>", "1", "", "")]
    [DataRow("arrow default parameters", "", "(a=", "1", ")=>1", "")]
    [DataRow("function expressions", "", "(function(){return ", "1", "})", "")]
    [DataRow("function declarations", "", "function f(){", "", "}", "")]
    [DataRow("outer name read through arrows", "", "()=>", "x", "", "")]
    [DataRow("outer name read through functions", "", "(function(){return ", "x", "})", "")]
    [DataRow("outer name written through functions", "let x;", "(function(){", "x=1", "})", "")]
    [DataRow("class methods", "", "(class{m(){", "", "}})", "")]
    [DataRow("class fields", "", "(class{a=", "1", "})", "")]
    [DataRow("class static blocks", "", "(class{static{", "", "}})", "")]
    [DataRow("class heritage", "", "(class extends ", "Object", "{})", "")]
    [DataRow("blocks", "", "{", "", "}", "")]
    [DataRow("if statements", "", "if(a)", ";", "", "")]
    [DataRow("else-if chain", "", "", "if(a);", "else if(a);", "")]
    [DataRow("while statements", "", "while(a)", ";", "", "")]
    [DataRow("do-while statements", "", "do ", ";", "while(a)", "")]
    [DataRow("for statements", "", "for(;;)", ";", "", "")]
    [DataRow("for-of statements", "", "for(var x of a)", ";", "", "")]
    [DataRow("try statements", "", "try{", "", "}catch(e){}", "")]
    [DataRow("switch statements", "", "switch(a){default:", "", "}", "")]
    [DataRow("array binding pattern", "var ", "[", "a", "]", "=x")]
    [DataRow("object binding pattern", "var ", "{a:", "b", "}", "=x")]
    [DataRow("binding pattern defaults", "var ", "[a=", "1", "]", "=x")]
    [DataRow("array assignment pattern", "", "[", "a", "]", "=x")]
    [DataRow("object assignment pattern", "(", "{a:", "b", "}", "=x)")]
    [DataRow("parameter pattern", "function f(", "[", "a", "]", "){}")]
    [DataRow("arrow parameter pattern", "(", "[", "a", "]", ")=>1")]
    [DataRow("await operators", "async function f(){", "await ", "1", "", "}")]
    [DataRow("yield operators", "function* g(){", "yield ", "1", "", "}")]
    public void Deep_source_compiles_or_is_rejected(string shape, string head, string open, string core, string close, string tail)
        => OnSmallStack(() =>
        {
            foreach (var depth in Depths)
            {
                var source = head + Repeat(open, depth) + core + Repeat(close, depth) + tail;
                var what = $"{shape} at depth {depth}";

                CompilesOrIsRejected(what + " as a script", () => JsCompiler.Compile(new JsParser(source).ParseProgram()));
                CompilesOrIsRejected(what + " as eval code", () => JsCompiler.CompileForEval(new JsParser(source).ParseProgram()));
                CompilesOrIsRejected(what + " as a module", () => JsCompiler.CompileModule(new JsParser(source).ParseModule()));
            }
        });

    [TestMethod]
    public void Deep_source_in_eval_is_a_SyntaxError_that_script_can_catch()
        => OnSmallStack(() => Eval("""
            var result;
            try { eval("(".repeat(100000) + "1" + ")".repeat(100000)); result = "evaluated"; }
            catch (e) { result = e.name; }
            result;
            """).AsString.Should().Be("SyntaxError"));

    [TestMethod]
    public void Deep_source_in_the_Function_constructor_is_a_SyntaxError_that_script_can_catch()
        => OnSmallStack(() => Eval("""
            var result;
            try { new Function("return " + "[".repeat(100000) + "]".repeat(100000)); result = "compiled"; }
            catch (e) { result = e.name; }
            result;
            """).AsString.Should().Be("SyntaxError"));

    [TestMethod]
    public void Ordinary_nesting_still_evaluates()
        => Eval(new string('(', 32) + "[[[{a:[1,[2,[3]]]}]]][0][0][0].a[1][1][0]" + new string(')', 32) + " + 1+1+1+1+1+1+1;")
            .AsNumber.Should().Be(10);

    // A source either compiles or fails with the parser's own exception type.
    // Any other exception fails the test, and a stack overflow stops the run.
    private static void CompilesOrIsRejected(string what, Action compile)
    {
        try
        {
            compile();
        }
        catch (JsParseException)
        {
        }
        catch (Exception ex)
        {
            Assert.Fail($"{what}: expected success or a JsParseException, got {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void OnSmallStack(Action body)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }, SmallStackBytes);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static string Repeat(string part, int count) => string.Concat(Enumerable.Repeat(part, count));

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
