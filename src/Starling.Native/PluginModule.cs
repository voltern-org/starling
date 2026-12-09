// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Layout.Text;
using Starling.Paint;
using Wasmtime;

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

    private readonly Wasmtime.Engine _engine;
    private readonly Module _module;
    private readonly Linker _linker;
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Memory _memory;
    private readonly Function _realloc;
    private readonly ImageSharpTextMeasurer _measurer = new(FontResolver.Default);

    // A trap leaves the module's memory in an unknown state, so no later call may enter it.
    private string? _trap;

    public PluginModule(string wasmPath)
    {
        // Wasmtime.Dotnet's typed wrappers (GetFunction<T>, GetAction<T>) need runtime code generation,
        // which Native AOT lacks. Only the untyped Function and ValueBox calls are used here.
        _engine = new Wasmtime.Engine(new Config()
            .WithSIMD(true)
            .WithBulkMemory(true)
            .WithMultiValue(true)
            .WithReferenceTypes(true)
            .WithExceptions(true));
        _module = Module.FromFile(_engine, wasmPath);
        _linker = new Linker(_engine);
        _store = new Store(_engine);

        _linker.DefineFunction(
            HostModule,
            "measure-text",
            (Caller caller, ReadOnlySpan<ValueBox> arguments, Span<ValueBox> results) =>
            {
                var memory = caller.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
                var text = Encoding.UTF8.GetString(memory.GetSpan(arguments[0].AsInt32(), arguments[1].AsInt32()));
                var width = _measurer.MeasureWidth(text, unchecked((uint)arguments[2].AsInt32()), FontSpec.Default);
                results[0] = (int)Math.Ceiling(width);
            },
            [ValueKind.Int32, ValueKind.Int32, ValueKind.Int32],
            [ValueKind.Int32]);
        _linker.DefineFunction(
            HostModule,
            "open-url",
            (Caller caller, ReadOnlySpan<ValueBox> arguments, Span<ValueBox> results) =>
            {
                var memory = caller.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
                OpenRequest = Encoding.UTF8.GetString(memory.GetSpan(arguments[0].AsInt32(), arguments[1].AsInt32()));
            },
            [ValueKind.Int32, ValueKind.Int32],
            []);

        _instance = _linker.Instantiate(_store, _module);
        _memory = _instance.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
        _realloc = Export(ReallocExport);
        Export(InitializeExport).Invoke();
    }

    public ITextMeasurer Measurer => _measurer;

    /// <summary>
    /// The address the module last asked the host to open, or null when it has asked for none since
    /// <see cref="ClearOpenRequest"/>. The module chooses the text, so the embedder checks it before opening it.
    /// </summary>
    public string? OpenRequest { get; private set; }

    public void ClearOpenRequest() => OpenRequest = null;

    public bool HasExport(string name) => _instance.GetFunction(name) is not null;

    public Function Export(string name) => _instance.GetFunction(name) ?? throw Missing(name);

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

    public int ReadInt32(long address) => _memory.ReadInt32(address);

    /// <summary>Module memory. A call into the module can grow and move it, so take a span only between calls.</summary>
    public ReadOnlySpan<byte> Read(long address, int length) => _memory.GetSpan(address, length);

    public string ReadString(int address, int length) => Encoding.UTF8.GetString(_memory.GetSpan(address, length));

    /// <summary>Copies <paramref name="text"/> into memory the module owns once it is passed as an argument.</summary>
    public (int Address, int Length) WriteString(string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        var address = (int)_realloc.Invoke(0, 0, 1, length)!;
        Encoding.UTF8.GetBytes(text, _memory.GetSpan(address, length));

        return (address, length);
    }

    public void Dispose()
    {
        _store.Dispose();
        _linker.Dispose();
        _module.Dispose();
        _engine.Dispose();
        _measurer.Dispose();
    }

    private static InvalidOperationException Missing(string name) => new($"The plugin does not export {name}.");
}
