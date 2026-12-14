// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Starling.Wasm;

namespace Starling.Bindings;

internal sealed partial class ManagedWasmState
{
    private readonly ConditionalWeakTable<GlobalInst, ManagedGlobal> _globals = new();

    public WasmGlobalObject CreateGlobal(JsObject prototype, WasmValueType type, bool mutable, JsValue value) =>
        ExportGlobal(NewGlobal(type, mutable, value), prototype);

    private GlobalInst NewGlobal(WasmValueType type, bool mutable, JsValue value)
    {
        var vt = ManagedType(type);
        return new GlobalInst
        {
            Type = WasmTypes.Concrete(vt),
            ValueType = vt,
            Mutable = mutable,
            Value = GlobalValue(type, value),
        };
    }

    private Slot GlobalValue(WasmValueType type, JsValue value) => type switch
    {
        WasmValueType.ExternRef => ToExternRef(value),
        WasmValueType.FuncRef => ToTableSlot(value),
        WasmValueType.V128 or WasmValueType.Other => throw new JsThrow(Realm.NewTypeError(
            "Cannot write this WebAssembly.Global from JavaScript")),
        _ => WasmInstance.Arg(ToNumericValue(value, ManagedType(type))),
    };

    private GlobalInst ImportGlobal(GlobalType descriptor, JsValue value, JsObject linkErrorProto)
    {
        if (value.IsObject && value.AsObject is WasmGlobalObject global)
        {
            return global is ManagedGlobal cell && cell.Owner == this
                ? cell.Cell
                : throw new JsThrow(WebAssemblyBinding.NewWasmError(linkErrorProto, "WebAssembly.Global belongs to another realm"));
        }

        var type = ScriptType(descriptor.Value);
        WebAssemblyBinding.CheckGlobalImport(value, type, descriptor.Mutable, linkErrorProto);
        return NewGlobal(type, false, value);
    }

    private ManagedGlobal ExportGlobal(GlobalInst global, JsObject prototype) =>
        _globals.GetOrAdd(global, static (key, args) => new ManagedGlobal(args.Prototype, args.Owner, key),
            (Prototype: prototype, Owner: this));

    private sealed class ManagedGlobal(JsObject prototype, ManagedWasmState owner, GlobalInst cell)
        : WasmGlobalObject(prototype, cell.Mutable)
    {
        public ManagedWasmState Owner { get; } = owner;
        public GlobalInst Cell { get; } = cell;

        public override JsValue Read() => ScriptType(Cell.ValueType) switch
        {
            WasmValueType.ExternRef => FromExternRef(Cell.Value).ToJsValue(Owner.Realm),
            WasmValueType.FuncRef => Cell.Value.Ref is FuncObj function
                ? JsValue.Object(Owner.ExportFunction(function, "wasm global function"))
                : JsValue.Null,
            WasmValueType.Other or WasmValueType.V128 => throw new JsThrow(Owner.Realm.NewTypeError(
                "Cannot read this WebAssembly.Global from JavaScript")),
            _ => FromNumericValue(WasmInstance.Box(Cell.Type, Cell.Value)),
        };

        public override void Write(JsValue value) => Cell.Value = Owner.GlobalValue(ScriptType(Cell.ValueType), value);
    }
}
