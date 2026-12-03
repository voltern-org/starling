using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// wp:M3-68 — §6.2.5.5 GetValue: reading a bare free identifier that resolves to
/// no binding is an unresolvable Reference and throws a ReferenceError (was
/// silently yielding undefined). `typeof`/`delete` of an undeclared identifier
/// still do not throw. An embedder can opt a realm back to lenient via
/// ThrowOnUnresolvedGlobalRead / LenientGlobalNames (the browser page realm does).
/// </summary>
[TestClass]
public class UnresolvedGlobalReadTests
{
    [TestMethod]
    public void Bare_undeclared_read_throws_reference_error()
    {
        var rt = new JsRuntime();
        RunOn(rt, "try { undeclaredX; globalThis.r='no-throw'; } catch (e) { globalThis.r = e.name + ':' + e.message; }");
        rt.GetGlobal("r").AsString.Should().Be("ReferenceError:undeclaredX is not defined");
    }

    [TestMethod]
    public void Typeof_undeclared_is_undefined_not_throw()
    {
        var rt = new JsRuntime();
        RunOn(rt, "globalThis.t = typeof undeclaredY;");
        rt.GetGlobal("t").AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void Delete_undeclared_does_not_throw()
    {
        var rt = new JsRuntime();
        RunOn(rt, "globalThis.d = delete undeclaredZ;");
        rt.GetGlobal("d").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Declared_var_read_still_works()
    {
        var rt = new JsRuntime();
        RunOn(rt, "var a = 5; globalThis.b = a + 1;");
        rt.GetGlobal("b").AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void Lenient_realm_makes_undeclared_read_undefined()
    {
        var rt = new JsRuntime();
        rt.Realm.ThrowOnUnresolvedGlobalRead = false;
        RunOn(rt, "globalThis.t = typeof missingHost; globalThis.eq = (missingHost === undefined);");
        rt.GetGlobal("t").AsString.Should().Be("undefined");
        rt.GetGlobal("eq").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Allowlisted_name_is_lenient_others_still_throw()
    {
        var rt = new JsRuntime();
        rt.Realm.LenientGlobalNames.Add("allowedHost");
        RunOn(rt, "globalThis.ok = (allowedHost === undefined);" +
            "try { otherUndeclared; globalThis.threw = false; } catch (e) { globalThis.threw = (e.name === 'ReferenceError'); }");
        rt.GetGlobal("ok").AsBool.Should().BeTrue();
        rt.GetGlobal("threw").AsBool.Should().BeTrue();
    }

    // §13.15.2 step 1.a — the left side resolves before the right side runs. A
    // strict write to a name that was unresolvable then throws, even when the
    // right side has created the global property in the meantime.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2 Runtime Semantics: Evaluation")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-putvalue", "6.2.5.6 PutValue")]
    [SpecFact]
    public void Strict_assignment_resolves_the_global_reference_before_the_right_side()
    {
        var rt = new JsRuntime();
        RunOn(rt, """
            function err(f) { try { f(); return 'ok'; } catch (e) { return e.constructor.name; } }
            globalThis.r = [
                err(function () { 'use strict'; u1 = (globalThis.u1 = 5); }) + ':' + globalThis.u1,
                err(function () { u2 = (globalThis.u2 = 5); }) + ':' + globalThis.u2,
                err(function () { 'use strict'; globalThis.u3 = 1; u3 = (delete globalThis.u3, 5); }) + ':' + globalThis.u3,
                err(function () { 'use strict'; globalThis.u4 = 1; u4 = 5; }) + ':' + globalThis.u4,
            ].join(',');
            """);
        rt.GetGlobal("r").AsString.Should().Be("ReferenceError:5,ok:5,ReferenceError:undefined,ok:5");

        // The write goes to the environment found before the right side ran:
        // a has trap that creates a nearer eval var does not move it.
        RunOn(rt, """
            var g, observed;
            function* factory() { yield function () { 'use strict'; edge = 1; }; eval('var edge = 2'); yield; observed = edge; }
            g = factory();
            var f = g.next().value;
            var previous = Object.getPrototypeOf(globalThis);
            Object.setPrototypeOf(globalThis, new Proxy(previous, {
                has(t, k) { if (k !== 'edge') { return Reflect.has(t, k); } g.next(); return true; }
            }));
            f();
            g.next();
            Object.setPrototypeOf(globalThis, previous);
            globalThis.r = JSON.stringify([globalThis.edge, observed]);
            """);
        rt.GetGlobal("r").AsString.Should().Be("[1,2]");
    }

    private static JsValue RunOn(JsRuntime rt, string src)
    {
        var chunk = JsCompiler.CompileForEval(new JsParser(src).ParseProgram());
        return new JsVm(rt).Run(chunk);
    }
}
