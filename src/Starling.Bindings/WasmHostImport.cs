// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// [WASM-JS-API] "create a host function": a script function that a module imports.
/// Only a host function that returns the trap of <c>wasmtime_context_set_exception</c>
/// can throw an exception that wasm catches.
/// </summary>
internal sealed unsafe class WasmHostImport
{
    private readonly WasmRealmState _state;
    private readonly JsValue _function;
    private readonly WasmFunctionSignature _signature;
    private readonly string _description;

    private WasmHostImport(WasmRealmState state, JsValue function, WasmFunctionSignature signature, string description)
    {
        _state = state;
        _function = function;
        _signature = signature;
        _description = description;
    }

    /// <summary>Defines <paramref name="function"/> in <paramref name="linker"/> as the import
    /// <paramref name="module"/>.<paramref name="name"/> of type <paramref name="funcType"/>,
    /// a <c>wasm_functype_t*</c> that this borrows.</summary>
    public static void Define(
        WasmtimeLinkerHandle linker, WasmRealmState state, string module, string name, IntPtr funcType, JsValue function)
    {
        var target = new WasmHostImport(state, function, WasmtimeNative.ReadSignature(funcType), $"{module}.{name}");
        var moduleBytes = Encoding.UTF8.GetBytes(module);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        IntPtr error;
        fixed (byte* modulePointer = moduleBytes)
        fixed (byte* namePointer = nameBytes)
        {
            // Nothing may throw between allocating env and this call: Wasmtime owns
            // env from the call on, even if the definition fails.
            var env = GCHandle.ToIntPtr(GCHandle.Alloc(target));
            error = WasmtimeNative.wasmtime_linker_define_func(
                linker.DangerousGetHandle(),
                modulePointer, (nuint)moduleBytes.Length, namePointer, (nuint)nameBytes.Length,
                funcType, &Call, env, &Release);
        }

        GC.KeepAlive(linker);
        WasmtimeNative.ThrowIfError(error, $"Defining import {target._description}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static IntPtr Call(
        IntPtr env, IntPtr caller, WasmtimeVal* args, nuint argCount, WasmtimeVal* results, nuint resultCount)
    {
        try
        {
            var target = (WasmHostImport)GCHandle.FromIntPtr(env).Target!;
            return target.Run(
                WasmtimeNative.wasmtime_caller_context(caller),
                new ReadOnlySpan<WasmtimeVal>(args, checked((int)argCount)),
                new Span<WasmtimeVal>(results, checked((int)resultCount)));
        }
        catch (Exception exception)
        {
            // Run turns every failure into a trap. An exception here means that failed,
            // and unwinding a .NET exception through Wasmtime's frames is undefined.
            Environment.FailFast("A WebAssembly import failed outside its error handling.", exception);
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Release(IntPtr env)
    {
        try
        {
            GCHandle.FromIntPtr(env).Free();
        }
        catch (Exception exception)
        {
            Environment.FailFast("Wasmtime released a WebAssembly import that Starling did not create.", exception);
        }
    }

    // Every failure, memory syncs included, becomes the trap this returns.
    private IntPtr Run(IntPtr context, ReadOnlySpan<WasmtimeVal> args, Span<WasmtimeVal> results)
    {
        IntPtr trap;
        try
        {
            _state.SyncMemoryObjectsFromWasm();
            trap = CallFunction(context, args, results);
        }
        catch (Exception exception)
        {
            return _state.FailHostCall(exception);
        }

        try
        {
            _state.SyncMemoryObjectsFromWasm();
            return trap;
        }
        catch (Exception exception)
        {
            if (trap != IntPtr.Zero)
            {
                WasmtimeNative.wasm_trap_delete(trap);
            }

            return _state.FailHostCall(exception);
        }
    }

    // [WASM-JS-API] "run a host function", then the throw steps of "create a host function".
    private IntPtr CallFunction(IntPtr context, ReadOnlySpan<WasmtimeVal> args, Span<WasmtimeVal> results)
    {
        try
        {
            // [WASM-JS-API] "run a host function": the TypeError enters wasm as a thrown value.
            if (!_signature.ScriptCanCall)
            {
                throw new JsThrow(_state.Realm.NewTypeError(
                    $"WebAssembly import {_description} takes or returns a type that Starling cannot pass to script"));
            }

            var jsArgs = new JsValue[args.Length];
            for (var i = 0; i < jsArgs.Length; i++)
            {
                jsArgs[i] = WebAssemblyBinding.FromWasmValue(args[i]);
            }

            var realm = _state.Realm;
            var result = AbstractOperations.Call(realm.ActiveVm, _function, JsValue.Undefined, jsArgs);
            WriteResults(result, results);
            return IntPtr.Zero;
        }
        catch (JsThrow thrown)
        {
            return _state.ThrowIntoWasm(context, thrown);
        }
        catch (Exception exception)
        {
            return _state.FailHostCall(exception);
        }
    }

    private void WriteResults(JsValue result, Span<WasmtimeVal> results)
    {
        if (results.Length == 1)
        {
            results[0] = ToWasmValue(result, _signature.Results[0]);
            return;
        }

        if (results.Length == 0)
        {
            return;
        }

        if (!result.IsObject)
        {
            throw new JsThrow(_state.Realm.NewTypeError($"WebAssembly import {_description} must return an array"));
        }

        var values = result.AsObject;
        for (var i = 0; i < results.Length; i++)
        {
            results[i] = ToWasmValue(values.Get(i.ToString(CultureInfo.InvariantCulture)), _signature.Results[i]);
        }
    }

    // Every result needs its kind set: Wasmtime fills the slots as i32 zeros.
    private WasmtimeVal ToWasmValue(JsValue value, WasmValueType type)
    {
        var realm = _state.Realm;
        return type switch
        {
            WasmValueType.I32 => new WasmtimeVal { Kind = WasmtimeVal.KindI32, I32 = WebAssemblyBinding.ToWasmI32(realm, value) },
            WasmValueType.I64 => new WasmtimeVal { Kind = WasmtimeVal.KindI64, I64 = WebAssemblyBinding.ToWasmI64(realm, value) },
            WasmValueType.F32 => new WasmtimeVal
            {
                Kind = WasmtimeVal.KindF32,
                F32Bits = BitConverter.SingleToUInt32Bits(WebAssemblyBinding.ToWasmF32(realm, value)),
            },
            WasmValueType.F64 => new WasmtimeVal
            {
                Kind = WasmtimeVal.KindF64,
                F64Bits = BitConverter.DoubleToUInt64Bits(WebAssemblyBinding.ToWasmF64(realm, value)),
            },
            _ => throw new InvalidOperationException($"A WebAssembly import returns a value of type {type}."),
        };
    }
}
