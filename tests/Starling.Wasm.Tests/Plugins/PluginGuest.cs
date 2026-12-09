// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;

namespace Starling.Wasm.Tests.Plugins;

/// <summary>
/// One sample plugin from <c>testdata/wasm-plugins</c> with the host functions of the
/// <c>starling:plugin@0.1.0</c> package. Text is 7 units wide for each UTF-8 byte.
/// </summary>
internal sealed class PluginGuest : IDisposable
{
    public const int UnitsPerByte = 7;

    private readonly WasmStore _store = new();
    private readonly WasmInstance _instance;
    private readonly WasmMemory _memory;

    public PluginGuest(string fileName)
    {
        _store.RegisterHost(
            "cm32p2|starling:plugin/host@0.1",
            new WasmHostFunction(
                "measure-text",
                [ValType.I32, ValType.I32, ValType.I32],
                [ValType.I32],
                (_, arguments, results) => results[0] = WasmValue.FromInt32(arguments[1].ToInt32() * UnitsPerByte)),
            new WasmHostFunction(
                "open-url",
                [ValType.I32, ValType.I32],
                [],
                (_, arguments, _) => Opened.Add(ReadString(arguments[0].ToInt32(), arguments[1].ToInt32()))));
        var module = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "wasm-plugins", fileName));
        _instance = _store.Instantiate(module, WasmEdition.Core30);
        _memory = _instance.GetMemory("cm32p2_memory")!;
        Call("cm32p2_initialize");
    }

    /// <summary>Each address the plugin asked the host to open, in order.</summary>
    public List<string> Opened { get; } = [];

    public void Call(string export, params int[] arguments) => Invoke(export, arguments);

    public int CallInt32(string export, params int[] arguments) => Invoke(export, arguments)[0].ToInt32();

    public byte ReadByte(int address) => _memory.GetSpan(address, 1)[0];

    public int ReadInt32(int address) => BinaryPrimitives.ReadInt32LittleEndian(_memory.GetSpan(address, sizeof(int)));

    public string ReadString(int address, int length) => Encoding.UTF8.GetString(_memory.GetSpan(address, length));

    /// <summary>Copies <paramref name="text"/> into memory that the plugin's allocator returns.</summary>
    public (int Address, int Length) WriteString(string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        var address = CallInt32("cm32p2_realloc", 0, 0, 1, length);
        Encoding.UTF8.GetBytes(text, _memory.GetSpan(address, length));

        return (address, length);
    }

    public void Dispose() => _store.Dispose();

    private WasmValue[] Invoke(string export, int[] arguments)
        => _instance.GetFunction(export)!.Invoke(Array.ConvertAll(arguments, WasmValue.FromInt32));
}
