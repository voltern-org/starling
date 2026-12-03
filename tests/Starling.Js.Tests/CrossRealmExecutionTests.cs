using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// wp:M3-83 — section 9.3 cross-realm execution. When code enters a SECOND realm
/// — the Test262 $262.createRealm() pattern where host code holds the foreign
/// realm's global eval (or a function/class it produced) and invokes it while
/// the HOST realm's VM is the one on the native stack — the engine must
/// establish that foreign realm as the running execution context. Otherwise the
/// foreign realm has no <see cref="JsRealm.ActiveVm"/> and its eval throws
/// "eval requires an active execution context", and any function it returns
/// would resolve globals / allocate intrinsics / throw errors in the WRONG
/// realm. These tests model that by constructing two runtimes directly and
/// invoking the foreign one's machinery from the host's VM.
/// </summary>
[TestClass]
public class CrossRealmExecutionTests
{
    /// <summary>The foreign realm's eval, invoked from the host VM, resolves free
    /// identifiers against the FOREIGN global environment — not the host's. A
    /// binding only the foreign global has must be visible.</summary>
    [TestMethod]
    public void Foreign_realm_eval_resolves_against_foreign_global()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        foreign.SetGlobal("x", JsValue.Number(1));

        // Host holds the foreign realm's eval function and calls it from the host
        // VM. This is exactly: other = $262.createRealm().global; other.eval('x').
        var foreignEval = foreign.GetGlobal("eval");
        var hostVm = new JsVm(host);
        var result = AbstractOperations.Call(hostVm, foreignEval, JsValue.Undefined,
            new[] { JsValue.String("x") });

        result.AsNumber.Should().Be(1, "the foreign realm resolves x against the foreign global");
    }

    /// <summary>A top-level binding the host global defines must NOT be visible to
    /// the foreign realm's eval (distinct global environments).</summary>
    [TestMethod]
    public void Host_global_does_not_leak_into_foreign_realm_eval()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("hostOnly", JsValue.Number(42));

        var foreignEval = foreign.GetGlobal("eval");
        var hostVm = new JsVm(host);
        var result = AbstractOperations.Call(hostVm, foreignEval, JsValue.Undefined,
            new[] { JsValue.String("typeof hostOnly") });

        result.AsString.Should().Be("undefined");
    }

    /// <summary>The foreign realm's intrinsics are DISTINCT objects from the
    /// host's: Object in realm B is not identical to Object in realm A.</summary>
    [TestMethod]
    public void Foreign_realm_intrinsics_are_distinct_from_host()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();

        var hostObject = host.GetGlobal("Object");
        var foreignObject = foreign.GetGlobal("Object");

        hostObject.IsObject.Should().BeTrue();
        foreignObject.IsObject.Should().BeTrue();
        ReferenceEquals(hostObject.AsObject, foreignObject.AsObject).Should().BeFalse(
            "each realm gets its own Object intrinsic");
    }

    /// <summary>A function RETURNED from the foreign realm's eval runs with the
    /// FOREIGN realm active: when called from the host VM, the body resolves a
    /// free identifier against the foreign global.</summary>
    [TestMethod]
    public void Function_from_foreign_eval_runs_with_foreign_realm_active()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        foreign.SetGlobal("secret", JsValue.Number(7));

        var foreignEval = foreign.GetGlobal("eval");
        var hostVm = new JsVm(host);
        var fn = AbstractOperations.Call(hostVm, foreignEval, JsValue.Undefined,
            new[] { JsValue.String("(function () { return secret; })") });

        fn.IsObject.Should().BeTrue();
        var result = AbstractOperations.Call(hostVm, fn, JsValue.Undefined, System.Array.Empty<JsValue>());
        result.AsNumber.Should().Be(7);
    }

    /// <summary>A class produced by the foreign realm's eval, when constructed
    /// from the host VM, throws errors from the FOREIGN realm: a private brand
    /// check on a wrong receiver throws the foreign realm's TypeError, not the
    /// host's — the core of the cross-realm brand-check Test262 cluster.</summary>
    [TestMethod]
    public void Foreign_class_brand_check_throws_foreign_realm_typeerror()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();

        var foreignEval = foreign.GetGlobal("eval");
        var hostVm = new JsVm(host);
        const string classSrc = "(class { #m(){ return 1; } access(o){ return o.#m(); } })";
        var ctor = AbstractOperations.Call(hostVm, foreignEval, JsValue.Undefined,
            new[] { JsValue.String(classSrc) });

        var instance = AbstractOperations.Construct(hostVm, ctor, System.Array.Empty<JsValue>());
        var access = instance.AsObject.Get("access");
        AbstractOperations.Call(hostVm, access, instance, new[] { instance })
            .AsNumber.Should().Be(1);

        var threw = false;
        try
        {
            AbstractOperations.Call(hostVm, access, instance, new[] { JsValue.Object(host.Global) });
        }
        catch (JsThrow jt)
        {
            threw = true;
            jt.Value.IsObject.Should().BeTrue();
            var proto = jt.Value.AsObject.GetPrototypeOf();
            ReferenceEquals(proto, foreign.Realm.TypeErrorPrototype).Should().BeTrue(
                "the brand-check TypeError comes from the constructor's realm");
        }

        threw.Should().BeTrue("a wrong-receiver private brand check must throw");
    }

    /// <summary>When new.target's <c>prototype</c> is not an object, the
    /// instance gets the intrinsic prototype of new.target's realm, not of the
    /// constructor's realm. A bound built-in constructor has no
    /// <c>prototype</c>; its realm is its target's.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getprototypefromconstructor", "GetPrototypeFromConstructor")]
    public void Constructors_take_the_fallback_prototype_from_the_new_target_realm()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("other", JsValue.Object(foreign.Realm.GlobalObject));

        RunIn(host, """
            var C = new other.Function();
            C.prototype = null;
            [Object.getPrototypeOf(Reflect.construct(ArrayBuffer, [8], C)) === other.ArrayBuffer.prototype,
             Object.getPrototypeOf(Reflect.construct(RegExp, ['a'], C)) === other.RegExp.prototype].join();
            """).AsString.Should().Be("true,true");

        // A bound subclass constructor inherits its parent's "prototype"; a
        // proxy that hides it makes GetFunctionRealm follow proxy, then bound
        // function, to the constructor.
        RunIn(host, """
            var args = { DataView: [new ArrayBuffer(1)], Promise: [function () {}], AggregateError: [[]] };
            var hidden = name => new other.Proxy(other[name].bind(null), { get: (t, k) => k === 'prototype' ? undefined : t[k] });
            var bound = ['ArrayBuffer', 'DataView', 'Promise', 'Object', 'Function', 'Iterator', 'Error']
              .map(name => [name, other[name].bind(null)]);
            var proxied = ['TypeError', 'AggregateError', 'Int8Array'].map(name => [name, hidden(name)]);
            bound.concat(proxied)
              .filter(([name, nt]) => Object.getPrototypeOf(Reflect.construct(globalThis[name], args[name] || [], nt))
                !== other[name].prototype)
              .map(([name]) => name).join();
            """).AsString.Should().BeEmpty("each constructor must take new.target's function realm");
    }

    /// <summary>A script in one realm can resume an async generator that
    /// another realm created; the generator's own realm drives it.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-asyncgenerator-prototype-next", "AsyncGenerator.prototype.next")]
    public void A_foreign_async_generator_runs_when_called_from_the_host()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("other", JsValue.Object(foreign.Realm.GlobalObject));

        RunIn(host, """
            var gen = other.eval('var calls = 0; (async function* () { calls += 1; })')();
            gen.next();
            other.calls;
            """).AsNumber.Should().Be(1);
    }

    /// <summary>The fallback prototype from a realm whose buffer globals were
    /// never read, or were replaced, is still the complete intrinsic.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getprototypefromconstructor", "GetPrototypeFromConstructor")]
    public void A_fallback_buffer_prototype_is_complete_in_an_untouched_realm()
    {
        var host = new JsRuntime();
        var untouched = new JsRuntime();
        var replaced = new JsRuntime();
        host.SetGlobal("untouched", JsValue.Object(untouched.Realm.GlobalObject));
        host.SetGlobal("replaced", JsValue.Object(replaced.Realm.GlobalObject));

        RunIn(host, """
            function shape(realm) {
              var C = new realm.Function();
              C.prototype = null;
              var proto = Object.getPrototypeOf(Reflect.construct(ArrayBuffer, [8], C));
              return [typeof proto.slice, typeof Object.getOwnPropertyDescriptor(proto, 'resizable').get].join('/');
            }
            replaced.ArrayBuffer = 1;
            [shape(untouched), shape(replaced), replaced.ArrayBuffer].join();
            """).AsString.Should().Be("function/function,function/function,1");
    }

    /// <summary>Settling a foreign async generator's promise runs in the
    /// generator's realm: an error thrown while resolving it is that realm's.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-asyncgeneratorcompletestep", "AsyncGeneratorCompleteStep")]
    public void A_foreign_async_generator_settles_its_promise_in_its_own_realm()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("other", JsValue.Object(foreign.Realm.GlobalObject));

        var promise = RunIn(host, """
            var gen = other.eval('(async function* () {})')();
            gen.next();
            var revocable = other.Proxy.revocable(function () {}, {});
            revocable.revoke();
            Object.defineProperty(other.Object.prototype, 'then', { get: revocable.proxy, configurable: true });
            gen.next();
            """).AsObject.Should().BeOfType<JsPromise>().Subject;

        promise.State.Should().Be(PromiseState.Rejected);
        promise.Result.AsObject.Prototype.Should().BeSameAs(foreign.Realm.TypeErrorPrototype);
    }

    private static JsValue RunIn(JsRuntime runtime, string source) =>
        new JsVm(runtime).Run(Starling.Js.Bytecode.JsCompiler.CompileForEval(new Starling.Js.Parse.JsParser(source).ParseProgram()));

    /// <summary>A derived constructor's bad return value and its missing
    /// <c>super()</c> are checked after the callee context is popped, so the
    /// errors belong to the caller's realm, not the class's.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-construct-argumentslist-newtarget", "[[Construct]]")]
    public void Derived_constructor_return_errors_come_from_the_caller_realm()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("other", JsValue.Object(foreign.Realm.GlobalObject));

        var script = Starling.Js.Bytecode.JsCompiler.CompileForEval(new Starling.Js.Parse.JsParser("""
            function errorOf(C) { try { new C(); } catch (e) { return e; } }
            var badReturn = errorOf(other.eval('0, class extends Object { constructor() { return null; } }'));
            var noSuper = errorOf(other.eval('0, class extends Object { constructor() {} }'));
            var thrown = errorOf(other.eval('0, class { constructor() { throw new TypeError(); } }'));
            var viaForeign = other.eval('(cb) => cb()');
            var proxyReturn = viaForeign(() => errorOf(new other.Proxy(class extends Object { constructor() { return null; } }, {})));
            var proxyNoSuper = viaForeign(() => errorOf(new other.Proxy(class extends Object { constructor() {} }, {})));
            [badReturn instanceof TypeError, noSuper instanceof ReferenceError, thrown instanceof other.TypeError,
             proxyReturn instanceof TypeError, proxyNoSuper instanceof ReferenceError].join();
            """).ParseProgram());

        new JsVm(host).Run(script).AsString.Should().Be("true,true,true,true,true");
    }

    /// <summary>Unrelated runtimes of one embedder must not share registered
    /// symbols; a runtime created in the same agent must.</summary>
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-symbol.for", "Symbol.for")]
    public void Symbol_for_registry_is_shared_only_within_an_agent()
    {
        var host = new JsRuntime();
        var sibling = host.CreateRuntimeInSameAgent();
        var unrelated = new JsRuntime();
        static JsValue Registered(JsRuntime runtime) =>
            AbstractOperations.Call(new JsVm(runtime), runtime.GetGlobal("eval"), JsValue.Undefined,
                new[] { JsValue.String("Symbol.for('shared')") });

        var fromHost = Registered(host);
        AbstractOperations.SameValue(fromHost, Registered(sibling)).Should().BeTrue();
        AbstractOperations.SameValue(fromHost, Registered(unrelated)).Should().BeFalse();
    }

    /// <summary>A ShadowRealm shares the agent's job queue: a reaction queued
    /// inside the inner realm runs at the caller's next microtask checkpoint.</summary>
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-jobs", "9.5 Jobs and Host Operations to Enqueue Jobs")]
    [SpecFact]
    public void Shadow_realm_jobs_run_in_the_callers_job_queue()
    {
        var host = new JsRuntime();
        var vm = new JsVm(host);
        vm.Run(JsCompiler.Compile(new JsParser(@"
            var r = new ShadowRealm();
            r.evaluate('globalThis.x = 0; Promise.resolve().then(() => { globalThis.x = 1; }); 0');
            var before = r.evaluate('x');
        ").ParseProgram()));
        vm.Run(JsCompiler.Compile(new JsParser("var after = r.evaluate('x');").ParseProgram()));

        host.GetGlobal("before").AsNumber.Should().Be(0);
        host.GetGlobal("after").AsNumber.Should().Be(1);
    }

    private const string ShadowRealmSpec = "https://tc39.es/proposal-shadowrealm/";

    /// <summary>A failed wrap of an argument throws a TypeError of the realm
    /// whose wrapped function was called.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "2.1 OrdinaryWrappedFunctionCall")]
    [SpecFact]
    public void Shadow_realm_argument_wrap_failure_is_a_TypeError_of_the_calling_realm()
    {
        var host = RunShadowRealmScript(@"
            var r = new ShadowRealm();
            var inner = r.evaluate(`(cb) => {
                try { cb(Object.defineProperty(() => {}, 'name', { get() { throw 0; } })); return 'none'; }
                catch (e) { return e.constructor === TypeError; } }`)(function () {});
            var f = r.evaluate('(x) => 0');
            var outer;
            try { f(Object.defineProperty(() => {}, 'name', { get() { throw 0; } })); outer = 'none'; }
            catch (e) { outer = e.constructor === TypeError; }
            var result = inner + ',' + outer;
        ");
        host.GetGlobal("result").AsString.Should().Be("true,true");
    }

    /// <summary>An abrupt completion crosses as a TypeError of the receiving
    /// realm; making that TypeError runs no script on the thrown value.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "3.1.1 PerformShadowRealmEval")]
    [SpecFact]
    public void Shadow_realm_thrown_proxy_is_not_inspected()
    {
        var host = RunShadowRealmScript(@"
            var r = new ShadowRealm();
            function check(run) { try { run(); return 'none'; } catch (e) { return e.constructor === TypeError; } }
            var a = check(() => r.evaluate('throw new Proxy({}, { get() { throw globalThis; } })'));
            var b = check(() => r.evaluate('() => { throw new Proxy({}, { get() { throw globalThis; } }); }')());
            var c = r.evaluate(`(cb) => { try { cb(); return 'none'; } catch (e) { return e.constructor === TypeError; } }`)(
                () => { throw new Proxy({}, { get() { throw globalThis; } }); });
            var result = [a, b, c].join();
        ");
        host.GetGlobal("result").AsString.Should().Be("true,true,true");
    }

    /// <summary>importValue reacts to the inner promise without calling a
    /// user-visible <c>then</c>, and a failed import rejects with a TypeError of
    /// the caller realm.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "3.1.2 ShadowRealmImportValue")]
    [SpecFact]
    public void Shadow_realm_import_value_ignores_a_replaced_then()
    {
        var host = new JsRuntime();
        var loader = new ModuleLoader(host, new MapHost(new Dictionary<string, string>
        {
            ["m"] = "export const x = 1;",
            ["bad"] = "throw new Proxy({}, { get() { throw globalThis; } });",
            ["main"] = @"
                var r = new ShadowRealm();
                r.evaluate(""Object.defineProperty(Promise.prototype, 'then', { get() { throw globalThis; } }); 0"");
                var p = r.importValue('m', 'x');
                globalThis.isPromise = p instanceof Promise;
                p.then(v => { globalThis.value = v; }, e => { globalThis.value = 'rejected'; });
                r.importValue('bad', 'x').then(() => { globalThis.bad = 'fulfilled'; }, e => { globalThis.bad = e.constructor === TypeError; });
            ",
        }));
        host.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        string.Join(",", new[] { "isPromise", "value", "bad" }.Select(name => JsValue.ToStringValue(host.GetGlobal(name))))
            .Should().Be("true,1,true");
    }

    /// <summary>A job of the inner realm runs with the inner realm as the
    /// running execution context, so its errors belong to the inner realm; a
    /// later job of the outer realm gets the outer realm back.</summary>
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-hostenqueuepromisejob", "9.5.5 HostEnqueuePromiseJob")]
    [SpecFact]
    public void Shadow_realm_job_errors_belong_to_the_job_realm()
    {
        var host = new JsRuntime();
        var vm = new JsVm(host);
        vm.Run(JsCompiler.Compile(new JsParser(@"
            var r = new ShadowRealm();
            r.evaluate(`const { proxy, revoke } = Proxy.revocable({}, {}); revoke();
                Promise.resolve().then(() => proxy).catch(e => { globalThis.g = e.constructor.constructor('return globalThis')(); }); 0`);
            const { proxy, revoke } = Proxy.revocable({}, {});
            revoke();
            Promise.resolve().then(() => proxy).catch(e => { globalThis.g = e.constructor.constructor('return globalThis')(); });
        ").ParseProgram()));
        vm.Run(JsCompiler.Compile(new JsParser("var result = r.evaluate('g === globalThis') + ',' + (g === globalThis);").ParseProgram()));

        host.GetGlobal("result").AsString.Should().Be("true,true");
    }

    /// <summary>A deep chain of wrapped functions throws a catchable error
    /// (the RangeError at the bottom crosses each boundary as a TypeError)
    /// instead of overflowing the host's stack.</summary>
    [TestMethod]
    public void Shadow_realm_deep_wrapper_chain_throws_instead_of_overflowing()
    {
        var host = RunShadowRealmScript(@"
            var r = new ShadowRealm();
            var pass = r.evaluate('(f) => f');
            var f = () => 0;
            for (var i = 0; i < 20000; i++) { f = pass(f); }
            var result;
            try { f(); result = 'none'; } catch (e) { result = e.constructor.name; }
        ");
        host.GetGlobal("result").AsString.Should().Be("TypeError");
    }

    /// <summary>A wrapped child function called after the host cancels its
    /// abort token stops the child's code with the host's cancellation.</summary>
    [TestMethod]
    public void Shadow_realm_child_code_stops_on_the_host_abort_token()
    {
        var host = new JsRuntime();
        using var cts = new CancellationTokenSource();
        host.AbortToken = cts.Token;
        new JsVm(host).Run(JsCompiler.Compile(new JsParser(
            "var f = new ShadowRealm().evaluate('() => 1');").ParseProgram()));
        var wrapped = host.GetGlobal("f");
        cts.Cancel();

        Action call = () => host.WithActiveVm(vm => AbstractOperations.Call(vm, wrapped, JsValue.Undefined, []));
        call.Should().Throw<OperationCanceledException>();
    }

    /// <summary>The importValue fulfillment handler runs in the caller realm:
    /// an error from resolving the caller's promise is a caller-realm error.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "3.1.2 ShadowRealmImportValue")]
    [SpecFact]
    public void Shadow_realm_import_value_resolution_error_is_a_caller_error()
    {
        var host = RunShadowRealmModule(@"
            var r = new ShadowRealm();
            var { proxy, revoke } = Proxy.revocable(function () {}, {});
            revoke();
            Object.defineProperty(Function.prototype, 'then', { get: proxy, configurable: true });
            r.importValue('fn', 'f').then(
                () => { globalThis.result = 'fulfilled'; },
                e => { globalThis.result = (e.constructor === TypeError) + ',' + (e.constructor.constructor('return globalThis')() === globalThis); });
        ");
        JsValue.ToStringValue(host.GetGlobal("result")).Should().Be("true,true");
    }

    /// <summary>An existence probe that throws settles the importValue promise
    /// with a caller-realm TypeError instead of leaving it pending.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "3.1.2 ShadowRealmImportValue")]
    [SpecFact]
    public void Shadow_realm_import_value_throwing_export_probe_rejects()
    {
        var host = RunShadowRealmModule(@"
            var r = new ShadowRealm();
            globalThis.result = 'pending';
            r.importValue('thenable', 'x').then(
                () => { globalThis.result = 'fulfilled'; },
                e => { globalThis.result = e.constructor === TypeError; });
        ");
        JsValue.ToStringValue(host.GetGlobal("result")).Should().Be("true");
    }

    /// <summary>The TypeError copy of a thrown exotic object, such as a module
    /// namespace, reads nothing from it: only an ordinary object's own data
    /// <c>message</c> is copied, so no exotic internal method runs.</summary>
    [Spec("tc39-shadowrealm", ShadowRealmSpec, "2.1 OrdinaryWrappedFunctionCall")]
    [SpecFact]
    public void Shadow_realm_thrown_exotic_object_is_not_inspected()
    {
        var host = RunShadowRealmModule(@"
            var r = new ShadowRealm();
            r.importValue('nsthrower', 'f').then(f => {
                try { f(); globalThis.result = 'none'; }
                catch (e) { globalThis.result = (e.constructor === TypeError) + ',' + e.message.includes('from-namespace'); }
            });
            try { r.evaluate(""throw new Error('from-error')""); } catch (e) { globalThis.error = e.message.includes('from-error'); }
        ");
        JsValue.ToStringValue(host.GetGlobal("result")).Should().Be("true,false");
        host.GetGlobal("error").AsBool.Should().BeTrue();
    }

    private static JsRuntime RunShadowRealmModule(string main)
    {
        var host = new JsRuntime();
        var loader = new ModuleLoader(host, new MapHost(new Dictionary<string, string>
        {
            ["fn"] = "export function f() {}",
            ["thenable"] = "export function then(resolve) { resolve(new Proxy({}, { has() { throw 0; } })); }",
            ["msg"] = "export const message = 'from-namespace';",
            ["nsthrower"] = "import * as ns from 'msg'; export function f() { throw ns; }",
            ["main"] = main,
        }));
        host.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        return host;
    }

    private static JsRuntime RunShadowRealmScript(string source)
    {
        var host = new JsRuntime();
        new JsVm(host).Run(JsCompiler.Compile(new JsParser(source).ParseProgram()));
        return host;
    }

    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public string? FetchSource(string resolvedUrl) =>
            modules.TryGetValue(resolvedUrl, out var src) ? src : null;
    }

    /// <summary>GetFunctionRealm on a new.target proxy revoked while its
    /// <c>prototype</c> is read throws a TypeError of the running built-in's
    /// realm: a host script constructing the foreign <c>Object</c> gets the
    /// foreign TypeError.</summary>
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getfunctionrealm", "7.3.24 GetFunctionRealm")]
    [SpecFact]
    public void Revoked_new_target_proxy_throws_the_constructor_realm_typeerror()
    {
        var host = new JsRuntime();
        var foreign = new JsRuntime();
        host.SetGlobal("ForeignObject", foreign.GetGlobal("Object"));
        host.SetGlobal("ForeignTypeError", foreign.GetGlobal("TypeError"));
        var result = new JsVm(host).Run(Js.Bytecode.JsCompiler.CompileForEval(new Js.Parse.JsParser("""
            var r = Proxy.revocable(function () {}, {
                get: function (t, k) { if (k === 'prototype') { r.revoke(); return undefined; } return t[k]; }
            });
            try { Reflect.construct(ForeignObject, [], r.proxy); 'none'; }
            catch (e) { e.constructor === ForeignTypeError ? 'foreign' : e.constructor === TypeError ? 'host' : 'other'; }
            """).ParseProgram()));

        result.AsString.Should().Be("foreign");
    }
}
