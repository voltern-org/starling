// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;

namespace Starling.Wasm.Tests.Core30;

[TestClass]
[TestCategory("Harness")]
public sealed class Core30HarnessTests
{
    [TestMethod]
    public void MultipleResultsRequireOrderArityAndType()
    {
        using var expected = JsonDocument.Parse("""
        [{"type":"i32","value":"1"},{"type":"i64","value":"2"},{"type":"i32","value":"3"}]
        """);
        var tuple = expected.RootElement;
        SpecValues.CheckResult(tuple, Value.I32(1), Value.I64(2), Value.I32(3));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(tuple, Value.I32(3), Value.I64(2), Value.I32(1)));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(tuple, Value.I32(1), Value.I32(2), Value.I32(3)));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(tuple, Value.I32(1), Value.I64(2)));
    }

    [TestMethod]
    public void NullReferenceHasATypeAndIsDistinctFromIdZero()
    {
        using var script = Fixtures.Open("ref_null.wast");
        var calls = script.RootElement.GetProperty("commands");
        var external = calls[4].GetProperty("expected");
        var function = calls[2].GetProperty("expected");
        SpecValues.CheckResult(external, Value.ExternRef(null));
        SpecValues.CheckResult(function, Value.FuncRef(null));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(external, Value.ExternRef(0)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(function, Value.ExternRef(null)));
        using var ids = JsonDocument.Parse("""[{"type":"externref","value":"0"},{"type":"externref","value":"42"}]""");
        SpecValues.CheckResult(ids.RootElement, Value.ExternRef(0), Value.ExternRef(42));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(ids.RootElement, Value.ExternRef(0), Value.ExternRef(43)));
    }

    [TestMethod]
    public void VectorBytesPackFromLowToHighAndKeepBothHalves()
    {
        var lanes = Enumerable.Range(0, 16).Select(i => i.ToString()).ToArray();
        var vector = JsonSerializer.SerializeToElement(new[] { new { type = "v128", lane_type = "i8", value = lanes } });
        var value = Value.V128(0x0706_0504_0302_0100, 0x0F0E_0D0C_0B0A_0908);
        Assert.AreEqual(value, SpecValues.ReadValue(vector[0]));
        SpecValues.CheckResult(vector, value);
        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(vector, Value.V128(value.Bits, value.HighBits ^ (1UL << 56))));
        Assert.Contains("lane 15", error.Message);
    }

    [TestMethod]
    public void VectorFloatPatternsAreCheckedPerLane()
    {
        using var expected = JsonDocument.Parse("""
        [{"type":"v128","lane_type":"f32","value":["nan:canonical","nan:arithmetic","2147483648","0"]}]
        """);
        var lanes = expected.RootElement;
        var good = Value.V128(0x7FC0_0001_FFC0_0000, 0x0000_0000_8000_0000);
        SpecValues.CheckResult(lanes, good);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(lanes, Value.V128(good.Bits | 1, good.HighBits)));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(lanes, Value.V128(0x7F80_0001_FFC0_0000, good.HighBits)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(lanes, Value.V128(good.Bits, 0)));
    }

    [TestMethod]
    public void VectorsRetainAllSixtyFourBitsPerLane()
    {
        using var expected = JsonDocument.Parse("""
        [{"type":"v128","lane_type":"i64","value":["18446744073709551615","9223372036854775808"]}]
        """);
        var value = Value.V128(ulong.MaxValue, 1UL << 63);
        Assert.AreEqual(value, SpecValues.ReadValue(expected.RootElement[0]));
        SpecValues.CheckResult(expected.RootElement, value);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpecValues.CheckResult(expected.RootElement, Value.V128(value.HighBits, value.Bits)));
    }

    [TestMethod]
    public void TableBoundsTrapDuringInitializationIsDistinctFromALinkFailure()
    {
        var command = JsonSerializer.SerializeToElement(new
        {
            type = "assert_uninstantiable",
            text = "out of bounds table access"
        });
        ScriptRunner.CheckFailure(command, () =>
            throw new WasmFailure(FailureKind.InstantiationTrap, Trap.TableBounds));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckFailure(command, () =>
            throw new WasmFailure(FailureKind.Unlinkable)));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckFailure(command, () =>
            throw new WasmFailure(FailureKind.InstantiationTrap, Trap.MemoryBounds)));
    }

    [TestMethod]
    public void RelaxedSimdAcceptsWholeAlternativesOnly()
    {
        using var doc = JsonDocument.Parse("""
        [{"type":"either","values":[
            {"type":"v128","lane_type":"i64","value":["-1","2"]},
            {"type":"v128","lane_type":"i64","value":["3","4"]}]}]
        """);
        var expected = doc.RootElement;
        SpecValues.CheckResult(expected, Value.V128(ulong.MaxValue, 2));
        SpecValues.CheckResult(expected, Value.V128(3, 4));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(expected, Value.V128(3, 2)));
    }

    [TestMethod]
    public void EveryRelaxedAlternativeMatchesIndependently()
    {
        int count = 0;
        foreach (string file in Fixtures.Scripts.Where(s => s.StartsWith("relaxed-simd/")))
        {
            using var doc = Fixtures.Open(file);
            foreach (var step in doc.RootElement.GetProperty("commands").EnumerateArray())
            {
                if (step.String("type") != "assert_return")
                {
                    continue;
                }

                var expected = step.GetProperty("expected");
                if (expected.GetArrayLength() != 1 || expected[0].String("type") != "either")
                {
                    continue;
                }

                foreach (var option in expected[0].GetProperty("values").EnumerateArray())
                {
                    SpecValues.CheckResult(expected, SpecValues.ExampleResult(option));
                    count++;
                }
            }
        }
        Assert.AreEqual(92, count);
    }

    [TestMethod]
    public void GcPatternsRequireTheCorrectReferenceFamily()
    {
        using var doc = JsonDocument.Parse("""[{"type":"eqref"}]""");
        var eq = doc.RootElement;
        SpecValues.CheckResult(eq, Value.I31Ref(0));
        SpecValues.CheckResult(eq, Value.StructRef(1));
        SpecValues.CheckResult(eq, Value.ArrayRef(2));
        foreach (var invalid in new[] { Value.AnyRef(null), Value.AnyRef(0), Value.ExternRef(0), Value.FuncRef(1) })
        {
            Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(eq, invalid));
        }

        using var host = JsonDocument.Parse("""[{"type":"anyref","value":"0"}]""");
        SpecValues.CheckResult(host.RootElement, Value.AnyRef(0));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(host.RootElement, Value.ExternRef(0)));
    }

    [TestMethod]
    public void GenericAndTypedNullsAreDistinctPatterns()
    {
        using var generic = JsonDocument.Parse("""[{"type":"refnull"}]""");
        using var exn = JsonDocument.Parse("""[{"type":"nullexnref"}]""");
        SpecValues.CheckResult(generic.RootElement, Value.FuncRef(null));
        SpecValues.CheckResult(generic.RootElement, Value.ExnRef(null));
        SpecValues.CheckResult(exn.RootElement, Value.ExnRef(null));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(exn.RootElement, Value.FuncRef(null)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(generic.RootElement, Value.ExnRef(0)));
    }

    [TestMethod]
    public void GuestExceptionsCannotBeSatisfiedByTraps()
    {
        var command = JsonSerializer.SerializeToElement(new { type = "assert_exception" });
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckFailure(command, () =>
            throw new WasmFailure(FailureKind.Trap, Trap.Unreachable)));
    }
}
