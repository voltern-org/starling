// SPDX-License-Identifier: Apache-2.0

using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static partial class WebAssemblyBinding
{
    private static void InstallGlobal<TModule, TImports>(JsRealm realm, JsObject wasm, IWasmBackend<TModule, TImports> state)
        where TModule : class
        where TImports : class
    {
        var prototype = state.GlobalPrototype;
        var ctor = new JsNativeFunction(realm, "Global", 1, (target, args) =>
        {
            IdlInterfaces.RequireNew(realm, target, "WebAssembly.Global");
            var descriptor = IdlMarshal.ToDictionary(realm, Arg(args, 0), "GlobalDescriptor");
            var mutable = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, descriptor, "mutable"));
            var name = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, descriptor, "GlobalDescriptor", "value"));
            var type = name == "funcref" ? WasmValueType.FuncRef : WebAssemblyExceptionBinding.ToValueType(realm, name);
            var proto = IdlInterfaces.NewTargetPrototype(realm, target, "WebAssembly.Global", prototype);
            var value = args.Length > 1 ? args[1] : type switch
            {
                WasmValueType.I64 => JsValue.BigInt(BigInteger.Zero),
                WasmValueType.ExternRef => JsValue.Undefined,
                WasmValueType.FuncRef => JsValue.Null,
                _ => JsValue.Number(0),
            };
            return JsValue.Object(state.CreateGlobal(proto, type, mutable, value));
        }, isConstructor: true);
        WireConstructor(ctor, prototype, "Global");
        IdlInterfaces.DefineClassString(prototype, "WebAssembly.Global");
        wasm.DefineOwnProperty("Global",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        WasmGlobalObject RequireGlobal(JsValue receiver) =>
            receiver.IsObject && receiver.AsObject is WasmGlobalObject global
                ? global
                : throw new JsThrow(realm.NewTypeError("Expected WebAssembly.Global"));

        JsValue Read(JsValue receiver, JsValue[] _) => RequireGlobal(receiver).Read();
        EventTargetBinding.DefineMethod(realm, prototype, "valueOf", Read, length: 0);
        EventTargetBinding.DefineAccessor(realm, prototype, "value", Read, (receiver, args) =>
        {
            var global = RequireGlobal(receiver);
            if (!global.Mutable)
            {
                throw new JsThrow(realm.NewTypeError("Cannot set an immutable WebAssembly.Global"));
            }

            global.Write(Arg(args, 0));
            return JsValue.Undefined;
        });
    }

    // A primitive can initialize an immutable import. Mutable imports must share a cell.
    internal static void CheckGlobalImport(JsValue value, WasmValueType type, bool mutable, JsObject linkErrorProto)
    {
        var valid = type switch
        {
            WasmValueType.I32 or WasmValueType.F32 or WasmValueType.F64 => value.IsNumber,
            WasmValueType.I64 => value.IsBigInt,
            WasmValueType.ExternRef => true,
            WasmValueType.FuncRef => value.IsNull || (value.IsObject && IsExportedFunction(value.AsObject)),
            _ => false,
        };
        if (mutable || !valid)
        {
            throw new JsThrow(NewWasmError(linkErrorProto, "Incompatible WebAssembly.Global import"));
        }
    }
}

internal abstract class WasmGlobalObject(JsObject prototype, bool mutable) : JsObject(prototype)
{
    public bool Mutable { get; } = mutable;
    public abstract JsValue Read();
    public abstract void Write(JsValue value);
}
