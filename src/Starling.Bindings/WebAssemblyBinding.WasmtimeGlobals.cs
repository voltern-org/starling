// SPDX-License-Identifier: Apache-2.0

using Starling.Js.Runtime;

namespace Starling.Bindings;

public static unsafe partial class WebAssemblyBinding
{
    private static void RegisterGlobal(WasmRealmState state, WasmtimeLinkerHandle linker, string module, string name,
        IntPtr externType, JsValue value, JsObject linkErrorProto)
    {
        NativeGlobal global;
        if (value.IsObject && value.AsObject is WasmGlobalObject wrapper)
        {
            if (wrapper is not NativeGlobal cell || cell.Owner != state)
            {
                throw new JsThrow(NewWasmError(linkErrorProto, "WebAssembly.Global belongs to another realm"));
            }

            global = cell;
        }
        else
        {
            var (type, mutable) = GlobalType(externType);
            CheckGlobalImport(value, type, mutable, linkErrorProto);
            global = NewGlobal(state, state.GlobalPrototype, type, false, value);
        }

        state.Define(linker, module, name, new WasmtimeExtern { Kind = WasmtimeNative.ExternKindGlobal, Global = global.Native });
    }

    private static (WasmValueType Type, bool Mutable) GlobalType(IntPtr externType)
    {
        var descriptor = WasmtimeNative.wasm_externtype_as_globaltype_const(externType);
        return (WasmtimeNative.ClassifyValType(WasmtimeNative.wasm_globaltype_content(descriptor)),
            WasmtimeNative.wasm_globaltype_mutability(descriptor) != 0);
    }

    private static WasmGlobalObject ExportGlobal(WasmRealmState state, WasmtimeGlobal native, IntPtr externType)
    {
        if (!state.Globals.TryGetValue(native.Identity, out var result))
        {
            var (type, mutable) = GlobalType(externType);
            result = new NativeGlobal(state.GlobalPrototype, state, type, mutable, native);
            state.Globals.Add(native.Identity, result);
        }

        return result;
    }

    private static NativeGlobal NewGlobal(WasmRealmState state, JsObject prototype, WasmValueType type, bool mutable, JsValue value)
    {
        var field = NativeGlobalValue(state, type, value);
        var descriptor = WasmtimeNative.wasm_globaltype_new(WasmtimeNative.NewValType(type), mutable ? (byte)1 : (byte)0);
        try
        {
            WasmtimeGlobal native;
            WasmtimeNative.ThrowIfError(WasmtimeNative.wasmtime_global_new(state.Context, descriptor, &field, &native),
                "Creating a WebAssembly.Global");
            var result = new NativeGlobal(prototype, state, type, mutable, native);
            state.Globals.Add(native.Identity, result);
            return result;
        }
        finally
        {
            WasmtimeNative.wasm_globaltype_delete(descriptor);
            WasmPayloadMarshal.ReleaseField(ref field);
        }
    }

    private static WasmtimeVal NativeGlobalValue(WasmRealmState state, WasmValueType type, JsValue value)
    {
        if (type is WasmValueType.Other or WasmValueType.V128)
        {
            throw new JsThrow(state.Realm.NewTypeError("Cannot write this WebAssembly.Global from JavaScript"));
        }

        if (type == WasmValueType.FuncRef && !value.IsNull)
        {
            if (!value.IsObject || !WasmFunctionReferences.TryGetValue(value.AsObject, out var function) || function.Owner != state)
            {
                throw new JsThrow(state.Realm.NewTypeError("Expected a WebAssembly function from this realm or null"));
            }

            return new WasmtimeVal { Kind = WasmtimeVal.KindFuncRef, FuncRef = function.Function };
        }

        var payload = WebAssemblyExceptionBinding.ToWebAssemblyValue(state.Realm, value, type);
        return WasmPayloadMarshal.ToField(state.Realm, state.Context, payload);
    }

    private sealed class NativeGlobal(JsObject prototype, WasmRealmState owner, WasmValueType type, bool mutable, WasmtimeGlobal native)
        : WasmGlobalObject(prototype, mutable)
    {
        public WasmRealmState Owner { get; } = owner;
        public WasmtimeGlobal Native { get; } = native;

        public override JsValue Read()
        {
            if (type is WasmValueType.Other or WasmValueType.V128)
            {
                throw new JsThrow(Owner.Realm.NewTypeError("Cannot read this WebAssembly.Global from JavaScript"));
            }

            var global = Native;
            WasmtimeVal field;
            WasmtimeNative.wasmtime_global_get(Owner.Context, &global, &field);
            try
            {
                return field.Kind == WasmtimeVal.KindFuncRef && field.FuncRef.StoreId != 0
                    ? FromFunctionReference(Owner, field.FuncRef)
                    : WasmPayloadMarshal.FromField(Owner.Context, field).ToJsValue(Owner.Realm);
            }
            finally
            {
                WasmtimeNative.wasmtime_val_unroot(&field);
            }
        }

        public override void Write(JsValue value)
        {
            var global = Native;
            var field = NativeGlobalValue(Owner, type, value);
            try
            {
                WasmtimeNative.ThrowIfError(WasmtimeNative.wasmtime_global_set(Owner.Context, &global, &field),
                    "Setting a WebAssembly.Global");
            }
            finally
            {
                WasmPayloadMarshal.ReleaseField(ref field);
            }
        }
    }
}
