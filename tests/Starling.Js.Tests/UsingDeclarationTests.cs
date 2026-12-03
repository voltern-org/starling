// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>Every exit from a <c>using</c> scope disposes its resources
/// before control leaves the scope.</summary>
[TestClass]
public class UsingDeclarationTests
{
    private const string Prelude = """
        var log = [];
        function res(name) { return { [Symbol.dispose]() { log.push('dispose ' + name); } }; }
        """;

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Return_disposes_before_the_caller_resumes()
        => Eval(Prelude + """
            function f() { using a = res('a'); using b = res('b'); log.push('body'); return 'r'; }
            log.push(f());
            log.join();
            """).AsString.Should().Be("body,dispose b,dispose a,r");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Break_and_continue_dispose_each_iteration()
        => Eval(Prelude + """
            for (const i of [1, 2, 3]) {
                using r = res(i);
                if (i === 1) { continue; }
                if (i === 2) { break; }
            }
            for (using r of [res('x'), res('y')]) { break; }
            log.join();
            """).AsString.Should().Be("dispose 1,dispose 2,dispose x");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Generator_return_disposes_a_suspended_scope()
        => Eval(Prelude + """
            function* g() { using a = res('a'); yield 1; log.push('not reached'); }
            const it = g();
            it.next();
            log.push(String(it.return(5).value));
            log.join();
            """).AsString.Should().Be("dispose a,5");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-let-and-const-declarations", "14.3.1 Let, Const, Using, and Await Using Declarations")]
    [SpecFact]
    public void Lexical_declarations_after_using_stay_visible_to_earlier_closures()
        => Eval(Prelude + """
            function f() {
                const read = () => later;
                using a = res('a');
                let later = 'seen';
                return read() + ' ' + hoisted();
                function hoisted() { return 'hoisted'; }
            }
            f();
            """).AsString.Should().Be("seen hoisted");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-with-statement", "14.11 The with Statement")]
    [SpecFact]
    public void A_with_object_can_not_replace_or_observe_the_dispose_operations()
        => Eval(Prelude + """
            var seen = [];
            var env = new Proxy({}, { has(t, k) { if (typeof k === 'string' && k[0] === '%') { seen.push(k); } return false; } });
            with (env) { { using r = res('w'); } }
            with ({ '%UsingDispose'() {}, '%UsingAdd'() {} }) { { using r = res('v'); } }
            log.join() + '|' + seen.join();
            """).AsString.Should().Be("dispose w,dispose v|");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-module-semantics", "16.2 Modules")]
    [SpecFact]
    public void Module_level_using_keeps_exports_and_disposes_at_the_end()
    {
        var runtime = new JsRuntime();
        var host = new MapHost(new Dictionary<string, string>
        {
            ["main.js"] = """
                import { value, read, order } from './dep.js';
                globalThis.out = value + ' ' + read() + ' ' + order.join();
                """,
            ["dep.js"] = """
                export const order = [];
                using r = { [Symbol.dispose]() { order.push('disposed'); } };
                export const value = 'v';
                export function read() { return value; }
                order.push('body');
                """,
        });
        var loader = new ModuleLoader(runtime, host);

        runtime.WithActiveVm(() => loader.LoadAndEvaluate("main.js"));
        runtime.DrainMicrotasks();

        runtime.GetGlobal("out").AsString.Should().Be("v v body,disposed");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-definitions-static-semantics-early-errors", "15.2.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void A_using_binding_can_not_redeclare_a_parameter()
    {
        ParseThrows("function f(x) { using x = null; }");
        ParseThrows("function f(x) { using r = null; let x; }");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-continue-statement", "14.8 The continue Statement")]
    [SpecFact]
    public void A_labelled_continue_reaches_a_for_loop_with_a_using_head()
        => Eval(Prelude + """
            var n = 0;
            outer: for (using r = res('head'); n < 3; n++) { if (n < 2) { continue outer; } log.push('n' + n); }
            log.join();
            """).AsString.Should().Be("n2,dispose head");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-continue-statement", "14.8 The continue Statement")]
    [SpecFact]
    public void Each_label_of_a_for_loop_reaches_the_loop()
    {
        Eval(Prelude + """
            var n = 0;
            a: b: for (using r = res('head'); n < 3; n++) { if (n === 0) { continue a; } if (n === 1) { continue b; } log.push('n' + n); }
            log.join();
            """).AsString.Should().Be("n2,dispose head");
        Eval("""
            var s = '';
            a: b: c: for (let i = 0; i < 4; i++) { if (i === 0) { continue a; } if (i === 3) { break a; } s += i; }
            s;
            """).AsString.Should().Be("12");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-class-definitions-static-semantics-early-errors", "15.7.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void Await_using_is_an_error_in_a_class_static_block()
        => ParseThrows("async function f() { class C { static { await using x = null; } } }");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Await_using_resumes_after_one_job_per_await()
    {
        // A null resource needs one Await, and an async method's result needs
        // one Await. A scope whose await using was never reached needs none.
        var result = EvalAsync("""
            var ticks = 0, at = [];
            function tick(n) { if (n > 0) { Promise.resolve().then(() => { ticks++; tick(n - 1); }); } }
            async function nullResource() { { await using x = null; } at.push('null:' + ticks); }
            async function asyncMethod() { { await using x = { async [Symbol.asyncDispose]() {} }; } at.push('method:' + ticks); }
            async function syncOnly() { b: { using x = { [Symbol.dispose]() {} }; break b; await using y = null; } at.push('sync:' + ticks); }
            tick(10); nullResource(); asyncMethod(); syncOnly();
            """, "at.join()");

        result.Should().Be("sync:0,null:1,method:1");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-definitions-static-semantics-early-errors", "15.2.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void A_user_finally_that_starts_with_a_using_loop_is_not_a_using_scope()
    {
        var parse = () => new JsParser("function f(x) { try { let x; } finally { for (;;) { using y = null; break; } } }").ParseProgram();
        parse.Should().NotThrow();
        var catchParam = () => new JsParser("try {} catch (e) { try { let e; } finally { for (;;) { using y = null; break; } } }").ParseProgram();
        catchParam.Should().NotThrow();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-try-statement-runtime-semantics-evaluation", "14.15.3 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void A_user_try_whose_finally_starts_with_a_using_loop_resets_the_completion_value()
        => Eval("1; try {} finally { for (;;) { using y = null; break; } }").IsUndefined.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-module-semantics", "16.2 Modules")]
    [SpecFact]
    public void A_module_that_ends_in_a_user_try_does_not_run_its_finally_after_an_earlier_throw()
        => RunModule("""
            globalThis.out = 'before';
            throw new Error('stop');
            try {} finally { for (;;) { using y = null; globalThis.out = 'finally ran'; break; } }
            """).Should().Be("before");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-continue-statement-static-semantics-early-errors", "14.8.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void A_user_label_on_a_block_is_not_moved_onto_an_inner_loop()
    {
        var compile = () => Eval("""
            outer: { const a = 1; let b = 2; try { for (;;) { continue outer; } } finally { for (;;) { using y = null; break; } } }
            """);
        compile.Should().Throw<JsParseException>();
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-module-semantics", "16.2 Modules")]
    [SpecFact]
    public void Top_level_await_using_in_a_module_awaits_disposal()
        => RunModule("""
            const order = [];
            globalThis.order = order;
            await using r = { async [Symbol.asyncDispose]() { await null; order.push('disposed'); } };
            order.push('body');
            """, "order.join()").Should().Be("body,disposed");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    [SpecFact]
    public void Direct_eval_inside_a_using_scope_sees_and_declares_bindings()
        => Eval(Prelude + """
            function f() {
                using r = res('r');
                let x = 1;
                eval('var y = x + 1');
                return y;
            }
            log.push(f());
            log.join();
            """).AsString.Should().Be("dispose r,2");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-continue-statement", "14.8 The continue Statement")]
    [SpecFact]
    public void Labelled_break_and_continue_leave_a_for_of_using_head()
        => Eval(Prelude + """
            outer: for (const i of [1, 2]) {
                inner: for (using r of [res(i + 'a'), res(i + 'b')]) {
                    if (i === 1) { continue outer; }
                    break inner;
                }
            }
            log.join();
            """).AsString.Should().Be("dispose 1a,dispose 2a");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-continue-statement", "14.8 The continue Statement")]
    [SpecFact]
    public void Labelled_break_and_continue_leave_a_for_await_using_head()
        => EvalAsync(Prelude + """
            async function f() {
                outer: for (const i of [1, 2]) {
                    inner: for await (await using r of [res(i + 'a'), res(i + 'b')]) {
                        if (i === 1) { continue outer; }
                        break inner;
                    }
                }
            }
            f();
            """, "log.join()").Should().Be("dispose 1a,dispose 2a");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-let-and-const-declarations-static-semantics-early-errors", "14.3.1.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void A_using_declaration_needs_an_initializer_and_a_block()
    {
        ParseThrows("{ using x; }");
        ParseThrows("switch (0) { case 0: using x = null; }");
        ParseThrows("using x = null;");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Function_declarations_in_a_using_scope_keep_function_body_rules()
        => Eval("""
            function strict() { 'use strict'; using r = null; function a() { return 1; } function a() { return 2; } return a(); }
            function param(g) { using r = null; return typeof g; function g() {} }
            strict() + ' ' + param(5);
            """).AsString.Should().Be("2 function");

    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer)
            => modules.ContainsKey(specifier.TrimStart('.', '/')) ? specifier.TrimStart('.', '/') : null;

        public string? FetchSource(string resolvedUrl) => modules.GetValueOrDefault(resolvedUrl);
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Resources_are_disposed_in_reverse_order_of_their_bindings()
        => Eval(Prelude + """
            {
                using a = res('a'), b = res('b');
                using c = res('c');
                log.push('body');
            }
            log.join();
            """).AsString.Should().Be("body,dispose c,dispose b,dispose a");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void Dispose_errors_chain_as_SuppressedError_over_the_body_error()
        => Eval("""
            let out;
            try {
                using a = { [Symbol.dispose]() { throw 'a'; } };
                using b = { [Symbol.dispose]() { throw 'b'; } };
                throw 'body';
            } catch (e) {
                out = [e instanceof SuppressedError, e.error, e.suppressed instanceof SuppressedError,
                    e.suppressed.error, e.suppressed.suppressed].join();
            }
            out;
            """).AsString.Should().Be("true,a,true,b,body");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources")]
    [SpecFact]
    public void A_single_dispose_error_is_thrown_as_is()
        => Eval("""
            let out;
            try { using a = { [Symbol.dispose]() { throw new RangeError('x'); } }; }
            catch (e) { out = e.constructor.name + ' ' + e.message; }
            out;
            """).AsString.Should().Be("RangeError x");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-adddisposableresource", "AddDisposableResource")]
    [SpecFact]
    public void Null_and_undefined_are_skipped_and_other_values_need_a_dispose_method()
        => Eval(Prelude + """
            { using a = null, b = undefined, c = res('c'); }
            const errors = [];
            for (const v of [1, {}, { [Symbol.dispose]: 1 }]) {
                try { using x = v; } catch (e) { errors.push(e.constructor.name); }
            }
            log.join() + '|' + errors.join();
            """).AsString.Should().Be("dispose c|TypeError,TypeError,TypeError");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-for-in-and-for-of-statements", "14.7.5 The for-in, for-of, and for-await-of Statements")]
    [SpecFact]
    public void A_for_head_disposes_once_after_the_loop_and_a_for_of_head_each_iteration()
        => Eval(Prelude + """
            var n = 0;
            for (using r = res('head'); n < 2; n++) { log.push('i' + n); }
            for (using r of [res('x'), res('y')]) { log.push('of'); }
            log.join();
            """).AsString.Should().Be("i0,i1,dispose head,of,dispose x,of,dispose y");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-for-in-and-for-of-statements", "14.7.5 The for-in, for-of, and for-await-of Statements")]
    [SpecFact]
    public void A_for_of_using_binding_is_constant()
        => Eval("""
            let out;
            try { for (using x of [null]) { x = null; } } catch (e) { out = e.constructor.name; }
            out;
            """).AsString.Should().Be("TypeError");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-adddisposableresource", "AddDisposableResource")]
    [SpecFact]
    public void Await_using_prefers_async_dispose_and_falls_back_to_dispose()
        => EvalAsync("""
            var log = [];
            async function f() {
                {
                    await using a = { [Symbol.dispose]() { log.push('sync a'); } };
                    await using b = { async [Symbol.asyncDispose]() { log.push('async b'); }, [Symbol.dispose]() { log.push('not b'); } };
                }
                try {
                    await using c = { [Symbol.dispose]() { throw 'c'; } };
                } catch (e) { log.push('caught ' + e); }
                for await (await using d of [{ [Symbol.dispose]() { log.push('sync d'); } }]) { log.push('of'); }
            }
            f();
            """, "log.join()").Should().Be("async b,sync a,caught c,of,sync d");

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-let-and-const-declarations-static-semantics-early-errors", "14.3.1.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void Using_declarations_reject_patterns_and_single_statement_positions()
    {
        ParseThrows("{ using { a } = null; }");
        ParseThrows("if (true) using x = null;");
        ParseThrows("label: using x = null;");
        ParseThrows("for (using x in {}) {}");
        ParseThrows("{ using x = null; var x; }");
        ParseThrows("{ using x = null; let x; }");
        ParseThrows("async function f() { switch (0) { default: await using x = null; } }");
        ParseThrows("{ using let = null; }");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-let-and-const-declarations-static-semantics-early-errors", "14.3.1.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void Using_stays_an_identifier_where_no_declaration_can_start()
        => Eval("""
            var using = [10, 20], x = 1, of = [[7]], out = [];
            { using[x] = 30; out.push(using.join('-')); }
            for (using of of [0]) { out.push(using); }
            out.join();
            """).AsString.Should().Be("10-30,7");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }

    private static string EvalAsync(string src, string result)
    {
        var runtime = new JsRuntime();
        var vm = new JsVm(runtime);
        vm.Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram()));
        runtime.DrainMicrotasks();
        return vm.Run(JsCompiler.CompileForEval(new JsParser(result).ParseProgram())).AsString;
    }

    private static string RunModule(string source, string result = "out")
    {
        var runtime = new JsRuntime();
        var loader = new ModuleLoader(runtime, new MapHost(new Dictionary<string, string> { ["main.js"] = source }));
        try
        {
            runtime.WithActiveVm(() => loader.LoadAndEvaluate("main.js"));
        }
        catch (JsThrow)
        {
            // A module that throws still leaves the state it reached.
        }

        runtime.DrainMicrotasks();
        return new JsVm(runtime).Run(JsCompiler.CompileForEval(new JsParser(result).ParseProgram())).AsString;
    }

    private static void ParseThrows(string src)
    {
        var parse = () => new JsParser(src).ParseProgram();
        parse.Should().Throw<JsParseException>();
    }
}
