using AwesomeAssertions;
using Starling.Js.Bytecode;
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
}
