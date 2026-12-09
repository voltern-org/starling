// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text.Json;

namespace Starling.Wasm.Tests.Core10;

[TestClass]
[TestCategory("Harness")]
public sealed class HarnessTests
{
    [TestMethod]
    public void AllTaggedFixturesArePresentAndClassified()
    {
        using var archive = File.OpenRead(Fixtures.ArchivePath);
        Assert.AreEqual("EB968A9DFCB4097E4B8CB53204BAD22BF6A9E908546AB8D85AF1CF4A1487D94B",
            Convert.ToHexString(SHA256.HashData(archive)));
        Assert.AreEqual(73, Fixtures.Scripts.Count());
        Assert.AreEqual(71, Core10Tests.Scripts().Count());
        int binary = 0, text = 0, commands = 0, patterns = 0;
        foreach (var script in Fixtures.Scripts)
        {
            using var doc = Fixtures.Open(script);
            Assert.AreEqual(script, doc.RootElement.String("source_filename"));
            Assert.IsTrue(Fixtures.Read("original/" + script).Length > 0);
            foreach (var command in doc.RootElement.GetProperty("commands").EnumerateArray())
            {
                commands++;
                if (command.Optional("filename") is string file)
                {
                    _ = Fixtures.Read(file);
                }

                string type = command.String("type");
                if (Fixtures.IsText(command))
                {
                    Assert.AreEqual("assert_malformed", type);
                    text++;
                    continue;
                }
                if (type.StartsWith("assert_", StringComparison.Ordinal))
                {
                    binary++;
                }

                if (command.TryGetProperty("action", out var action))
                {
                    _ = action.String("field");
                    if (action.String("type") == "invoke")
                    {
                        foreach (var arg in action.GetProperty("args").EnumerateArray())
                        {
                            _ = ScriptRunner.ReadValue(arg);
                        }
                    }
                    else
                    {
                        Assert.AreEqual("get", action.String("type"));
                    }
                }
                if (type == "assert_return")
                {
                    var expected = command.GetProperty("expected");
                    Assert.IsInRange(0, 1, expected.GetArrayLength());
                    foreach (var item in expected.EnumerateArray())
                    {
                        if (item.String("value") is "nan:canonical" or "nan:arithmetic")
                        {
                            patterns++;
                        }
                        else
                        {
                            _ = ScriptRunner.ReadValue(item);
                        }
                    }
                }
                else if (type is "assert_trap" or "assert_uninstantiable")
                {
                    _ = ScriptRunner.ReadTrap(command.String("text"));
                }
                else
                {
                    Assert.IsTrue(type is "assert_invalid" or "assert_malformed" or "assert_exhaustion"
                        or "assert_unlinkable" or "module" or "register" or "action", type);
                }
            }
        }
        Assert.AreEqual(19_270, commands);
        Assert.AreEqual(18_008, binary);
        Assert.AreEqual(430, text);
        Assert.AreEqual(1_894, patterns);
    }

    [TestMethod]
    public void ForwardInvocationsAreInOrderAndUseOneInstance()
    {
        using var store = new RecordingStore();
        var result = ScriptRunner.Run("forward.wast", store);
        Assert.AreEqual(new RunTotals(5, 4, 0), result);
        CollectionAssert.AreEqual(new[] { "even(13)", "even(20)", "odd(13)", "odd(20)" }, store.Calls);
        Assert.AreEqual(1, store.Instances);
    }

    [TestMethod]
    public void IncorrectResultReportsOriginalLineAndExport()
    {
        using var store = new RecordingStore { CorruptFirstResult = true };
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.Run("forward.wast", store));
        Assert.Contains("forward.wast:17 assert_return even", failure.Message);
        Assert.ContainsSingle(store.Calls);
    }

    [TestMethod]
    public void RegisterAndGetUseTheNamedInstanceWithoutReplacingTheCurrentInstance()
    {
        using var store = new RecordingStore();
        var runner = new ScriptRunner(store);
        using var steps = JsonDocument.Parse("""
        [
          {"type":"module","filename":"forward.0.wasm","name":"$first"},
          {"type":"module","filename":"forward.0.wasm","name":"$second"},
          {"type":"register","as":"shared","name":"$first"},
          {"type":"assert_return","action":{"type":"get","module":"$first","field":"x"},
           "expected":[{"type":"i32","value":"1"}]},
          {"type":"assert_return","action":{"type":"get","field":"x"},
           "expected":[{"type":"i32","value":"2"}]}
        ]
        """);
        foreach (var step in steps.RootElement.EnumerateArray())
        {
            runner.Execute(step);
        }

        Assert.AreEqual(Value.I32(1), store.Registered["shared"].GetGlobal("x"));
    }

    [TestMethod]
    [DataRow("assert_malformed", FailureKind.Malformed)]
    [DataRow("assert_invalid", FailureKind.Invalid)]
    [DataRow("assert_unlinkable", FailureKind.Unlinkable)]
    [DataRow("assert_uninstantiable", FailureKind.InstantiationTrap)]
    [DataRow("assert_trap", FailureKind.Trap)]
    [DataRow("assert_exhaustion", FailureKind.Exhaustion)]
    public void NegativeAssertionsRequireTheCorrectPhase(string type, FailureKind expected)
    {
        var command = JsonSerializer.SerializeToElement(new { type, text = "unreachable" });
        Trap? reason = expected is FailureKind.Trap or FailureKind.InstantiationTrap ? Trap.Unreachable : null;
        ScriptRunner.CheckFailure(command, () => throw new WasmFailure(expected, reason));
        var wrong = expected == FailureKind.Invalid ? FailureKind.Malformed : FailureKind.Invalid;
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ScriptRunner.CheckFailure(command, () => throw new WasmFailure(wrong)));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckFailure(command, () => { }));
        Assert.ThrowsExactly<IndexOutOfRangeException>(() =>
            ScriptRunner.CheckFailure(command, () => throw new IndexOutOfRangeException()));
        if (reason.HasValue)
        {
            Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptRunner.CheckFailure(command, () => throw new WasmFailure(expected, Trap.DivideByZero)));
        }
    }

    [TestMethod]
    public void ExactResultsPreserveSignedZeroTypeWidthAndArity()
    {
        using var zero = JsonDocument.Parse("""[{"type":"f32","value":"2147483648"}]""");
        ScriptRunner.CheckResult(zero.RootElement, Value.F32(-0.0f));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(zero.RootElement, Value.F32(0)));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(zero.RootElement, Value.I32(int.MinValue)));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(zero.RootElement, null));
        using var empty = JsonDocument.Parse("[]");
        ScriptRunner.CheckResult(empty.RootElement, null);
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(empty.RootElement, Value.I32(0)));
        using var unsigned = JsonDocument.Parse("""[{"type":"i64","value":"18446744073709551615"}]""");
        ScriptRunner.CheckResult(unsigned.RootElement, Value.I64(-1));
    }

    [TestMethod]
    [DataRow("f32", ValueTypeCode.F32, 0xFFC0_0000UL, 0x7FC0_0001UL, 0x7F80_0011UL)]
    [DataRow("f64", ValueTypeCode.F64, 0xFFF8_0000_0000_0000UL, 0x7FF8_0000_0000_0001UL, 0x7FF0_0000_0000_0011UL)]
    public void NaNClassesRespectQuietBitsAndPayloads(string type, ValueTypeCode code,
        ulong canonicalBits, ulong otherQuietBits, ulong signalingBits)
    {
        var canonical = JsonSerializer.SerializeToElement(new[] { new { type, value = "nan:canonical" } });
        var arithmetic = JsonSerializer.SerializeToElement(new[] { new { type, value = "nan:arithmetic" } });
        ScriptRunner.CheckResult(canonical, new Value(code, canonicalBits));
        ScriptRunner.CheckResult(arithmetic, new Value(code, canonicalBits));
        ScriptRunner.CheckResult(arithmetic, new Value(code, otherQuietBits));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(canonical, new Value(code, otherQuietBits)));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptRunner.CheckResult(arithmetic, new Value(code, signalingBits)));
    }

    // A test double for the runner only. It never participates in Core10Tests.
    private sealed class RecordingStore : IWasmStore
    {
        public int Instances { get; private set; }
        public bool CorruptFirstResult { get; init; }
        public List<string> Calls { get; } = [];
        public Dictionary<string, IWasmInstance> Registered { get; } = [];
        public IWasmInstance Instantiate(ReadOnlyMemory<byte> binary)
        {
            Assert.IsTrue(binary.Span.SequenceEqual(Fixtures.Read("forward.0.wasm").Span));
            return new Instance(this, ++Instances);
        }
        public void Register(string importName, IWasmInstance instance) => Registered[importName] = instance;
        public void Dispose() { }

        private sealed class Instance(RecordingStore store, int ordinal) : IWasmInstance
        {
            public Value GetGlobal(string export) => Value.I32(ordinal);
            public Value? Invoke(string export, params Value[] arguments)
            {
                var input = Assert.ContainsSingle(arguments);
                Assert.AreEqual(ValueTypeCode.I32, input.Type);
                store.Calls.Add($"{export}({input.Bits})");
                if (store.CorruptFirstResult && store.Calls.Count == 1)
                {
                    return Value.I32(1);
                }

                bool isEven = (input.Bits & 1) == 0;
                return Value.I32(isEven == (export == "even") ? 1 : 0);
            }
        }
    }
}
