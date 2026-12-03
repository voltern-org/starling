// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

[TestClass]
public class CoercionOperationsTests
{
    private const string ToNumberUrl = "https://tc39.es/ecma262/#sec-tonumber";

    private static JsValue Eval(string src)
    {
        var chunk = JsCompiler.CompileForEval(new JsParser(src).ParseProgram());
        return new JsVm(new JsRuntime()).Run(chunk);
    }

    [Spec("ecma262", ToNumberUrl, "7.1.4 ToNumber")]
    [SpecFact]
    public void Native_functions_run_valueOf_before_toString()
    {
        Eval("Math.sqrt({ valueOf() { return 4; }, toString() { return '9'; } })").AsNumber.Should().Be(2);
        Eval("Math.max({ valueOf() { return 7; } }, 1)").AsNumber.Should().Be(7);
        Eval("isNaN({ valueOf() { return 1; } })").AsBool.Should().BeFalse();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-parseint-string-radix", "19.2.5 parseInt")]
    [SpecFact]
    public void ParseInt_and_escape_run_toString_before_valueOf()
    {
        Eval("parseInt({ toString() { return '42'; }, valueOf() { return 1; } })").AsNumber.Should().Be(42);
        Eval("parseFloat({ toString() { return '4.5'; } })").AsNumber.Should().Be(4.5);
        Eval("escape({ toString() { return 'a b'; } })").AsString.Should().Be("a%20b");
    }

    [Spec("ecma262", ToNumberUrl, "7.1.4 ToNumber")]
    [SpecFact]
    public void Symbol_and_BigInt_arguments_throw_TypeError()
    {
        Eval("try { Math.sqrt(Symbol()); 'none' } catch (e) { e instanceof TypeError }").AsBool.Should().BeTrue();
        Eval("try { isFinite(1n); 'none' } catch (e) { e instanceof TypeError }").AsBool.Should().BeTrue();
        Eval("try { escape(Symbol()); 'none' } catch (e) { e instanceof TypeError }").AsBool.Should().BeTrue();
    }

    [Spec("ecma262", ToNumberUrl, "7.1.4 ToNumber")]
    [SpecFact]
    public void Built_ins_in_other_files_coerce_with_ToPrimitive_and_reject_Symbol()
    {
        Eval("""
            const results = [];
            try { [1].values().take(Symbol()); results.push('none'); } catch (e) { results.push(e instanceof TypeError && e.message); }
            results.push(String(Array.from([5, 6, 7].values().take({ valueOf() { return 2; } }))));
            results.push(Math.max.apply(null, { length: { valueOf() { return 2; } }, 0: 4, 1: 9 }));
            results.join('|')
            """).AsString.Should().Be("Cannot convert a Symbol value to a number|5,6|9");
    }

    [Spec("ecma262", ToNumberUrl, "7.1.4 ToNumber")]
    [SpecFact]
    public void Built_ins_that_need_a_Number_reject_a_BigInt()
    {
        Eval("""
            const results = [];
            const tries = [
                () => Math.max.apply(null, { length: 1n }),
                () => [1].values().take(1n),
                () => new Intl.NumberFormat('en', { minimumFractionDigits: 1n }),
                () => new Intl.DateTimeFormat('en').format(1n),
            ];
            for (const f of tries) {
                try { f(); results.push('none'); } catch (e) { results.push(e instanceof TypeError); }
            }
            results.join()
            """).AsString.Should().Be("true,true,true,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-stringtonumber", "7.1.4.1.1 StringToNumber")]
    [SpecFact]
    [DataRow("'  12.5\\n'", 12.5)]
    [DataRow("'\\u00A0\\uFEFF\\u2028-Infinity\\u2029'", double.NegativeInfinity)]
    [DataRow("'INFINITY'", double.NaN)]
    [DataRow("'0B101'", 5d)]
    [DataRow("'0o17'", 15d)]
    [DataRow("'-0x10'", double.NaN)]
    [DataRow("'0x'", double.NaN)]
    [DataRow("'1_000'", double.NaN)]
    [DataRow("'.5e1'", 5d)]
    [DataRow("'1e'", double.NaN)]
    [DataRow("'\\u0085 1'", double.NaN)]
    [DataRow("'0x20000000000001'", 9007199254740992d)]
    [DataRow("'0x20000000000003'", 9007199254740996d)]
    public void Number_of_a_string_follows_the_StringNumericLiteral_grammar(string literal, double expected)
        => Eval($"Number({literal})").AsNumber.Should().Be(expected);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-tonumeric", "7.1.3 ToNumeric")]
    [SpecFact]
    public void Arithmetic_on_an_object_converts_its_primitive_string_with_StringToNumber()
    {
        Eval("({ valueOf() { return ' 12 '; } }) * 2").AsNumber.Should().Be(24);
        Eval("({ valueOf() { return 'INFINITY'; } }) * 1").AsNumber.Should().Be(double.NaN);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-tostring", "7.1.17 ToString")]
    [SpecFact]
    public void A_call_from_another_realm_throws_the_callee_realms_TypeError()
    {
        var host = new JsRuntime();
        var other = new JsRuntime();
        host.SetGlobal("otherParseInt", other.GetGlobal("parseInt"));
        host.SetGlobal("otherEscape", other.GetGlobal("escape"));
        host.SetGlobal("OtherTypeError", other.GetGlobal("TypeError"));
        var chunk = JsCompiler.CompileForEval(new JsParser("""
            const results = [];
            for (const f of [otherParseInt, otherEscape]) {
                try { f(Symbol()); results.push('none'); } catch (e) { results.push(e instanceof OtherTypeError); }
            }
            results.join()
            """).ParseProgram());
        new JsVm(host).Run(chunk).AsString.Should().Be("true,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarytoprimitive", "7.1.1.1 OrdinaryToPrimitive")]
    [SpecFact]
    public void A_failed_ToPrimitive_from_another_realm_throws_that_realms_TypeError()
    {
        var host = new JsRuntime();
        var other = new JsRuntime();
        host.SetGlobal("otherAbs", other.GetGlobal("Math").AsObject.Get("abs"));
        host.SetGlobal("otherParseInt", other.GetGlobal("parseInt"));
        host.SetGlobal("OtherTypeError", other.GetGlobal("TypeError"));
        var chunk = JsCompiler.CompileForEval(new JsParser("""
            const noPrimitive = { valueOf() { return {}; }, toString() { return {}; } };
            const results = [];
            for (const f of [otherAbs, otherParseInt]) {
                try { f(noPrimitive); results.push('none'); } catch (e) { results.push(e instanceof OtherTypeError); }
            }
            results.push(otherAbs({ valueOf() { return -3; } }));
            results.join()
            """).ParseProgram());
        new JsVm(host).Run(chunk).AsString.Should().Be("true,true,3");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-number-constructor-number-value", "21.1.1.1 Number ( value )")]
    [SpecFact]
    public void Number_of_a_BigInt_rounds_to_the_nearest_double()
    {
        Eval("Number(8692288669465520373761n)").AsNumber.Should().Be(8.692288669465521e21);
        Eval("Number(BigInt('8692288669465520373761')) === 8692288669465520373761").AsBool.Should().BeTrue();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getmethod", "7.3.10 GetMethod")]
    [SpecFact]
    public void GetMethod_reads_a_primitive_method_through_its_wrapper_prototype()
    {
        Eval("""
            Object.defineProperty(Number.prototype, Symbol.iterator, {
                configurable: true,
                get() { 'use strict'; return typeof this === 'number' ? function* () { yield 7; yield 8; } : undefined; },
            });
            String(Array.from(Uint8Array.from(5)))
            """).AsString.Should().Be("7,8");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-tointegerorinfinity", "7.1.5 ToIntegerOrInfinity")]
    [SpecFact]
    public void IntegerOrInfinity_returns_positive_zero_between_minus_one_and_zero()
    {
        double.IsNegative(AbstractOperations.IntegerOrInfinity(-0.5)).Should().BeFalse();
        double.IsNegative(AbstractOperations.IntegerOrInfinity(-0.0)).Should().BeFalse();
        AbstractOperations.IntegerOrInfinity(-1.5).Should().Be(-1);
        AbstractOperations.IntegerOrInfinity(double.NegativeInfinity).Should().Be(double.NegativeInfinity);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-toindex", "7.1.22 ToIndex")]
    [SpecFact]
    public void ToIndex_rejects_negative_and_too_large_values()
    {
        var runtime = new JsRuntime();
        var realm = runtime.Realm;
        var obj = new JsVm(runtime).Run(JsCompiler.CompileForEval(new JsParser("({ valueOf() { return 3.9; } })").ParseProgram()));
        AbstractOperations.ToIndex(realm, obj).Should().Be(3);
        AbstractOperations.ToIndex(realm, JsValue.Undefined).Should().Be(0);
        AbstractOperations.ToIndex(realm, JsValue.Number(-0.9)).Should().Be(0);
        var negative = () => AbstractOperations.ToIndex(realm, JsValue.Number(-1));
        negative.Should().Throw<JsThrow>().Which.Value.AsObject.GetPrototypeOf().Should().BeSameAs(realm.RangeErrorPrototype);
        var large = () => AbstractOperations.ToIndex(realm, JsValue.Number(9007199254740992d));
        large.Should().Throw<JsThrow>();
    }
}
