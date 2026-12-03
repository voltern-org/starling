// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Tests.Runtime;

/// <summary>The realm-aware coercions in <see cref="AbstractOperations"/> run
/// ToPrimitive on objects and throw realm errors, unlike the VM-less static
/// <see cref="JsValue.ToNumber"/>.</summary>
[TestClass]
public class CoercionOperationsTests
{
    private static (JsRealm Realm, JsValue Value) Eval(string src)
    {
        var runtime = new JsRuntime();
        var chunk = JsCompiler.CompileForEval(new JsParser(src).ParseProgram());
        return (runtime.Realm, new JsVm(runtime).Run(chunk));
    }

    [TestMethod]
    public void ToNumber_calls_valueOf_before_toString()
    {
        var (realm, obj) = Eval("({ valueOf() { return 7; }, toString() { return '9'; } })");
        AbstractOperations.ToNumber(realm, obj).Should().Be(7);
        JsValue.ToNumber(obj).Should().Be(double.NaN, "the static host coercion keeps its behavior");
    }

    [TestMethod]
    public void ToNumber_throws_TypeError_for_Symbol_and_BigInt()
    {
        var (realm, sym) = Eval("Symbol('s')");
        var act = () => AbstractOperations.ToNumber(realm, sym);
        act.Should().Throw<JsThrow>().Which.Value.AsObject.GetPrototypeOf().Should().BeSameAs(realm.TypeErrorPrototype);
        var big = () => AbstractOperations.ToNumber(realm, Eval("10n").Value);
        big.Should().Throw<JsThrow>().Which.Value.AsObject.GetPrototypeOf().Should().BeSameAs(realm.TypeErrorPrototype);
    }

    [TestMethod]
    [DataRow("  12.5\n", 12.5)]
    [DataRow("\u00A0\uFEFF\u2028-Infinity\u2029", double.NegativeInfinity)]
    [DataRow("INFINITY", double.NaN)]
    [DataRow("0B101", 5d)]
    [DataRow("0o17", 15d)]
    [DataRow("-0x10", double.NaN)]
    [DataRow("0x", double.NaN)]
    [DataRow("1_000", double.NaN)]
    [DataRow(".5e1", 5d)]
    [DataRow("5.", 5d)]
    [DataRow("1e", double.NaN)]
    [DataRow("\u0085 1", double.NaN)]
    [DataRow("\u001C1", double.NaN)]
    [DataRow("", 0d)]
    public void StringToNumber_follows_the_StringNumericLiteral_grammar(string text, double expected)
        => AbstractOperations.StringToNumber(text).Should().Be(expected);

    [TestMethod]
    public void StringToNumber_rounds_long_hex_to_nearest_even()
    {
        // 2^53 + 1 is a tie between 2^53 and 2^53 + 2; ties go to the even 2^53.
        AbstractOperations.StringToNumber("0x20000000000001").Should().Be(9007199254740992d);
        // 2^53 + 3 is a tie between 2^53 + 2 and 2^53 + 4; the even mantissa is 2^53 + 4.
        AbstractOperations.StringToNumber("0x20000000000003").Should().Be(9007199254740996d);
        // Just above the tie rounds up.
        AbstractOperations.StringToNumber("0x200000000000010001").Should().Be(Math.ScaleB(0x20000000000002, 16));
    }

    [TestMethod]
    public void ToIndex_rejects_negative_and_too_large_values()
    {
        var (realm, obj) = Eval("({ valueOf() { return 3.9; } })");
        AbstractOperations.ToIndex(realm, obj).Should().Be(3);
        AbstractOperations.ToIndex(realm, JsValue.Undefined).Should().Be(0);
        AbstractOperations.ToIndex(realm, JsValue.Number(-0.9)).Should().Be(0);
        var negative = () => AbstractOperations.ToIndex(realm, JsValue.Number(-1));
        negative.Should().Throw<JsThrow>().Which.Value.AsObject.GetPrototypeOf().Should().BeSameAs(realm.RangeErrorPrototype);
        var large = () => AbstractOperations.ToIndex(realm, JsValue.Number(9007199254740992d));
        large.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void ToIntegerOrInfinity_ToLength_and_ToInt32_use_ToPrimitive()
    {
        var (realm, obj) = Eval("({ [Symbol.toPrimitive](hint) { return hint === 'number' ? '-4294967297.5' : 'x'; } })");
        AbstractOperations.ToIntegerOrInfinity(realm, obj).Should().Be(-4294967297d);
        AbstractOperations.ToLength(realm, obj).Should().Be(0);
        AbstractOperations.ToInt32(realm, obj).Should().Be(-1);
        AbstractOperations.ToUint32(realm, obj).Should().Be(uint.MaxValue);
        AbstractOperations.ToIntegerOrInfinity(realm, JsValue.Number(double.NaN)).Should().Be(0);
        AbstractOperations.ToLength(realm, JsValue.Number(double.PositiveInfinity)).Should().Be(9007199254740991L);
    }

    [TestMethod]
    public void ToStringJs_with_realm_uses_toString_first_and_rejects_Symbol()
    {
        var (realm, obj) = Eval("({ valueOf() { return 1; }, toString() { return 'two'; } })");
        AbstractOperations.ToStringJs(realm, obj).Should().Be("two");
        var act = () => AbstractOperations.ToStringJs(realm, Eval("Symbol()").Value);
        act.Should().Throw<JsThrow>();
    }
}
