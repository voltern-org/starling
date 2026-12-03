// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>
/// The V8 extensions <c>Error.captureStackTrace</c> and
/// <c>Error.stackTraceLimit</c>, which Node libraries call. test262 does not
/// cover them.
/// </summary>
[TestClass]
public class ErrorStackTraceTests
{
    [TestMethod]
    public void StackTraceLimit_is_a_writable_enumerable_number_ten()
    {
        Eval("""
            var d = Object.getOwnPropertyDescriptor(Error, 'stackTraceLimit');
            [d.value, d.writable, d.enumerable, d.configurable].join();
            """).AsString.Should().Be("10,true,true,true");
    }

    [TestMethod]
    public void CaptureStackTrace_defines_a_non_enumerable_stack_with_the_header()
    {
        Eval("""
            var o = { name: 'MyErr', message: 'boom' };
            Error.captureStackTrace(o);
            var d = Object.getOwnPropertyDescriptor(o, 'stack');
            [typeof d.value, d.enumerable, d.value.split('\n')[0]].join('|');
            """).AsString.Should().Be("string|false|MyErr: boom");
    }

    [TestMethod]
    public void CaptureStackTrace_lists_the_calling_functions()
    {
        var stack = Eval("""
            function inner() { var o = {}; Error.captureStackTrace(o); return o.stack; }
            function outer() { return inner(); }
            outer();
            """).AsString;
        stack.Should().Contain("at inner (").And.Contain("at outer (");
        stack.IndexOf("at inner", StringComparison.Ordinal).Should()
            .BeLessThan(stack.IndexOf("at outer", StringComparison.Ordinal));
    }

    [TestMethod]
    public void CaptureStackTrace_omits_frames_up_to_and_including_constructorOpt()
    {
        var stack = Eval("""
            function MyError() { Error.captureStackTrace(this, MyError); }
            function caller() { return new MyError().stack; }
            caller();
            """).AsString;
        stack.Should().NotContain("at MyError").And.Contain("at caller (");
    }

    [TestMethod]
    public void CaptureStackTrace_honors_stackTraceLimit()
    {
        Eval("""
            function a() { var o = {}; Error.captureStackTrace(o); return o.stack; }
            function b() { return a(); }
            function c() { return b(); }
            Error.stackTraceLimit = 1;
            var one = c().split('\n').length;
            Error.stackTraceLimit = 0;
            var none = c().split('\n').length;
            one + ',' + none;
            """).AsString.Should().Be("2,1");
    }

    [TestMethod]
    public void CaptureStackTrace_rejects_a_primitive_target()
    {
        Eval("""
            try { Error.captureStackTrace(1); 'no throw'; } catch (e) { String(e instanceof TypeError); }
            """).AsString.Should().Be("true");
    }

    [TestMethod]
    [Spec("proposal-error-capturestacktrace", "https://tc39.es/proposal-error-capturestacktrace/#sec-error.capturestacktrace", "20.5.2.1 Error.captureStackTrace")]
    public void CaptureStackTrace_throws_when_the_target_refuses_stack()
    {
        Eval("""
            function kind(o) { try { Error.captureStackTrace(o); return 'none'; } catch (e) { return e.constructor.name; } }
            var proxy = new Proxy({}, { defineProperty() { return false; } });
            [kind(Object.freeze({})), kind(Object.preventExtensions({})), kind(proxy)].join();
            """).AsString.Should().Be("TypeError,TypeError,TypeError");
    }

    [TestMethod]
    [Spec("proposal-error-capturestacktrace", "https://tc39.es/proposal-error-capturestacktrace/#sec-error.capturestacktrace", "20.5.2.1 Error.captureStackTrace")]
    public void CaptureStackTrace_with_a_non_callable_limit_lists_every_frame()
    {
        Eval("""
            function f() { var o = {}; Error.captureStackTrace(o, {}); return o.stack; }
            f().indexOf('at f (') > 0;
            """).Should().Be(JsValue.True);
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
