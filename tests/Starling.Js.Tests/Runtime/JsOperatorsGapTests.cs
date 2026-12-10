using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// End-to-end operator coverage:
/// <list type="bullet">
///   <item><b>gap:instanceof</b> — §13.10.2 with <c>@@hasInstance</c>
///         hook + OrdinaryHasInstance fallback (incl. bound-function
///         unwrap).</item>
///   <item><b>gap:in</b> — §13.10.1 (HasProperty with chain walk,
///         TypeError on non-Object RHS).</item>
///   <item><b>gap:delete</b> — §13.5.1 [[Delete]] on member targets.</item>
///   <item><b>gap:compound-assign-property</b> — §13.15.2 compound
///         assignment that evaluates the base + key exactly once.</item>
/// </list>
/// </summary>
[TestClass]
public class JsOperatorsGapTests
{
    // -----------------------------------------------------------------
    //                          instanceof
    // -----------------------------------------------------------------

    [TestMethod]
    public void Instanceof_returns_true_for_own_constructor()
    {
        Eval("function F() {}; var f = new F(); f instanceof F").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_returns_false_when_prototype_does_not_match()
    {
        Eval("function F() {}; function G() {}; var f = new F(); f instanceof G")
            .AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Instanceof_walks_prototype_chain_for_class_extends()
    {
        Eval("class A {}; class B extends A {}; new B() instanceof A").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_class_self_match()
    {
        Eval("class A {}; new A() instanceof A").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_bound_function_unwraps_to_target()
    {
        // §10.4.6.4 OrdinaryHasInstance: when C is a bound function,
        // unwrap to the target and recurse. Manually wiring the prototype
        // chain on F's instance so the test only exercises the unwrap
        // (independent of bound-function [[Construct]] which is wp:B2-2
        // territory).
        Eval(@"
            function F() {}
            var inst = new F();
            var g = F.bind(null);
            inst instanceof g
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_primitive_left_returns_false()
    {
        Eval("function F() {}; 5 instanceof F").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Instanceof_with_well_known_hasInstance_hook()
    {
        // Symbol.hasInstance trap — any matcher object can override the
        // prototype-chain walk.
        Eval(@"
            var X = { [Symbol.hasInstance]: function() { return true; } };
            42 instanceof X
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_with_well_known_hasInstance_returning_false()
    {
        Eval(@"
            var X = { [Symbol.hasInstance]: function() { return false; } };
            ({}) instanceof X
        ").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Instanceof_non_callable_rhs_throws_type_error()
    {
        // {} is not callable and has no @@hasInstance — TypeError.
        var act = () => Eval("({}) instanceof ({})");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Instanceof_chain_through_Object()
    {
        Eval("({}) instanceof Object").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_array_through_Array_and_Object()
    {
        Eval("[] instanceof Array").AsBool.Should().BeTrue();
        Eval("[] instanceof Object").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Instanceof_TypeError_chain()
    {
        Eval("new TypeError() instanceof Error").AsBool.Should().BeTrue();
        Eval("new TypeError() instanceof TypeError").AsBool.Should().BeTrue();
    }

    // -----------------------------------------------------------------
    //                              in
    // -----------------------------------------------------------------

    [TestMethod]
    public void In_returns_true_for_own_property()
    {
        Eval("'a' in {a: 1}").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void In_returns_false_for_missing_property()
    {
        Eval("'a' in {}").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void In_walks_prototype_chain()
    {
        // toString is inherited from Object.prototype.
        Eval("'toString' in {}").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void In_with_numeric_key_against_array()
    {
        // Array index lookup — string coercion for numeric keys.
        Eval("0 in [10, 20]").AsBool.Should().BeTrue();
        Eval("2 in [10, 20]").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void In_with_symbol_key()
    {
        Eval(@"
            var s = Symbol('x');
            var o = {};
            o[s] = 1;
            s in o
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void In_throws_type_error_on_non_object_rhs()
    {
        var act = () => Eval("'a' in 5");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void In_throws_type_error_on_null_rhs()
    {
        var act = () => Eval("'a' in null");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void In_property_set_then_checked()
    {
        Eval("var o = {}; o.x = 1; 'x' in o").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void In_property_after_define_property()
    {
        // Non-enumerable own property is still "in".
        Eval(@"
            var o = {};
            Object.defineProperty(o, 'h', { value: 1, enumerable: false });
            'h' in o
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void In_to_property_key_evaluates_left_operand_once()
    {
        Eval(@"
            var key = {};
            var calls = 0;
            key[Symbol.toPrimitive] = function() { return calls++; };

            key in {};
            calls;
        ").AsNumber.Should().Be(1);
    }

    // -----------------------------------------------------------------
    //                            delete
    // -----------------------------------------------------------------

    [TestMethod]
    public void Delete_property_removes_own_slot()
    {
        Eval("var o = {x: 1}; delete o.x; 'x' in o").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Delete_returns_true_on_successful_removal()
    {
        Eval("var o = {x: 1}; delete o.x").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Delete_missing_property_returns_true()
    {
        Eval("var o = {}; delete o.nonexistent").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Delete_non_configurable_returns_false()
    {
        Eval(@"
            var o = {};
            Object.defineProperty(o, 'x', { value: 1, configurable: false });
            delete o.x
        ").AsBool.Should().BeFalse();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-delete-operator-runtime-semantics-evaluation", "13.5.1.2 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Delete_of_a_string_index_or_length_is_false_and_strict_type_error()
    {
        Eval("[delete 'foo'.length, delete 'foo'[0], delete 'foo'.x].join()").AsString.Should().Be("false,false,true");
        ((Action)(() => Eval("'use strict'; delete 'foo'[0];"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Delete_unqualified_identifier_returns_true()
    {
        // Per spec, a non-Reference (or unresolvable) delete returns true
        // in sloppy mode and is a no-op.
        Eval("delete xyz123").AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-global-environment-records-deletebinding-n", "9.1.1.4.7 DeleteBinding")]
    public void Delete_identifier_follows_global_DeleteBinding()
        // Script code: var and function bindings are non-configurable global
        // properties, a lexical binding cannot be deleted, an implicit global
        // can, and NaN is non-configurable.
        => EvalScript("""
            var v = 1;
            function f() {}
            let l = 2;
            implicitG = 3;
            var r = [delete v, delete f, delete l, delete NaN, delete implicitG, delete neverDeclared];
            r.join() + ':' + typeof v + typeof f + typeof l + typeof implicitG;
            """).AsString.Should().Be("false,false,false,false,true,true:numberfunctionnumberundefined");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-declarative-environment-records-deletebinding-n", "9.1.1.1.7 DeleteBinding")]
    public void Delete_identifier_of_function_binding_returns_false()
        // Parameters, vars, `arguments` and closed-over bindings live in
        // declarative records and cannot be deleted.
        => Eval("""
            function outer(a) {
                var b = 2;
                var inner = function () { return delete b; };
                return [delete a, delete b, delete arguments, inner(), a, b, typeof arguments].join();
            }
            outer(1);
            """).AsString.Should().Be("false,false,false,false,1,2,object");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-delete-operator-runtime-semantics-evaluation", "13.5.1.2 Runtime Semantics: Evaluation")]
    public void Delete_identifier_missing_from_with_object_uses_outer_binding()
        // Test262 11.4.1-4.a-5 shape: the name is not on the with object, so the
        // delete reaches the undeletable var binding.
        => EvalScript("""
            var o = { x: 1 };
            var d;
            with (o) { d = delete o; }
            d + ':' + typeof o;
            """).AsString.Should().Be("false:object");

    [TestMethod]
    public void Delete_computed_property()
    {
        Eval("var o = {a: 1, b: 2}; var k = 'a'; delete o[k]; 'a' in o").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Delete_then_recheck_with_in()
    {
        Eval(@"
            var o = {foo: 1, bar: 2};
            delete o.foo;
            ('foo' in o) ? 1 : ('bar' in o) ? 2 : 3
        ").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Delete_literal_returns_true()
    {
        Eval("delete 5").AsBool.Should().BeTrue();
    }

    // -----------------------------------------------------------------
    //               compound assignment on properties
    // -----------------------------------------------------------------

    [TestMethod]
    public void Compound_plus_eq_on_property()
    {
        Eval("var o = {x: 1}; o.x += 5; o.x").AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void Compound_string_concat_on_property()
    {
        Eval("var o = {s: 'a'}; o.s += 'b'; o.s").AsString.Should().Be("ab");
    }

    [TestMethod]
    public void Compound_minus_eq_on_property()
    {
        Eval("var o = {x: 10}; o.x -= 3; o.x").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Compound_mul_eq_on_property()
    {
        Eval("var o = {x: 4}; o.x *= 3; o.x").AsNumber.Should().Be(12);
    }

    [TestMethod]
    public void Compound_div_eq_on_property()
    {
        Eval("var o = {x: 12}; o.x /= 4; o.x").AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void Compound_mod_eq_on_property()
    {
        Eval("var o = {x: 10}; o.x %= 3; o.x").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Compound_pow_eq_on_property()
    {
        Eval("var o = {x: 2}; o.x **= 3; o.x").AsNumber.Should().Be(8);
    }

    [TestMethod]
    public void Compound_shift_eq_on_property()
    {
        Eval("var o = {x: 1}; o.x <<= 3; o.x").AsNumber.Should().Be(8);
        Eval("var o = {x: 16}; o.x >>= 2; o.x").AsNumber.Should().Be(4);
        Eval("var o = {x: -1}; o.x >>>= 28; o.x").AsNumber.Should().Be(15);
    }

    [TestMethod]
    public void Compound_bitwise_eq_on_property()
    {
        Eval("var o = {x: 6}; o.x &= 3; o.x").AsNumber.Should().Be(2);
        Eval("var o = {x: 4}; o.x |= 3; o.x").AsNumber.Should().Be(7);
        Eval("var o = {x: 6}; o.x ^= 3; o.x").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Bitwise_to_int32_and_uint32_wraps_per_spec_type_conversion_cases()
    {
        (string Expression, int ExpectedInt32)[] cases =
        [
            ("0", 0),
            ("-0", 0),
            ("Number.MIN_VALUE", 0),
            ("0.5", 0),
            ("-0.5", 0),
            ("0.9999999999999999", 0),
            ("1", 1),
            ("1.5", 1),
            ("10", 10),
            ("-12.3", -12),
            ("1485772.6", 1485772),
            ("-984737183.8", -984737183),
            ("Math.pow(2, 31) - 1", int.MaxValue),
            ("Math.pow(2, 31) - 0.5", int.MaxValue),
            ("Math.pow(2, 32) - 1", -1),
            ("Math.pow(2, 32) - 0.5", -1),
            ("Math.pow(2, 32)", 0),
            ("-Math.pow(2, 32)", 0),
            ("-Math.pow(2, 32) - 0.5", 0),
            ("Math.pow(2, 32) + 1", 1),
            ("Math.pow(2, 45) + 17.56", 17),
            ("Math.pow(2, 45) - 17.56", -18),
            ("-Math.pow(2, 45) + 17.56", 18),
            ("Math.pow(2, 51) + 17.5", 17),
            ("Math.pow(2, 51) - 17.5", -18),
            ("Math.pow(2, 53) - 1", -1),
            ("-Math.pow(2, 53) + 1", 1),
            ("Math.pow(2, 53)", 0),
            ("-Math.pow(2, 53)", 0),
            ("Math.pow(2, 53) + 12", 12),
            ("-Math.pow(2, 53) - 12", -12),
            ("(Math.pow(2, 53) - 1) * Math.pow(2, 1)", -2),
            ("-(Math.pow(2, 53) - 1) * Math.pow(2, 3)", 8),
            ("-(Math.pow(2, 53) - 1) * Math.pow(2, 11)", 1 << 11),
            ("(Math.pow(2, 53) - 1) * Math.pow(2, 20)", -(1 << 20)),
            ("(Math.pow(2, 53) - 1) * Math.pow(2, 31)", int.MinValue),
            ("-(Math.pow(2, 53) - 1) * Math.pow(2, 31)", int.MinValue),
            ("(Math.pow(2, 53) - 1) * Math.pow(2, 32)", 0),
            ("-(Math.pow(2, 53) - 1) * Math.pow(2, 32)", 0),
            ("(Math.pow(2, 53) - 1) * Math.pow(2, 36)", 0),
            ("Number.MAX_VALUE", 0),
            ("-Number.MAX_VALUE", 0),
            ("Infinity", 0),
            ("-Infinity", 0),
            ("NaN", 0),
        ];

        foreach (var (expression, expectedInt32) in cases)
        {
            Eval($"({expression}) | 0").AsNumber.Should().Be(expectedInt32, "ToInt32({0})", expression);

            var expectedUint32 = (double)unchecked((uint)expectedInt32);
            Eval($"({expression}) >>> 0").AsNumber.Should().Be(expectedUint32, "ToUint32({0})", expression);
        }
    }

    [TestMethod]
    public void Compound_on_computed_property()
    {
        Eval("var o = {x: 1}; var k = 'x'; o[k] += 5; o.x").AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void Compound_on_computed_property_evaluates_key_once()
    {
        // The computed key expression must be evaluated only once even
        // though both the read and the write reference it.
        Eval(@"
            var calls = [];
            function getKey() { calls.push(1); return 'x'; }
            var o = {x: 0};
            o[getKey()] += 1;
            calls.length
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Compound_on_computed_property_writes_correct_slot()
    {
        Eval(@"
            var calls = [];
            function getKey() { calls.push(1); return 'x'; }
            var o = {x: 10};
            o[getKey()] += 5;
            o.x
        ").AsNumber.Should().Be(15);
    }

    [TestMethod]
    public void Compound_on_property_returns_new_value()
    {
        // Compound assignment is an expression — yields the new value.
        Eval("var o = {x: 1}; var r = (o.x += 5); r").AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void Compound_on_property_base_evaluated_once()
    {
        // The base expression should be evaluated exactly once.
        Eval(@"
            var calls = [];
            function getObj() { calls.push(1); return {x: 10}; }
            // Bind so the same object reference is used for read + write.
            var ref = getObj();
            ref.x += 5;
            calls.length + ',' + ref.x
        ").AsString.Should().Be("1,15");
    }

    [TestMethod]
    public void Compound_on_property_with_method_base()
    {
        // Cross-check with a method-returned base: the same object instance
        // must be used for both the read and the write.
        Eval(@"
            var calls = 0;
            var holder = { obj: {x: 1}, get: function() { calls++; return this.obj; } };
            holder.get().x += 10;
            holder.obj.x + ',' + calls
        ").AsString.Should().Be("11,1");
    }

    // -----------------------------------------------------------------
    //                 primitive conversion and comparisons
    // -----------------------------------------------------------------

    [TestMethod]
    public void Loose_equality_uses_ToPrimitive_with_default_hint()
    {
        Eval(@"
            var calls = 0;
            var o = { [Symbol.toPrimitive]: function(hint) {
                calls++;
                return hint === 'default' ? 1 : 0;
            } };
            (o == 1) + ',' + calls;
        ").AsString.Should().Be("true,1");
    }

    [TestMethod]
    public void Loose_equality_parses_hex_string_numbers()
        => Eval("255 == '0xff';").AsBool.Should().BeTrue();

    [TestMethod]
    public void Relational_comparison_coerces_left_operand_first_for_greater_than()
    {
        Eval(@"
            var log = '';
            var left = { valueOf: function() { log += 'L'; return 2; } };
            var right = { valueOf: function() { log += 'R'; return 1; } };
            (left > right) + ',' + log;
        ").AsString.Should().Be("true,LR");
    }

    [TestMethod]
    public void Relational_comparison_returns_false_for_undefined_result()
        => Eval("null >= undefined;").AsBool.Should().BeFalse();

    [TestMethod]
    public void Relational_comparison_coerces_boolean_when_compared_to_bigint()
        => Eval("(2n > true) + ',' + (0n < true);").AsString.Should().Be("true,true");

    [TestMethod]
    public void Relational_comparison_with_symbol_throws_type_error()
    {
        var act = () => Eval("1n > Symbol('x');");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Numeric_operator_ToNumeric_throws_before_rhs_coercion()
    {
        Eval(@"
            var log = '';
            var left = { valueOf: function() { log += 'L'; return Symbol('x'); } };
            var right = { valueOf: function() { log += 'R'; throw new Error('no'); } };
            var name = '';
            try { left & right; } catch (e) { name = e.name; }
            log + ',' + name;
        ").AsString.Should().Be("L,TypeError");
    }

    // -----------------------------------------------------------------
    //                    nullish property references
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-property-accessors", "13.3.2")]
    [SpecFact]
    public void Property_load_from_nullish_base_throws_type_error()
    {
        ((Action)(() => Eval("null.x;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        ((Action)(() => Eval("undefined.x;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-property-accessors", "13.3.3")]
    [SpecFact]
    public void Computed_property_load_from_nullish_base_throws_type_error()
    {
        ((Action)(() => Eval("null['x'];"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        ((Action)(() => Eval("undefined['x'];"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2")]
    [SpecFact]
    public void Property_store_to_nullish_base_throws_type_error_in_sloppy_mode()
    {
        ((Action)(() => Eval("var x = null; x.p = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        ((Action)(() => Eval("var x; x.p = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2")]
    [SpecFact]
    public void Computed_property_store_to_nullish_base_throws_type_error_in_sloppy_mode()
    {
        ((Action)(() => Eval("var x = null; x['p'] = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        ((Action)(() => Eval("var x; x['p'] = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-exponentiate", "6.1.6.1.3 Number::exponentiate")]
    [SpecFact]
    public void Exponent_of_unit_base_with_infinite_or_nan_exponent_is_nan()
        => Eval("[1 ** Infinity, (-1) ** -Infinity, (-1) ** Infinity, 1 ** NaN].join()")
            .AsString.Should().Be("NaN,NaN,NaN,NaN");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-putvalue", "6.2.5.6 PutValue")]
    [SpecFact]
    public void Property_store_on_a_primitive_uses_it_as_the_setter_receiver()
        => Eval("""
            var seen;
            Object.defineProperty(String.prototype, 'q', { set: function (v) { 'use strict'; seen = typeof this + v; } });
            'abc'.q = 1;
            seen;
            """).AsString.Should().Be("string1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-putvalue", "6.2.5.6 PutValue")]
    [SpecFact]
    public void Strict_property_store_on_a_primitive_throws_type_error()
    {
        ((Action)(() => Eval("'use strict'; 'abc'.p = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        ((Action)(() => Eval("'use strict'; Symbol().p = 1;"))).Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
        Eval("'abc'.p = 1; 'abc'.p === undefined").AsBool.Should().BeTrue();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-assignmenttargettype", "B.3.6 Runtime Errors for Function Call Assignment Targets")]
    [SpecFact]
    public void Sloppy_call_assignment_target_throws_reference_error_after_the_call()
    {
        foreach (var target in new[] { "f() = 1", "f() += 1", "f()++", "--f()", "for (f() in { a: 1 }) {}", "for (f() of [1]) {}" })
        {
            Eval("var calls = 0; function f() { calls++; } var r; try { " + target + "; } catch (e) { r = e.name; } r + calls")
                .AsString.Should().Be("ReferenceError1", target);
        }
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-assignmenttargettype", "13.15.1 Static Semantics: Early Errors")]
    [SpecFact]
    public void Strict_call_assignment_target_is_a_syntax_error()
    {
        foreach (var target in new[] { "f() = 1", "f()++", "for (f() in o) {}" })
        {
            var act = () => JsCompiler.CompileForEval(new JsParser("'use strict'; " + target).ParseProgram());
            act.Should().Throw<JsParseException>(target);
        }
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-toboolean", "7.1.2 ToBoolean")]
    [SpecFact]
    public void Function_locals_keep_operator_semantics_on_edge_values()
    {
        // Function locals, unlike globals, reach the interpreter's fused
        // local paths: a local tested by a jump, `x++` on a local, and a
        // Number operator on a local and a second local or literal.
        Eval("""
            (function () {
              var nan = NaN, nz = -0, one = 1, s = "1", m = -1, r = [];
              if (nan) r.push("nan");
              if (nz) r.push("nz");
              if (one) r.push("one");
              while (nan) { r.push("loop"); break; }
              s++;
              r.push(typeof s, s, nan < one, nan >= one, nz === 0, one !== nan);
              r.push(one - 2 >>> 0, m >>> 0, m << 31);
              return r.join();
            })()
            """).AsString.Should().Be("one,number,2,false,false,true,true,4294967295,4294967295,-2147483648");
    }

    // -----------------------------------------------------------------
    //                            Helpers
    // -----------------------------------------------------------------

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }

    private static JsValue EvalScript(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForScriptEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
