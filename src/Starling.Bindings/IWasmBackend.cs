// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal interface IWasmTags
{
    JsObject TagPrototype { get; }
    JsObject ExceptionPrototype { get; }
    WasmJsTagObject JsTag { get; }
    WasmUserTagObject CreateTag(JsObject prototype, ImmutableArray<WasmValueType> parameters);
}

/// <summary>One backend per realm. Only compilation can run off the script thread.</summary>
internal interface IWasmBackend<TModule, TImports> : IWasmTags
    where TModule : class
    where TImports : class
{
    JsObject GlobalPrototype { get; }
    WasmGlobalObject CreateGlobal(JsObject prototype, WasmValueType type, bool mutable, JsValue value);
    JsObject RuntimeErrorPrototype { get; }
    WasmCompileOutcome<TModule> Compile(byte[] bytes);
    bool Validate(byte[] bytes);
    JsArray DescribeImports(TModule module);
    JsArray DescribeExports(TModule module);
    TImports ReadImports(TModule module, JsValue importObject, JsObject linkErrorProto);
    WasmInstanceObject Instantiate(TModule module, TImports imports, JsObject instanceProto,
        JsObject memoryProto, JsObject tableProto, JsObject linkErrorProto);

    JsObject CreateMemory(JsObject prototype, ulong initial, ulong? maximum);
    JsArrayBuffer MemoryBuffer(JsValue receiver);
    double GrowMemory(JsValue receiver, ulong delta);
    JsObject CreateTable(JsObject prototype, uint initial, uint maximum);
    double TableLength(JsValue receiver);
    JsValue TableGet(JsValue receiver, JsValue index);
    void TableSet(JsValue receiver, JsValue index, JsValue value);
    double TableGrow(JsValue receiver, JsValue delta, JsValue value);
}

/// <summary>Only a native module needs explicit release if its realm shuts down during compilation.</summary>
internal abstract record WasmCompileOutcome<TModule> where TModule : class
{
    private WasmCompileOutcome() { }

    public sealed record Compiled(TModule Module) : WasmCompileOutcome<TModule>;
    public sealed record Failed(string Message) : WasmCompileOutcome<TModule>;

    public void Release()
    {
        if (this is Compiled { Module: IDisposable handle })
        {
            handle.Dispose();
        }
    }
}
