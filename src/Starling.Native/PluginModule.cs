// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Wasm;

namespace Starling.Native;

/// <summary>
/// One instance of a core WebAssembly module of the <c>starling:plugin@0.1.0</c> package, with the host
/// functions it may import. Export and import names follow the canonical ABI's <c>cm32p2</c> core naming.
/// </summary>
internal sealed class PluginModule : IDisposable
{
    private const string MemoryExport = "cm32p2_memory";
    private const string ReallocExport = "cm32p2_realloc";
    private const string InitializeExport = "cm32p2_initialize";
    private const string HostModule = "cm32p2|starling:plugin/host@0.1";

    private readonly WasmStore _store = new();
    private readonly WasmInstance _instance;
    private readonly WasmMemory _memory;
    private readonly PluginExport _realloc;
    private readonly ImageSharpTextMeasurer _measurer = new(FontResolver.Default);

    // A trap leaves the module's memory in an unknown state, so no later call may enter it.
    private string? _trap;

    public PluginModule(string wasmPath)
    {
        _store.RegisterHost(
            HostModule,
            new WasmHostFunction(
                "measure-text",
                [ValType.I32, ValType.I32, ValType.I32],
                [ValType.I32],
                (caller, arguments, results) =>
                {
                    var text = ReadString(Memory(caller), arguments[0].ToInt32(), arguments[1].ToInt32());
                    var width = _measurer.MeasureWidth(text, unchecked((uint)arguments[2].ToInt32()), FontSpec.Default);
                    results[0] = WasmValue.FromInt32((int)Math.Ceiling(width));
                }),
            new WasmHostFunction(
                "open-url",
                [ValType.I32, ValType.I32],
                [],
                (caller, arguments, _) =>
                    OpenRequest = ReadString(Memory(caller), arguments[0].ToInt32(), arguments[1].ToInt32())));

        _instance = _store.Instantiate(File.ReadAllBytes(wasmPath), WasmEdition.Core30);
        _memory = Memory(_instance);
        _realloc = Export(ReallocExport);
        Export(InitializeExport).Call();
    }

    public ITextMeasurer Measurer => _measurer;

    /// <summary>
    /// The address the module last asked the host to open, or null when it has asked for none since
    /// <see cref="ClearOpenRequest"/>. The module chooses the text, so the embedder checks it before opening it.
    /// </summary>
    public string? OpenRequest { get; private set; }

    public void ClearOpenRequest() => OpenRequest = null;

    public bool HasExport(string name) => _instance.GetFunction(name) is not null;

    public PluginExport Export(string name) => new(_instance.GetFunction(name) ?? throw Missing(name));

    /// <summary>Runs <paramref name="call"/>, which enters the module. After it fails once, every later call fails.</summary>
    public T Enter<T>(Func<T> call)
    {
        if (_trap is not null)
        {
            throw new InvalidOperationException($"The plugin stopped after an earlier failure: {_trap}");
        }

        try
        {
            return call();
        }
        catch (Exception ex)
        {
            _trap = ex.GetBaseException().Message;
            throw;
        }
    }

    public int ReadInt32(long address) => BinaryPrimitives.ReadInt32LittleEndian(_memory.GetSpan(address, sizeof(int)));

    /// <summary>Module memory. A call into the module can grow and move it, so take a span only between calls.</summary>
    public ReadOnlySpan<byte> Read(long address, int length) => _memory.GetSpan(address, length);

    public string ReadString(int address, int length) => ReadString(_memory, address, length);

    /// <summary>Copies <paramref name="text"/> into memory the module owns once it is passed as an argument.</summary>
    public (int Address, int Length) WriteString(string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        var address = _realloc.CallInt32(0, 0, 1, length);
        Encoding.UTF8.GetBytes(text, _memory.GetSpan(address, length));

        return (address, length);
    }

    public void Dispose()
    {
        _store.Dispose();
        _measurer.Dispose();
    }

    private static WasmMemory Memory(WasmInstance instance) => instance.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);

    private static string ReadString(WasmMemory memory, int address, int length)
        => Encoding.UTF8.GetString(memory.GetSpan(address, length));

    private static InvalidOperationException Missing(string name) => new($"The plugin does not export {name}.");
}
