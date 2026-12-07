// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Js.Runtime;
using WasmFunctionImport = Wasmtime.FunctionImport;
using WasmLinker = Wasmtime.Linker;
using WasmValueKind = Wasmtime.ValueKind;

namespace Starling.Bindings;

/// <summary>
/// [WASM-JS-API] "create a host function": a script function that a module imports.
/// Wasmtime calls it through the C API rather than Wasmtime.Dotnet, because only a
/// host function that returns the trap of <c>wasmtime_context_set_exception</c> can
/// throw an exception that wasm catches.
/// </summary>
internal sealed unsafe class WasmHostImport
{
    private readonly WasmRealmState _state;
    private readonly JsValue _function;
    private readonly ImmutableArray<WasmValueType> _results;
    private readonly string _description;

    private WasmHostImport(WasmRealmState state, JsValue function, ImmutableArray<WasmValueType> results, string description)
    {
        _state = state;
        _function = function;
        _results = results;
        _description = description;
    }

    /// <summary>Defines <paramref name="function"/> in <paramref name="linker"/> under the import's name.</summary>
    /// <exception cref="NotSupportedException">The import's type uses a value type Starling cannot build.</exception>
    public static void Define(WasmLinker linker, WasmRealmState state, WasmFunctionImport import, JsValue function)
    {
        var parameters = ToValueTypes(import.Parameters);
        var results = ToValueTypes(import.Results);
        var linkerHandle = WasmtimeNative.LinkerHandle(linker);
        var target = new WasmHostImport(state, function, results, $"{import.ModuleName}.{import.Name}");
        var moduleBytes = Encoding.UTF8.GetBytes(import.ModuleName);
        var nameBytes = Encoding.UTF8.GetBytes(import.Name);
        var funcType = WasmtimeNative.NewFuncType(parameters.AsSpan(), results.AsSpan());
        try
        {
            IntPtr error;
            fixed (byte* module = moduleBytes)
            fixed (byte* name = nameBytes)
            {
                // Nothing may throw between allocating env and this call: Wasmtime owns
                // env from the call on, even if the definition fails.
                var env = GCHandle.ToIntPtr(GCHandle.Alloc(target));
                error = WasmtimeNative.wasmtime_linker_define_func(
                    linkerHandle, module, (nuint)moduleBytes.Length, name, (nuint)nameBytes.Length,
                    funcType, &Call, env, &Release);
            }

            GC.KeepAlive(linker);
            WasmtimeNative.ThrowIfError(error, $"Defining import {target._description}");
        }
        finally
        {
            WasmtimeNative.wasm_functype_delete(funcType);
        }
    }

    private static ImmutableArray<WasmValueType> ToValueTypes(IReadOnlyList<WasmValueKind> kinds)
    {
        var builder = ImmutableArray.CreateBuilder<WasmValueType>(kinds.Count);
        foreach (var kind in kinds)
        {
            builder.Add(kind switch
            {
                WasmValueKind.Int32 => WasmValueType.I32,
                WasmValueKind.Int64 => WasmValueType.I64,
                WasmValueKind.Float32 => WasmValueType.F32,
                WasmValueKind.Float64 => WasmValueType.F64,
                WasmValueKind.V128 => WasmValueType.V128,
                WasmValueKind.FuncRef => WasmValueType.FuncRef,
                WasmValueKind.ExternRef => WasmValueType.ExternRef,
                _ => throw new NotSupportedException($"Starling cannot import a function that takes or returns {kind}."),
            });
        }

        return builder.MoveToImmutable();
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
            var jsArgs = new JsValue[args.Length];
            for (var i = 0; i < jsArgs.Length; i++)
            {
                jsArgs[i] = ToJsValue(args[i]);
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

    private JsValue ToJsValue(WasmtimeVal value) => value.Kind switch
    {
        WasmtimeVal.KindI32 => JsValue.Number(value.I32),
        WasmtimeVal.KindI64 => JsValue.BigInt(new BigInteger(value.I64)),
        WasmtimeVal.KindF32 => JsValue.Number(BitConverter.UInt32BitsToSingle(value.F32Bits)),
        WasmtimeVal.KindF64 => JsValue.Number(BitConverter.UInt64BitsToDouble(value.F64Bits)),
        _ => throw new JsThrow(_state.Realm.NewTypeError(
            $"WebAssembly import {_description} takes a value type that Starling cannot pass to script")),
    };

    private void WriteResults(JsValue result, Span<WasmtimeVal> results)
    {
        if (results.Length == 1)
        {
            results[0] = ToWasmValue(result, _results[0]);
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
            results[i] = ToWasmValue(values.Get(i.ToString(CultureInfo.InvariantCulture)), _results[i]);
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
            _ => throw new JsThrow(realm.NewTypeError($"Unsupported WebAssembly value type '{type}'")),
        };
    }
}
