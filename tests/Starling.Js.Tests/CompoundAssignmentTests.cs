using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// wp:M3-75 — compound assignment (<c>+=</c>, <c>*=</c>, <c>%=</c>,
/// <c>&gt;&gt;&gt;=</c>, …) conformance, covering the three Test262 failure
/// clusters in <c>expressions/compound-assignment</c>:
/// <list type="number">
///   <item>§13.15.2 reference reuse — the LHS Reference base is resolved once
///         and reused for the write, so a self-deleting getter inside a
///         <c>with</c> still writes the SAME object (S11.13.2_A5.* series).</item>
///   <item>Object-operand coercion — object operands coerce through the same
///         ToPrimitive/ToNumeric path as the matching binary operator.</item>
///   <item>Invalid target — compound-assign to a <c>const</c> throws TypeError.</item>
/// </list>
/// </summary>
[TestClass]
public class CompoundAssignmentTests
{
    // ----- Sub-cause 1: §13.15.2 reference reuse through `with` -----

    [TestMethod]
    public void With_compound_uses_once_resolved_reference_self_deleting_getter()
        // S11.13.2_A5.1 shape: the getter deletes the binding mid-read; the
        // write must still land on `scope` (scope.x === 6), NOT the outer x.
        => Eval("""
            var x = 0;
            var scope = { get x() { delete this.x; return 2; } };
            with (scope) { x *= 3; }
            scope.x + ',' + x;
            """).AsString.Should().Be("6,0");

    [TestMethod]
    public void With_compound_nested_self_deleting_getter_targets_inner_scope()
        // S11.13.2_A5.1_T3 shape: nested `with`. The reference resolves to the
        // innermost scope holding the binding; the write returns there.
        => Eval("""
            var outerScope = { x: 0 };
            var innerScope = { get x() { delete this.x; return 2; } };
            with (outerScope) { with (innerScope) { x *= 3; } }
            innerScope.x + ',' + outerScope.x;
            """).AsString.Should().Be("6,0");

    [TestMethod]
    public void With_compound_addition_self_deleting_getter()
        => Eval("""
            var x = 100;
            var scope = { get x() { delete this.x; return 5; } };
            with (scope) { x += 10; }
            scope.x + ',' + x;
            """).AsString.Should().Be("15,100");

    // ----- Plain `=` through `with`: the Reference resolves before the RHS -----

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2 Runtime Semantics: Evaluation")]
    public void With_assignment_resolves_reference_before_rhs()
        // S11.13.1_A5_T1..T3 and A6_T3 shapes: the RHS deletes the binding from
        // the with object, or adds one to it; the write uses the Reference
        // resolved before the RHS ran.
        => Eval("""
            var x = 0;
            var a = { x: 1 };
            with (a) { x = (delete a.x, 2); }
            var outer = { x: 0 }, inner = { x: 1 };
            with (outer) { with (inner) { x = (delete inner.x, 3); } }
            var b = {};
            with (b) { x = (b.x = 4, 5); }
            [a.x, inner.x, outer.x, b.x, x].join();
            """).AsString.Should().Be("2,3,0,4,5");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-object-environment-records-setmutablebinding-n-v-s", "9.1.1.2.5 SetMutableBinding")]
    public void Strict_assignment_to_binding_deleted_by_rhs_throws()
        => Eval("""
            var scope = { x: 1 };
            var r;
            with (scope) {
                r = (function () {
                    "use strict";
                    try { x = (delete scope.x, 2); return 'no throw'; } catch (e) { return e.constructor.name; }
                })();
            }
            r + ':' + ('x' in scope);
            """).AsString.Should().Be("ReferenceError:false");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-runtime-semantics-iteratorbindinginitialization", "8.6.3 Runtime Semantics: IteratorBindingInitialization")]
    public void With_var_destructuring_leaf_writes_with_object()
        // A var binding initializer resolves its name through the with object,
        // as a plain `var x = 5` does.
        => Eval("""
            var x = 0, y = 0;
            var o = { x: 1, y: 1 };
            with (o) { var [x] = [5]; var { y } = { y: 6 }; }
            [o.x, o.y, x, y].join();
            """).AsString.Should().Be("5,6,0,0");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-variable-statement-runtime-semantics-evaluation", "14.3.2.1 Runtime Semantics: Evaluation")]
    public void With_var_initializer_resolves_reference_before_initializer()
        // The initializer deletes the with binding; the write still lands on
        // the with object, not on the hoisted var.
        => Eval("""
            var obj = { t: 1 };
            with (obj) { var t = delete obj.t; }
            obj.t + ',' + t;
            """).AsString.Should().Be("true,undefined");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-object-environment-records-getbindingvalue-n-s", "9.1.1.2.6 GetBindingValue")]
    public void With_binding_read_and_write_check_has_property_again()
        => Eval("""
            var log = [];
            var p = new Proxy({ p: 0 }, {
              has(t, k) { log.push('has:' + String(k)); return Reflect.has(t, k); },
              get(t, k, r) { log.push('get:' + String(k)); return Reflect.get(t, k, r); },
              set(t, k, v, r) { log.push('set:' + String(k)); return Reflect.set(t, k, v, r); },
            });
            with (p) { p; }
            log.push('|');
            with (p) { p = 1; }
            log.join();
            """).AsString.Should().Be(
            "has:p,get:Symbol(Symbol.unscopables),has:p,get:p,|,has:p,get:Symbol(Symbol.unscopables),has:p,set:p");

    // An eval var that the RHS adds shadows the outer binding afterwards, but
    // the write uses the Reference resolved before the RHS ran.
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2 Runtime Semantics: Evaluation")]
    public void Assignment_resolves_reference_before_rhs_eval_var()
        => Eval("""
            function plain() {
              var x = 0;
              var inner = (function () { x = (eval('var x;'), 1); return x; })();
              return inner + ':' + x;
            }
            function compound() {
              var x = 3;
              var inner = (function () { x *= (eval('var x = 2;'), 4); return x; })();
              return inner + ':' + x;
            }
            plain() + ',' + compound();
            """).AsString.Should().Be("undefined:1,2:12");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-with-statement-runtime-semantics-evaluation", "14.11.2 Runtime Semantics: Evaluation")]
    public void With_object_does_not_shadow_lexicals_declared_in_its_body()
        // The body's own block scope is inside the object Environment Record.
        => Eval("""
            var o = { k: 9, j: 9 };
            var r = [];
            with (o) {
                for (let k of [1, 2]) { r.push(k); }
                let j = 5; j = 6; r.push(j);
            }
            r.join() + ':' + o.k + o.j;
            """).AsString.Should().Be("1,2,6:99");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-object-environment-records-getbindingvalue-n-s", "9.1.1.2.6 GetBindingValue")]
    public void Strict_read_of_with_binding_deleted_during_lookup_throws()
        // Test262 get-mutable-binding-binding-deleted-in-get-unscopables-strict-mode
        // shape: HasBinding finds the property, then the @@unscopables getter
        // deletes it; a strict read must throw ReferenceError.
        => Eval("""
            var calls = 0;
            var env = { binding: 0, get [Symbol.unscopables]() { calls++; delete env.binding; return null; } };
            var r;
            with (env) {
                r = (function () {
                    "use strict";
                    try { binding; return 'no throw'; } catch (e) { return e.constructor.name; }
                })();
            }
            r + ':' + calls;
            """).AsString.Should().Be("ReferenceError:1");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-runtime-semantics-keyedbindinginitialization", "8.6.3 Runtime Semantics: KeyedBindingInitialization")]
    public void With_object_pattern_resolves_leaf_before_property_get()
        // Test262 keyed-destructuring-property-reference-target-evaluation-order-
        // with-bindings shape: ResolveBinding(target) runs after the key is
        // coerced and before GetV and the initializer.
        => Eval("""
            var log = [];
            var sourceKey = { toString: function () { log.push('sourceKey'); return 'p'; } };
            var source = { get p() { log.push('get source'); return undefined; } };
            var env = new Proxy({}, { has: function (t, pk) { log.push('binding::' + String(pk)); return false; } });
            var shortSource = { get shortT() { log.push('get shortT'); return 1; } };
            var defaultValue = 0, varTarget, shortT;
            with (env) {
                var { [sourceKey]: varTarget = defaultValue } = source;
                ({ shortT } = shortSource);
            }
            log.join() + ':' + varTarget + shortT;
            """).AsString.Should().Be(
                "binding::source,binding::sourceKey,sourceKey,binding::varTarget,get source,binding::defaultValue," +
                "binding::shortSource,binding::shortT,get shortT:01");

    [TestMethod]
    public void With_compound_plain_property_writes_through_with_object()
        // No getter trickery: an ordinary with-bound property compound-assigns
        // in place (and does NOT leak to the outer binding).
        => Eval("""
            var x = 1;
            var scope = { x: 10 };
            with (scope) { x *= 4; }
            scope.x + ',' + x;
            """).AsString.Should().Be("40,1");

    [TestMethod]
    public void With_compound_missing_binding_falls_back_to_outer()
        // The name is NOT on the with-object → the compound assignment targets
        // the outer binding (static fallback path).
        => Eval("""
            var x = 7;
            var scope = { y: 1 };
            with (scope) { x += 3; }
            x + ',' + ('x' in scope);
            """).AsString.Should().Be("10,false");

    // ----- Sub-cause 2: object-operand coercion via the binary-op seam -----

    [TestMethod]
    public void Compound_mod_coerces_String_object_operand()
        // `x %= new String("2")` must ToNumeric the wrapper → 2 (NOT NaN).
        => Eval("var x = 5; x %= new String('2'); x;").AsNumber.Should().Be(1);

    [TestMethod]
    public void Compound_mul_coerces_Number_object_operand()
        => Eval("var x = 6; x *= new Number(7); x;").AsNumber.Should().Be(42);

    [TestMethod]
    public void Compound_ushr_coerces_Boolean_object_operand()
        // `x >>>= new Boolean(true)` → ToNumeric(true) = 1 → 8 >>> 1 = 4.
        => Eval("var x = 8; x >>>= new Boolean(true); x;").AsNumber.Should().Be(4);

    [TestMethod]
    public void Compound_add_concatenates_String_object_operand()
        => Eval("var x = 'a'; x += new String('b'); x;").AsString.Should().Be("ab");

    [TestMethod]
    public void With_compound_coerces_object_operand_through_reference_reuse()
        // Both fixes together: object-operand coercion on the with-routed path.
        => Eval("""
            var x = 0;
            var scope = { get x() { delete this.x; return 3; } };
            with (scope) { x %= new Number(2); }
            scope.x + ',' + x;
            """).AsString.Should().Be("1,0");

    // ----- Sub-cause 3: invalid target → TypeError -----

    [TestMethod]
    public void Compound_assign_to_const_binding_throws_type_error()
    {
        // §13.15.2 — a compound assignment to a const binding is a runtime
        // TypeError. (Function-scoped: a block/function-level const is a real
        // lexical local; top-level/eval const still binds on the global object
        // and is a separate, deferred gap — see report.)
        var act = () => Eval("function f() { const c = 1; c += 2; return c; } f();");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Plain_assign_to_const_binding_throws_type_error()
        => ((Action)(() => Eval("function f() { const c = 1; c = 2; } f();")))
            .Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");

    [TestMethod]
    public void Block_scoped_const_compound_throws_type_error()
        => ((Action)(() => Eval("{ const c = 1; c *= 3; }")))
            .Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");

    [TestMethod]
    public void Const_read_after_init_still_works()
        // Regression: marking const must NOT break ordinary const reads/initializers.
        => Eval("function f() { const c = 5; return c + 1; } f();").AsNumber.Should().Be(6);

    [TestMethod]
    public void Compound_assign_to_non_writable_property_throws_in_strict()
    {
        var act = () => Eval("""
            'use strict';
            var o = {};
            Object.defineProperty(o, 'p', { value: 1, writable: false });
            o.p += 1;
            """);
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Compound_assign_to_accessor_without_setter_throws_in_strict()
    {
        // 11.13.2-34-s shape: getter-only accessor, strict mode → TypeError.
        var act = () => Eval("""
            'use strict';
            var o = {};
            Object.defineProperty(o, 'p', { get: function () { return 11; }, set: undefined });
            o.p *= 20;
            """);
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Compound_assign_to_unresolvable_reference_throws_reference_error()
    {
        // 11.13.2-2-s shape: the LHS read is GetValue, so an unresolvable free
        // identifier throws ReferenceError (in any mode).
        var act = () => Eval("notDeclaredAnywhere /= 1;");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("ReferenceError");
    }

    // ----- Regression: ordinary compound assignments still work -----

    [TestMethod]
    public void Plain_local_compound_still_works()
        => Eval("var x = 10; x -= 3; x *= 2; x;").AsNumber.Should().Be(14);

    [TestMethod]
    public void Plain_property_compound_still_works()
        => Eval("var o = { n: 4 }; o.n += 6; o.n;").AsNumber.Should().Be(10);

    [TestMethod]
    public void Plain_computed_compound_still_works()
        => Eval("var o = { n: 4 }; var k = 'n'; o[k] <<= 2; o.n;").AsNumber.Should().Be(16);

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
