// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Wasm.Tests.Host;

/// <summary>Runs <c>host-interface.wasm</c>, built from the <c>.wat</c> file beside it with <c>wasm-tools parse</c>.</summary>
[TestClass]
public sealed class HostInterfaceTests
{
    private static readonly byte[] s_module =
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Host", "host-interface.wasm"));

    private static readonly WasmHostFunction s_add = new(
        "add",
        [ValType.I32, ValType.I32],
        [ValType.I32],
        (_, arguments, results) => results[0] = WasmValue.FromInt32(arguments[0].ToInt32() + arguments[1].ToInt32()));

    private static readonly WasmHostFunction s_fail = new("fail", [], [], (_, _, _) => throw new FormatException("from the host"));

    private static readonly WasmHostFunction s_take = new("take", [ValType.I32, ValType.I32], [], (_, _, _) => { });

    private static WasmInstance Instantiate(WasmStore store, params ReadOnlySpan<WasmHostFunction> functions)
    {
        store.RegisterHost("host", functions);

        return store.Instantiate(s_module, WasmEdition.Core30);
    }

    private static int CallInt32(WasmInstance instance, string export, params int[] arguments)
    {
        var values = Array.ConvertAll(arguments, WasmValue.FromInt32);

        return instance.GetFunction(export)!.Invoke(values)[0].ToInt32();
    }

    [TestMethod]
    [DataRow("sum")]
    [DataRow("sum-tail")]
    [DataRow("add")]
    public void ModuleGetsTheResultOfAHostFunction(string export)
    {
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, s_take);

        Assert.AreEqual(42, CallInt32(instance, export, 2, 40));
        Assert.AreEqual(-3, CallInt32(instance, export, int.MinValue, int.MaxValue - 2));
    }

    [TestMethod]
    public void HostFunctionReadsTheMemoryOfItsCaller()
    {
        string? taken = null;
        var take = new WasmHostFunction(
            "take",
            [ValType.I32, ValType.I32],
            [],
            (caller, arguments, _) => taken = Encoding.UTF8.GetString(
                caller.GetMemory("memory")!.GetSpan(arguments[0].ToInt32(), arguments[1].ToInt32())));
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, take);

        instance.GetFunction("name")!.Invoke();

        Assert.AreEqual("starling", taken);
    }

    [TestMethod]
    public void HostExceptionPassesACatchAllInTheModule()
    {
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, s_take);

        var error = Assert.ThrowsExactly<FormatException>(() => instance.GetFunction("guarded")!.Invoke());

        Assert.AreEqual("from the host", error.Message);
    }

    [TestMethod]
    public void ModuleRunsAgainAfterAHostException()
    {
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, s_take);
        Assert.ThrowsExactly<FormatException>(() => instance.GetFunction("guarded")!.Invoke());

        Assert.AreEqual(5, CallInt32(instance, "sum", 2, 3));
    }

    [TestMethod]
    public void ImportWithAnotherTypeDoesNotLink()
    {
        var narrow = new WasmHostFunction("add", [ValType.I32], [ValType.I32], (_, arguments, results) => results[0] = arguments[0]);
        using var store = new WasmStore();

        Assert.ThrowsExactly<UnlinkableException>(() => Instantiate(store, narrow, s_fail, s_take));
    }

    [TestMethod]
    public void MissingHostFunctionDoesNotLink()
    {
        using var store = new WasmStore();

        Assert.ThrowsExactly<UnlinkableException>(() => Instantiate(store, s_add, s_fail));
    }

    [TestMethod]
    public void ResultOfAnotherTypeIsAnError()
    {
        var wrong = new WasmHostFunction(
            "add", [ValType.I32, ValType.I32], [ValType.I32], (_, _, results) => results[0] = new WasmValue(ValType.I64, 1));
        using var store = new WasmStore();
        var instance = Instantiate(store, wrong, s_fail, s_take);

        Assert.ThrowsExactly<InvalidOperationException>(() => CallInt32(instance, "sum", 1, 2));
    }

    [TestMethod]
    [DataRow(ValType.V128)]
    [DataRow(ValType.FuncRef)]
    [DataRow(ValType.ExternRef)]
    public void HostFunctionTypeAllowsNumbersOnly(ValType type)
    {
        Assert.ThrowsExactly<ArgumentException>(() => new WasmHostFunction("f", [type], [], (_, _, _) => { }));
        Assert.ThrowsExactly<ArgumentException>(() => new WasmHostFunction("f", [], [type], (_, _, _) => { }));
    }

    [TestMethod]
    public void TwoHostFunctionsOfOneNameAreAnError()
    {
        using var store = new WasmStore();

        Assert.ThrowsExactly<ArgumentException>(() => store.RegisterHost("host", s_add, s_add));
    }

    [TestMethod]
    public void MemoryShowsModuleDataAndHostWrites()
    {
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, s_take);
        var memory = instance.GetMemory("memory")!;

        Assert.AreEqual("starling", Encoding.UTF8.GetString(memory.GetSpan(16, 8)));

        memory.GetSpan(100, 1)[0] = 0xA7;

        Assert.AreEqual(0xA7, CallInt32(instance, "peek", 100));
    }

    [TestMethod]
    [DataRow(-1L, 1)]
    [DataRow(0L, -1)]
    [DataRow(65_536L, 1)]
    [DataRow(65_530L, 7)]
    [DataRow(long.MaxValue, 1)]
    public void MemoryRangeOutsideTheMemoryIsAnError(long address, int length)
    {
        using var store = new WasmStore();
        var memory = Instantiate(store, s_add, s_fail, s_take).GetMemory("memory")!;

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => memory.GetSpan(address, length));
    }

    [TestMethod]
    public void MemoryRangeMayEndAtTheLastByte()
    {
        using var store = new WasmStore();
        var memory = Instantiate(store, s_add, s_fail, s_take).GetMemory("memory")!;

        Assert.AreEqual(6, memory.GetSpan(65_530, 6).Length);
        Assert.AreEqual(0, memory.GetSpan(65_536, 0).Length);
    }

    [TestMethod]
    public void ExportOfAnotherKindOrNoExportIsNull()
    {
        using var store = new WasmStore();
        var instance = Instantiate(store, s_add, s_fail, s_take);

        Assert.IsNull(instance.GetFunction("memory"));
        Assert.IsNull(instance.GetFunction("absent"));
        Assert.IsNull(instance.GetMemory("sum"));
        Assert.IsNull(instance.GetMemory("absent"));
    }
}
