using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// Tests for update expressions (++ / --) applied to member-expression
/// targets: <c>obj.x++</c>, <c>++obj.x</c>, <c>obj[k]++</c>, etc.
/// ECMAScript §13.4 Update Expressions.
/// </summary>
[TestClass]
public class JsMemberUpdateTests
{
    // -----------------------------------------------------------------
    //  Non-computed (obj.name++)
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Postfix_increment_named_returns_old_value()
    {
        // r = old value (5), p.n becomes 6
        Eval("var p={n:5}; var r=p.n++; r").AsNumber.Should().Be(5);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Postfix_increment_named_mutates_property()
    {
        Eval("var o={x:1}; o.x++; o.x").AsNumber.Should().Be(2);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-prefix-increment-operator", "13.4.2 Prefix Increment Operator")]
    [SpecFact]
    public void Prefix_increment_named_returns_new_value()
    {
        // s = new value (6), q.n becomes 6
        Eval("var q={n:5}; var s=++q.n; s").AsNumber.Should().Be(6);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-prefix-increment-operator", "13.4.2 Prefix Increment Operator")]
    [SpecFact]
    public void Prefix_increment_named_mutates_property()
    {
        Eval("var q={n:5}; ++q.n; q.n").AsNumber.Should().Be(6);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-decrement-operator", "13.4.5 Postfix Decrement Operator")]
    [SpecFact]
    public void Postfix_decrement_named_returns_old_value()
    {
        Eval("var o={x:3}; var r=o.x--; r").AsNumber.Should().Be(3);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-decrement-operator", "13.4.5 Postfix Decrement Operator")]
    [SpecFact]
    public void Postfix_decrement_named_mutates_property()
    {
        Eval("var o={x:3}; o.x--; o.x").AsNumber.Should().Be(2);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-prefix-decrement-operator", "13.4.3 Prefix Decrement Operator")]
    [SpecFact]
    public void Prefix_decrement_named_returns_new_value()
    {
        Eval("var o={x:3}; var r=--o.x; r").AsNumber.Should().Be(2);
    }

    // -----------------------------------------------------------------
    //  Computed (obj[k]++)
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Postfix_increment_computed_returns_old_value()
    {
        Eval("var a=[5]; var r=a[0]++; r").AsNumber.Should().Be(5);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Postfix_increment_computed_mutates_element()
    {
        Eval("var a=[5]; a[0]++; a[0]").AsNumber.Should().Be(6);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-prefix-increment-operator", "13.4.2 Prefix Increment Operator")]
    [SpecFact]
    public void Prefix_increment_computed_returns_new_value()
    {
        Eval("var a=[5]; var r=++a[0]; r").AsNumber.Should().Be(6);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-prefix-decrement-operator", "13.4.3 Prefix Decrement Operator")]
    [SpecFact]
    public void Prefix_decrement_computed_returns_new_value()
    {
        Eval("var a=[5]; var r=--a[0]; r").AsNumber.Should().Be(4);
    }

    // -----------------------------------------------------------------
    //  Key expression evaluated exactly once (§13.4, ref evaluation)
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Computed_key_side_effect_executed_once()
    {
        // The key expression (a function call that increments `i`) must be
        // evaluated exactly once even though we need it for both the read
        // and the write.
        Eval(@"
            var i = 0;
            var f = function() { i++; return 0; };
            var a = [10];
            a[f()]++;
            i + ',' + a[0]
        ").AsString.Should().Be("1,11");
    }

    // -----------------------------------------------------------------
    //  Combined repro: o.x===2, a[0]===6, r===5 (postfix), p.n===6
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Combined_member_update_repro()
    {
        Eval(@"
            var o={x:1}; o.x++;
            var a=[5]; a[0]++;
            var p={n:5}; var r=p.n++;
            var q={n:5}; var s=++q.n;
            o.x + ',' + a[0] + ',' + r + ',' + p.n + ',' + s + ',' + q.n
        ").AsString.Should().Be("2,6,5,6,6,6");
    }

    // -----------------------------------------------------------------
    //  String-to-number coercion (ToNumber on the old value, §7.1.4)
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Named_update_coerces_string_value_to_number()
    {
        // "5" (string) + 1 → 6 (number), not "51" (concatenation)
        Eval("var o={x:'5'}; o.x++; o.x").AsNumber.Should().Be(6);
    }

    // -----------------------------------------------------------------
    //  Statement-form stack is balanced (no extra value left)
    // -----------------------------------------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.4 Postfix Increment Operator")]
    [SpecFact]
    public void Named_update_as_statement_leaves_correct_final_value()
    {
        // Confirm the script ends cleanly and the final value read is right.
        Eval("var o={x:1}; o.x++; o.x++; o.x").AsNumber.Should().Be(3);
    }

    // -----------------------------------------------------------------
    //  Identifier targets: ToNumeric, then Number::add or BigInt::add
    // -----------------------------------------------------------------

    // Runs the same updates on a global, a function local and a closure
    // upvalue. Each entry is "typeof result + result / typeof binding + binding".
    private const string IdentifierUpdates = """
        function updates(get, set) {
            var out = [];
            function step(initial, op) {
                set(initial);
                var r = op();
                out.push(typeof r + ' ' + String(r) + '/' + typeof get() + ' ' + String(get()));
            }
            return { step: step, out: out };
        }
        """;

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-postfix-increment-operator", "13.4.2 Postfix Increment Operator")]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-prefix-increment-operator", "13.4.4 Prefix Increment Operator")]
    [TestMethod]
    public void Identifier_update_coerces_old_value_with_ToNumeric()
    {
        // A string must not concatenate ("1" + 1 is "11"), and the postfix
        // result is the coerced old value, not the original string.
        const string body = """
            step("1", function () { return x++; });
            step("1", function () { return ++x; });
            step("5", function () { return x--; });
            step("5", function () { return --x; });
            step(true, function () { return x++; });
            step(null, function () { return x--; });
            step({ valueOf: function () { return 1; } }, function () { return x++; });
            step(1n, function () { return x++; });
            step(1n, function () { return --x; });
            """;
        const string expected =
            "number 1/number 2|number 2/number 2|number 5/number 4|number 4/number 4|" +
            "number 1/number 2|number 0/number -1|number 1/number 2|" +
            "bigint 1/bigint 2|bigint 0/bigint 0";

        var global = Eval(IdentifierUpdates + """
            var x;
            var t = updates(function () { return x; }, function (v) { x = v; });
            var step = t.step;
            """ + body + "t.out.join('|');");
        global.AsString.Should().Be(expected);

        var upvalue = Eval(IdentifierUpdates + """
            (function () {
            var x;
            var t = updates(function () { return x; }, function (v) { x = v; });
            var step = t.step;
            """ + body + "return t.out.join('|'); })();");
        upvalue.AsString.Should().Be(expected);

        var local = Eval("""
            (function () {
                var out = [];
                var x = "1"; var r = x++; out.push(typeof r + r + typeof x + x);
                x = "1"; r = ++x; out.push(typeof r + r + typeof x + x);
                x = 1n; r = x--; out.push(typeof r + r + typeof x + x);
                return out.join('|');
            })();
            """);
        local.AsString.Should().Be("number1number2|number2number2|bigint1bigint0");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-postfix-increment-operator", "13.4.2 Postfix Increment Operator")]
    [TestMethod]
    public void Member_update_coerces_with_ToNumeric_and_supports_BigInt()
        => Eval("""
            var o = { a: 1n, b: "1" };
            var r1 = o.a++; var r2 = ++o['a']; var r3 = o.b--;
            [typeof r1, r1, o.a, typeof r3, r3, o.b, r2].join();
            """).AsString.Should().Be("bigint,1,3,number,1,0,3");

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-postfix-increment-operator", "13.4.2 Postfix Increment Operator")]
    [TestMethod]
    public void Computed_member_update_coerces_key_once()
        // Test262 S11.3.1_A6_T3 shape: ToPropertyKey runs once for the read
        // and the write.
        => Eval("""
            var count = 0;
            var key = { toString: function () { count++; return 'k'; } };
            var base = { k: 1 };
            base[key]++; ++base[key]; base[key]--; --base[key];
            count + ':' + base.k;
            """).AsString.Should().Be("4:1");

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-postfix-increment-operator", "13.4.2 Postfix Increment Operator")]
    [TestMethod]
    public void With_update_writes_to_once_resolved_reference()
        // Test262 S11.3.1_A5_T1 shape: the getter deletes the binding while it
        // is read; the write still lands on the with object.
        => Eval("""
            var x = 0;
            function scope() { return { get x() { delete this.x; return 2; } }; }
            var a = scope(), b = scope(), c = scope(), d = scope();
            with (a) { x++; }
            with (b) { ++x; }
            with (c) { x--; }
            with (d) { --x; }
            [a.x, b.x, c.x, d.x].join() + ':' + x;
            """).AsString.Should().Be("3,3,1,1:0");

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-object-environment-records-setmutablebinding-n-v-s", "9.1.1.2.5 SetMutableBinding")]
    [TestMethod]
    public void Strict_with_update_of_deleted_binding_throws_ReferenceError()
        // Test262 operator-x-postfix-increment-calls-putvalue-lhs-newvalue shape.
        => Eval("""
            var scope = { get x() { delete this.x; return 2; } };
            var r;
            with (scope) {
                r = (function () {
                    "use strict";
                    try { x++; return 'no throw'; } catch (e) { return e.constructor.name; }
                })();
            }
            r + ':' + ('x' in scope);
            """).AsString.Should().Be("ReferenceError:false");

    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-function-definitions-runtime-semantics-evaluation", "15.2.6 Runtime Semantics: Evaluation")]
    [TestMethod]
    public void Sloppy_update_of_function_expression_name_is_ignored()
        => Eval("""
            var f = function g() { g++; --g; return typeof g; };
            f();
            """).AsString.Should().Be("function");

    // -----------------------------------------------------------------
    //  Helpers
    // -----------------------------------------------------------------

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
