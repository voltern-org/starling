// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static partial class WebAssemblyBinding
{
    private sealed class WasmtimeBackend(WasmRealmState state)
        : IWasmBackend<WasmtimeModuleHandle, WasmtimeLinkerHandle>
    {
        private JsRealm Realm => state.Realm;
        public JsObject GlobalPrototype => state.GlobalPrototype;
        public WasmGlobalObject CreateGlobal(JsObject prototype, WasmValueType type, bool mutable, JsValue value) =>
            NewGlobal(state, prototype, type, mutable, value);

        public JsObject TagPrototype => state.TagPrototype;
        public JsObject ExceptionPrototype => state.ExceptionPrototype;
        public JsObject RuntimeErrorPrototype => state.RuntimeErrorPrototype;
        public WasmJsTagObject JsTag => state.JsTag;
        public WasmUserTagObject CreateTag(JsObject prototype, ImmutableArray<WasmValueType> parameters) =>
            state.CreateTag(prototype, parameters);

        public WasmCompileOutcome<WasmtimeModuleHandle> Compile(byte[] bytes) => CompileNative(bytes);
        public bool Validate(byte[] bytes) => IsValidModule(bytes);
        public JsArray DescribeImports(WasmtimeModuleHandle module) => WebAssemblyBinding.DescribeImports(Realm, module);
        public JsArray DescribeExports(WasmtimeModuleHandle module) => WebAssemblyBinding.DescribeExports(Realm, module);

        public WasmtimeLinkerHandle ReadImports(WasmtimeModuleHandle module, JsValue importObject, JsObject linkErrorProto) =>
            WebAssemblyBinding.ReadImports(state, Realm, module, importObject, linkErrorProto);

        public WasmInstanceObject Instantiate(WasmtimeModuleHandle module, WasmtimeLinkerHandle imports,
            JsObject instanceProto, JsObject memoryProto, JsObject tableProto, JsObject linkErrorProto) =>
            InstantiateCore(state, Realm, instanceProto, memoryProto, tableProto, linkErrorProto, RuntimeErrorPrototype, module, imports);

        public JsObject CreateMemory(JsObject prototype, ulong initial, ulong? maximum)
        {
            var memory = NewMemory(state, initial, maximum);
            return state.MemoryObject(memory, () => new WasmMemoryObject(prototype, state, memory));
        }

        public JsArrayBuffer MemoryBuffer(JsValue receiver) => RequireMemory(Realm, receiver).Buffer;
        public double GrowMemory(JsValue receiver, ulong delta) => RequireMemory(Realm, receiver).Grow(delta);

        public JsObject CreateTable(JsObject prototype, uint initial, uint maximum) =>
            new WasmTableObject(prototype, state, NewFuncRefTable(state, initial, maximum));

        public double TableLength(JsValue receiver) => RequireTable(Realm, receiver).Size;

        public JsValue TableGet(JsValue receiver, JsValue index)
        {
            var table = RequireFuncRefTable(Realm, receiver);
            return FromTableValue(Realm, table, table.Get(ToTableIndex(Realm, index, table.Size)));
        }

        public void TableSet(JsValue receiver, JsValue index, JsValue value)
        {
            var table = RequireFuncRefTable(Realm, receiver);
            table.Set(ToTableIndex(Realm, index, table.Size), ToTableValue(Realm, table, value, defaultToNull: false));
        }

        public double TableGrow(JsValue receiver, JsValue delta, JsValue value)
        {
            var table = RequireFuncRefTable(Realm, receiver);
            var count = (uint)ToNonNegativeInt(Realm, delta, "delta", "WebAssembly.Table grow");
            return table.Grow(count, ToTableValue(Realm, table, value, defaultToNull: true));
        }
    }
}
