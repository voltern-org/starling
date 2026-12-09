// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text.Json;

namespace Starling.Wasm.Tests.Core30;

[TestClass]
[TestCategory("Harness")]
public sealed class HarnessTests
{
    [TestMethod]
    public void AllTaggedFixturesArePresentAndClassified()
    {
        using var archive = File.OpenRead(Fixtures.ArchivePath);
        Assert.AreEqual("23C29B0D9DBB3FBB8E21D6AAA6FB2AB33D3F18ADBE5218CE99F3228C79736D7C",
            Convert.ToHexString(SHA256.HashData(archive)));
        Assert.AreEqual(258, Fixtures.Scripts.Count());
        Assert.AreEqual(256, Core30Tests.Scripts().Count());
        int binary = 0, text = 0, commands = 0, multi = 0, vectors = 0;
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
                    _ = Fixtures.ReadModule(script, file);
                }

                if (command.Optional("binary_filename") is string wasm)
                {
                    _ = Fixtures.ReadModule(script, wasm);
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
                            _ = SpecValues.ReadValue(arg);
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
                    if (expected.GetArrayLength() > 1)
                    {
                        multi++;
                    }

                    var candidates = expected.EnumerateArray().Select(SpecValues.ExampleResult).ToArray();
                    vectors += candidates.Count(v => v.Type == ValueTypeCode.V128);
                    SpecValues.CheckResult(expected, candidates);
                }
                else if (type is "assert_trap" or "assert_uninstantiable")
                {
                    _ = ScriptRunner.ReadTrap(command.String("text"));
                }
                else
                {
                    Assert.IsTrue(type is "assert_invalid" or "assert_malformed" or "assert_exhaustion"
                        or "assert_unlinkable" or "assert_exception" or "module_definition" or "module_instance"
                        or "module" or "register" or "action", type);
                }
            }
        }
        Assert.AreEqual(65_199, commands);
        Assert.AreEqual(61_313, binary);
        Assert.AreEqual(1_229, text);
        Assert.AreEqual(70, multi);
        Assert.AreEqual(23_650, vectors);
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
        var runner = new ScriptRunner(store, "forward.wast");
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
    [DataRow("assert_exception", FailureKind.UncaughtException)]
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
        SpecValues.CheckResult(zero.RootElement, Value.F32(-0.0f));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(zero.RootElement, Value.F32(0)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(zero.RootElement, Value.I32(int.MinValue)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(zero.RootElement, []));
        using var empty = JsonDocument.Parse("[]");
        SpecValues.CheckResult(empty.RootElement, []);
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(empty.RootElement, Value.I32(0)));
        using var unsigned = JsonDocument.Parse("""[{"type":"i64","value":"18446744073709551615"}]""");
        SpecValues.CheckResult(unsigned.RootElement, Value.I64(-1));
    }

    [TestMethod]
    [DataRow("f32", ValueTypeCode.F32, 0xFFC0_0000UL, 0x7FC0_0001UL, 0x7F80_0011UL)]
    [DataRow("f64", ValueTypeCode.F64, 0xFFF8_0000_0000_0000UL, 0x7FF8_0000_0000_0001UL, 0x7FF0_0000_0000_0011UL)]
    public void NaNClassesRespectQuietBitsAndPayloads(string type, ValueTypeCode code,
        ulong canonicalBits, ulong otherQuietBits, ulong signalingBits)
    {
        var canonical = JsonSerializer.SerializeToElement(new[] { new { type, value = "nan:canonical" } });
        var arithmetic = JsonSerializer.SerializeToElement(new[] { new { type, value = "nan:arithmetic" } });
        SpecValues.CheckResult(canonical, new Value(code, canonicalBits));
        SpecValues.CheckResult(arithmetic, new Value(code, canonicalBits));
        SpecValues.CheckResult(arithmetic, new Value(code, otherQuietBits));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(canonical, new Value(code, otherQuietBits)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpecValues.CheckResult(arithmetic, new Value(code, signalingBits)));
    }

    // A test double for the runner only. It never participates in Core30Tests.
    private sealed class RecordingStore : IWasmStore
    {
        public int Instances { get; private set; }
        public bool CorruptFirstResult { get; init; }
        public List<string> Calls { get; } = [];
        public Dictionary<string, IWasmInstance> Registered { get; } = [];
        public int Definitions { get; private set; }
        public IWasmModule Define(ReadOnlyMemory<byte> binary)
        {
            Assert.IsTrue(binary.Span.SequenceEqual(Fixtures.Read("forward.0.wasm").Span));
            Definitions++;
            return new Module(this);
        }
        private sealed class Module(RecordingStore store) : IWasmModule
        {
            public IWasmInstance Instantiate() => new Instance(store, ++store.Instances);
        }
        public void Register(string importName, IWasmInstance instance) => Registered[importName] = instance;
        public void Dispose() { }

        private sealed class Instance(RecordingStore store, int ordinal) : IWasmInstance
        {
            public Value GetGlobal(string export) => Value.I32(ordinal);
            public Value[] Invoke(string export, params Value[] arguments)
            {
                var input = Assert.ContainsSingle(arguments);
                Assert.AreEqual(ValueTypeCode.I32, input.Type);
                store.Calls.Add($"{export}({input.Bits})");
                if (store.CorruptFirstResult && store.Calls.Count == 1)
                {
                    return [Value.I32(1)];
                }

                bool isEven = (input.Bits & 1) == 0;
                return [Value.I32(isEven == (export == "even") ? 1 : 0)];
            }
        }
    }

    [TestMethod]
    public void DefinitionAllocatesNothingAndSupportsIndependentInstances()
    {
        using var store = new RecordingStore();
        var runner = new ScriptRunner(store, "forward.wast");
        using var steps = JsonDocument.Parse("""
        [
          {"type":"module_definition","filename":"forward.0.wasm","name":"M"},
          {"type":"module_instance","module":"M","instance":"A"},
          {"type":"module_instance","module":"M","instance":"B"},
          {"type":"assert_return","action":{"type":"get","module":"A","field":"x"},
           "expected":[{"type":"i32","value":"1"}]},
          {"type":"assert_return","action":{"type":"get","field":"x"},
           "expected":[{"type":"i32","value":"2"}]}
        ]
        """);
        runner.Execute(steps.RootElement[0]);
        Assert.AreEqual(0, store.Instances);
        foreach (var command in steps.RootElement.EnumerateArray().Skip(1))
        {
            runner.Execute(command);
        }

        Assert.AreEqual(1, store.Definitions);
        Assert.AreEqual(2, store.Instances);
    }

    [TestMethod]
    public void QuotedModulesPreferTheConvertedBinary()
    {
        using var store = new RecordingStore();
        var runner = new ScriptRunner(store, "forward.wast");
        using var step = JsonDocument.Parse("""
        {"type":"module","module_type":"text","filename":"unused.wat","binary_filename":"forward.0.wasm"}
        """);
        Assert.IsFalse(Fixtures.IsText(step.RootElement));
        runner.Execute(step.RootElement);
        Assert.AreEqual(1, store.Instances);
    }
}
