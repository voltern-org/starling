// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// Regressions in for-in, <c>super</c> references inside arrows,
/// <c>delete super</c>, the <c>arguments</c> binding and await ticks, checked by running
/// scripts.
/// </summary>
[TestClass]
public class CallsAndSuperRegressionTests
{
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-forinofheadevaluation", "14.7.5.6 ForIn/OfHeadEvaluation")]
    [SpecFact]
    public void For_in_over_string_primitive_visits_index_keys()
        => Eval("""
            function keys(s) { var r = []; for (const k in s) { r.push(k); } return r.join(','); }
            keys('ab') + '|' + keys(5) + '|' + keys(true);
            """).AsString.Should().Be("0,1||");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-forinofheadevaluation", "14.7.5.6 ForIn/OfHeadEvaluation")]
    [SpecFact]
    public void For_in_over_primitive_skips_inherited_key_deleted_during_loop()
        => Eval("""
            String.prototype.extra1 = 1;
            String.prototype.extra2 = 2;
            var r = [];
            for (var k in 'a') { r.push(k); delete String.prototype.extra2; }
            delete String.prototype.extra1;
            r.join(',');
            """).AsString.Should().Be("0,extra1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_over_proxy_skips_deleted_key_without_calling_has_trap()
        => Eval("""
            var t = { a: 1, b: 2 };
            var hasCalls = 0;
            var p = new Proxy(t, { has(target, k) { hasCalls++; return k in target; } });
            var r = [];
            for (var k in p) { r.push(k); delete t.b; }
            r.join(',') + '|' + hasCalls;
            """).AsString.Should().Be("a|0");

    // Each constructor checks that super() bound `this` for the constructor, a later eval and an arrow.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    [SpecFact]
    [DataRow("eval('super()')")]
    [DataRow("(() => eval('super()'))()")]
    [DataRow("eval('(() => super())()')")]
    [DataRow("eval(\"eval('super()')\")")]
    public void Super_call_in_a_direct_eval_binds_the_constructor_this(string superCall)
        => Eval($$"""
            var r = [];
            class B { constructor() { this.made = true; } }
            new class extends B {
              constructor() {
                {{superCall}};
                r.push(this.made, eval('this') === this, (() => this)() === this);
              }
            }();
            r.join(',');
            """).AsString.Should().Be("true,true,true");

    // The constructor has returned an arrow; a later super() still binds its this.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    [SpecFact]
    [DataRow("return () => { eval('super()'); return () => this.x; }")]
    [DataRow("return eval('() => { super(); return () => this.x; }')")]
    [DataRow("return () => { super(); return () => this.x; }")]
    public void Super_call_after_the_constructor_returned_binds_its_this(string body)
        => JsValue.ToStringValue(Eval($$"""
            class B { constructor() { this.x = 7; } }
            class D extends B { constructor() { {{body}} } }
            new D()()();
            """)).Should().Be("7");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Super_method_call_in_arrow_uses_lexical_this()
        => Eval("""
            class S { m() { return this === undefined ? 'undefined' : this.name; } }
            class X extends S {
              constructor() { super(); this.name = 'X'; }
              direct() { return (() => super.m())(); }
              nested() { return (() => (() => super.m())())(); }
              computed() { var k = 'm'; return (() => super[k]())(); }
              mapped() { return [1].map(() => super.m())[0]; }
            }
            var x = new X();
            [x.direct(), x.nested(), x.computed(), x.mapped()].join(',');
            """).AsString.Should().Be("X,X,X,X");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Super_property_read_and_write_in_arrow_use_lexical_this_as_receiver()
        => Eval("""
            class S { get g() { return 'g:' + this.name; } set s(v) { this.sv = v + ':' + this.name; } }
            class X extends S {
              constructor() { super(); this.name = 'X'; }
              read() { return (() => super.g)(); }
              readComputed() { var k = 'g'; return (() => super[k])(); }
              write() { (() => { super.s = 1; })(); return this.sv; }
              writeComputed() { var k = 's'; (() => { super[k] = 2; })(); return this.sv; }
              writeData() { (() => { super.y = 3; })(); return Object.hasOwn(this, 'y') ? this.y : 'missing'; }
            }
            var x = new X();
            [x.read(), x.readComputed(), x.write(), x.writeComputed(), x.writeData()].join(',');
            """).AsString.Should().Be("g:X,g:X,1:X,2:X,3");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Super_in_arrow_created_before_super_call_sees_bound_this()
        => Eval("""
            class S { m() { return this.name; } }
            var out = [];
            class Y extends S {
              constructor() {
                var early = () => super.m();
                try { early(); out.push('no throw'); } catch (e) { out.push(e.constructor.name); }
                super();
                this.name = 'Y';
                out.push(early());
              }
            }
            new Y();
            var o = { __proto__: { m() { return this.n; } }, n: 'o', t() { return (() => super.m())(); } };
            out.push(o.t());
            out.join(',');
            """).AsString.Should().Be("ReferenceError,Y,o");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Super_in_arrows_in_static_methods_and_two_arrows_deep_uses_lexical_this()
        => Eval("""
            class S { static sm() { return 'static:' + this.tag; } get g() { return 'g:' + this.name; } set s(v) { this.sv = v + ':' + this.name; } }
            class X extends S {
              static tag = 'X';
              static callStatic() { return (() => super.sm())(); }
              constructor() { super(); this.name = 'X'; }
              deepRead() { return (() => (() => super.g)())(); }
              deepWrite() { (() => (() => { super.s = 1; })())(); return this.sv; }
            }
            [X.callStatic(), new X().deepRead(), new X().deepWrite()].join(',');
            """).AsString.Should().Be("static:X,g:X,1:X");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-makesuperpropertyreference", "13.3.7.3 MakeSuperPropertyReference")]
    [SpecFact]
    public void Super_property_in_arrow_before_super_call_throws_reference_error()
        => Eval("""
            class S { get g() { return 'g:' + this.name; } set s(v) { this.sv = v; } }
            var out = [];
            class Y extends S {
              constructor() {
                var read = () => super.g;
                var write = () => { super.s = 2; };
                try { read(); out.push('read ok'); } catch (e) { out.push('read ' + e.constructor.name); }
                try { write(); out.push('write ok'); } catch (e) { out.push('write ' + e.constructor.name); }
                super();
                this.name = 'Y';
                out.push(read());
              }
            }
            new Y();
            out.join(',');
            """).AsString.Should().Be("read ReferenceError,write ReferenceError,g:Y");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-delete-operator-runtime-semantics-evaluation", "13.5.1.2 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Delete_of_property_of_super_property_deletes_on_the_value()
        => Eval("""
            var base = { inner: { k: 1 } };
            var o = { __proto__: base, m() { return delete super.inner.k; } };
            o.m() + ',' + ('k' in base.inner);
            """).AsString.Should().Be("true,false");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Arguments_is_bound_when_only_an_await_operand_uses_it()
        => Eval("""
            var seen = 'unset';
            async function f() { await (seen = arguments[0]); }
            f('first');
            seen;
            """).AsString.Should().Be("first");

    [Spec("ecma262", "https://tc39.es/ecma262/#await", "27.7.5.3 Await")]
    [SpecFact]
    public void Await_of_native_promise_does_not_call_its_then()
        => EvalDrained("""
            var out = [];
            var p = Promise.resolve(1);
            p.then = function () { out.push('patched then'); return Promise.prototype.then.apply(this, arguments); };
            (async function () { out.push('got ' + await p); })();
            """).AsString.Should().Be("got 1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-asyncgeneratoryield", "27.6.3.8 AsyncGeneratorYield")]
    [SpecFact]
    public void Async_generator_settles_queued_next_calls_on_spec_ticks()
        => EvalDrained("""
            var out = [];
            async function* g() { yield 1; return 2; }
            var it = g();
            it.next().then(function () { out.push('next1'); });
            it.next().then(function () { out.push('next2'); });
            Promise.resolve().then(function () { out.push('a'); }).then(function () { out.push('b'); }).then(function () { out.push('c'); });
            """).AsString.Should().Be("a,next1,b,next2,c");

    [Spec("ecma262", "https://tc39.es/ecma262/#await", "27.7.5.3 Await")]
    [SpecFact]
    public void First_await_of_promise_with_throwing_constructor_throws_inside_the_function()
        => EvalDrained(BrokenPromise + """
            async function f() { try { await broken(); } catch (e) { out.push('caught ' + e.message); } return 'done'; }
            try { f().then(function (v) { out.push(v); }); } catch (e) { out.push('sync ' + e.message); }
            """).AsString.Should().Be("caught ctor,done");

    [Spec("ecma262", "https://tc39.es/ecma262/#await", "27.7.5.3 Await")]
    [SpecFact]
    public void Later_await_of_promise_with_throwing_constructor_settles_the_function()
        => EvalDrained(BrokenPromise + """
            async function f() { await 0; await broken(); }
            f().then(function () { out.push('fulfilled'); }, function (e) { out.push('rejected ' + e.message); });
            """).AsString.Should().Be("rejected ctor");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-asyncgeneratoryield", "27.6.3.8 AsyncGeneratorYield")]
    [SpecFact]
    public void Async_generator_return_with_throwing_constructor_throws_at_the_yield()
        => EvalDrained(BrokenPromise + """
            async function* g() { try { yield 1; } catch (e) { out.push('caught ' + e.message); yield 2; } }
            var it = g();
            it.next()
              .then(function () { return it.return(broken()); })
              .then(function (r) { out.push(r.value + ' ' + r.done); return it.next(); })
              .then(function (r) { out.push(r.value + ' ' + r.done); });
            """).AsString.Should().Be("caught ctor,2 false,undefined true");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createunmappedargumentsobject", "10.4.4.6 CreateUnmappedArgumentsObject")]
    [SpecFact]
    public void Sloppy_non_simple_arguments_callee_uses_the_realm_thrower()
        => Eval("""
            function f(a = 0) { return Object.getOwnPropertyDescriptor(arguments, 'callee').get; }
            function g() { 'use strict'; return Object.getOwnPropertyDescriptor(arguments, 'callee').get; }
            typeof f() + ',' + (f() === g());
            """).AsString.Should().Be("function,true");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-preparefortailcall", "15.10.3 PrepareForTailCall")]
    [SpecFact]
    public void Strict_tail_calls_do_not_grow_the_call_stack()
        => Eval("""
            function down(n) { 'use strict'; return n === 0 ? 'down' : down(n - 1); }
            var o = { m(n) { 'use strict'; return n === 0 ? 'm' : this.m(n - 1); } };
            var viaEval = function (n) { 'use strict'; return n === 0 ? 'eval' : eval(n - 1); };
            eval = viaEval;
            class Base { up(n) { return n === 0 ? 'super' : this.viaSuper(n - 1); } }
            class C extends Base {
              m(n) { return n === 0 ? 'cls' : this.m(n - 1); }
              static s(n) { return n === 0 ? 'static' : C.s(n - 1); }
              get g() { return this.m(100000); }
              viaSuper(n) { return super.up(...[n]); }
            }
            function spread(n) { 'use strict'; return n === 0 ? 'spread' : spread(...[n - 1]); }
            var many = new Function('n', "'use strict'; return n === 0 ? 'many' : many(n - 1, " + Array(300).fill(0).join(',') + ");");
            [down(100000), o.m(100000), viaEval(100000), new C().m(100000), C.s(100000), new C().g,
              new C().viaSuper(100000), spread(100000), many(20000)].join(',');
            """).AsString.Should().Be("down,m,eval,cls,static,cls,super,spread,many");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-isintailposition", "15.10.2 IsInTailPosition")]
    [SpecFact]
    public void Call_before_a_pending_finally_or_iterator_close_is_not_a_tail_call()
        => Eval("""
            var out = [];
            function g() { return 'g'; }
            function inFinally() { 'use strict'; try { return g(); } finally { out.push('finally'); } }
            function inForOf() {
              'use strict';
              var it = { [Symbol.iterator]() { return { next() { return { value: 1, done: false }; }, return() { out.push('closed'); return {}; } }; } };
              for (var x of it) { return g(); }
            }
            function sloppy(n) { return n === 0 ? 0 : sloppy(n - 1); }
            var deep;
            try { sloppy(100000); deep = 'no limit'; } catch (e) { deep = e.name; }
            out.push(inFinally(), inForOf(), deep);
            out.join(',');
            """).AsString.Should().Be("finally,closed,g,g,RangeError");

    private const string BrokenPromise = """
        var out = [];
        function broken() {
          var p = Promise.resolve('v');
          Object.defineProperty(p, 'constructor', { get() { throw new Error('ctor'); } });
          return p;
        }

        """;

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-makesuperpropertyreference", "13.3.7.3 MakeSuperPropertyReference")]
    [SpecFact]
    public void Super_reference_receiver_is_the_this_value_even_when_undefined()
        => Eval("""
            class C { get p() { return this; } set q(v) { C.seen = this; } }
            class D extends C {
                s() { return super.p; }
                e() { return super['p']; }
                w() { super.q = 1; return C.seen; }
                d() { super.z = 1; }
            }
            var r = [new D().s.call(undefined), new D().e.call(undefined), new D().w.call(undefined),
                new D().s.call(null), new D().s.call(3)].map(String);
            try { new D().d.call(undefined); r.push('none'); } catch (e) { r.push(e.constructor.name); }
            r.push(Object.hasOwn(C.prototype, 'z'));
            r.join();
            """).AsString.Should().Be("undefined,undefined,undefined,null,3,TypeError,false");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-generator.prototype.return", "27.5.3.4 Generator.prototype.return")]
    [SpecFact]
    public void Return_at_yield_in_class_key_runs_finally_as_sloppy_code()
        => EvalDrained("""
            var out = [];
            function* inner() { yield 0; }
            function* g() { try { class C { [yield 0]() {} } } finally { Object.preventExtensions({}).x = 1; } }
            function* d() { try { class C { [yield* inner()]() {} } } finally { Object.preventExtensions({}).x = 1; } }
            for (var gen of [g, d]) {
                var it = gen(); it.next();
                try { out.push(it.return(9).value); } catch (e) { out.push(e.constructor.name); }
            }
            var ag = (async function* () { try { class C { [yield 0]() {} } } finally { Object.preventExtensions({}).x = 1; } })();
            ag.next().then(() => ag.return(9)).then(v => out.push(v.value), e => out.push(e.constructor.name));
            """).AsString.Should().Be("9,9,9");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 SuperCall evaluation")]
    [SpecFact]
    public void Super_call_reads_the_super_constructor_before_its_arguments()
        => Eval("""
            function Base() { this.base = true; }
            class Swizzled extends Base {
                constructor() { super(Object.setPrototypeOf(Swizzled, null)); }
            }
            function Marker() {}
            class Throwing extends Base {
                constructor() { super((() => { throw new Marker(); })()); }
            }
            Object.setPrototypeOf(Throwing, Math.sin);
            var caught;
            try { new Throwing(); } catch (e) { caught = e; }
            new Swizzled().base + '|' + (caught instanceof Marker);
            """).AsString.Should().Be("true|true");

    private static JsValue EvalDrained(string src)
    {
        var runtime = new JsRuntime();
        var vm = new JsVm(runtime);
        vm.Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram()));
        runtime.DrainMicrotasks();
        return vm.Run(JsCompiler.CompileForEval(new JsParser("out.join(',')").ParseProgram()));
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
