// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Starling.Wasm;

namespace Starling.Bindings;

internal sealed partial class ManagedWasmState
{
    private sealed record FunctionReference(ManagedWasmState Owner, FuncObj Function);

    private static readonly ConditionalWeakTable<JsObject, FunctionReference> FunctionReferences = new();
    private readonly ConditionalWeakTable<FuncObj, JsObject> _functions = new();

    internal static bool IsExportedFunction(JsObject value) => FunctionReferences.TryGetValue(value, out _);

    internal FuncObj? GetFunctionRef(JsObject value) =>
        FunctionReferences.TryGetValue(value, out var reference) && reference.Owner == this
            ? reference.Function
            : null;

    internal FuncObj ImportFunction(ModuleImage image, int typeIndex, JsObject function)
    {
        // Direct wasm imports retain their identity and undergo the runtime's signature check.
        if (GetFunctionRef(function) is { } existing)
        {
            return existing;
        }

        var signature = image.Types[typeIndex].Func;
        var callable = ScriptCanCall(signature);
        var target = JsValue.Object(function);
        return WasmInstance.HostFunction(image, typeIndex, (_, args, results) =>
        {
            try
            {
                if (!callable)
                {
                    throw new JsThrow(Realm.NewTypeError(
                        "WebAssembly import takes or returns a type that Starling cannot pass to script"));
                }

                var jsArgs = new JsValue[args.Length];
                for (var i = 0; i < args.Length; i++)
                {
                    jsArgs[i] = FromNumericValue(args[i]);
                }

                var result = AbstractOperations.Call(Realm.ActiveVm, target, JsValue.Undefined, jsArgs);
                WriteImportResults(result, signature.Results, results);
            }
            catch (JsThrow thrown)
            {
                // The guest can catch both script throws and errors from result conversion.
                throw new UncaughtException(ToException(thrown.Value));
            }
        });
    }

    private void WriteImportResults(JsValue result, VTy[] types, Span<WasmValue> results)
    {
        if (results.IsEmpty)
        {
            return;
        }

        if (results.Length == 1)
        {
            results[0] = ToNumericValue(result, types[0]);
            return;
        }

        if (!result.IsObject)
        {
            throw new JsThrow(Realm.NewTypeError("WebAssembly import must return an array"));
        }

        var values = result.AsObject;
        for (var i = 0; i < results.Length; i++)
        {
            results[i] = ToNumericValue(values.Get(i.ToString(CultureInfo.InvariantCulture)), types[i]);
        }
    }

    internal JsObject ExportFunction(FuncObj function, string name)
    {
        if (_functions.TryGetValue(function, out var existing))
        {
            return existing;
        }

        var callable = ScriptCanCall(function.Type);
        var wrapper = new JsNativeFunction(Realm, name, function.Type.Params.Length, (_, args) =>
        {
            if (!callable)
            {
                throw new JsThrow(Realm.NewTypeError(
                    $"WebAssembly function {name} takes or returns a type that Starling cannot pass to script"));
            }

            return Enter(() => InvokeFunction(function, args));
        }, isConstructor: false);
        FunctionReferences.Add(wrapper, new FunctionReference(this, function));
        _functions.Add(function, wrapper);
        return wrapper;
    }

    private JsValue InvokeFunction(FuncObj function, JsValue[] args)
    {
        var types = function.Type.Params;
        var parameters = new WasmValue[types.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i] = ToNumericValue(i < args.Length ? args[i] : JsValue.Undefined, types[i]);
        }

        var results = function.Instance.Invoke(function, parameters, CancellationToken, script: true);
        if (results.Length == 0)
        {
            return JsValue.Undefined;
        }

        if (results.Length == 1)
        {
            return FromNumericValue(results[0]);
        }

        var array = new JsArray(Realm);
        foreach (var result in results)
        {
            array.Push(FromNumericValue(result));
        }

        return JsValue.Object(array);
    }

    private static bool ScriptCanCall(FuncType signature) =>
        AllNumeric(signature.Params) && AllNumeric(signature.Results);

    private static bool AllNumeric(VTy[] types)
    {
        foreach (var type in types)
        {
            if (type.Kind is not (StackType.I32 or StackType.I64 or StackType.F32 or StackType.F64))
            {
                return false;
            }
        }

        return true;
    }

    private WasmValue ToNumericValue(JsValue value, VTy type) => type.Kind switch
    {
        StackType.I32 => WasmValue.FromInt32(WebAssemblyBinding.ToWasmI32(Realm, value)),
        StackType.I64 => new(ValType.I64, unchecked((ulong)WebAssemblyBinding.ToWasmI64(Realm, value))),
        StackType.F32 => new(ValType.F32, BitConverter.SingleToUInt32Bits(WebAssemblyBinding.ToWasmF32(Realm, value))),
        StackType.F64 => new(ValType.F64, BitConverter.DoubleToUInt64Bits(WebAssemblyBinding.ToWasmF64(Realm, value))),
        _ => throw new InvalidOperationException("Expected a numeric WebAssembly value."),
    };

    private static JsValue FromNumericValue(WasmValue value) => value.Type switch
    {
        ValType.I32 => JsValue.Number(value.ToInt32()),
        ValType.I64 => JsValue.BigInt(new BigInteger(unchecked((long)value.Bits))),
        ValType.F32 => JsValue.Number(BitConverter.UInt32BitsToSingle((uint)value.Bits)),
        ValType.F64 => JsValue.Number(BitConverter.UInt64BitsToDouble(value.Bits)),
        _ => throw new InvalidOperationException("Expected a numeric WebAssembly value."),
    };
}
