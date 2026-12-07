// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using WasmLinker = Wasmtime.Linker;
using WasmStore = Wasmtime.Store;

namespace Starling.Bindings;

/// <summary>
/// The libwasmtime C API that Wasmtime.Dotnet does not expose: tags, exception
/// references, and host functions that can throw into wasm. The declarations and
/// layouts follow the C headers of the Wasmtime release in the Wasmtime package.
/// </summary>
internal static unsafe partial class WasmtimeNative
{
    // Wasmtime.Dotnet imports the same name, so both bind to one library image.
    private const string Library = "wasmtime";

    public const byte ExternKindTag = 5;

    // Wasmtime.Dotnet keeps the context and linker pointers private. UnsafeAccessor
    // reaches the IntPtr field. It cannot reach Linker.handle, a SafeHandle of a
    // non-public type, so reflection with a literal name reads that field. The
    // trimmer keeps a field named that way.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "contextHandle")]
    private static extern ref IntPtr StoreContextField(WasmStore store);

    private static readonly FieldInfo? LinkerHandleField =
        typeof(WasmLinker).GetField("handle", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>The store's <c>wasmtime_context_t*</c>.</summary>
    /// <exception cref="MissingFieldException">The Wasmtime package renamed the field.</exception>
    public static IntPtr Context(WasmStore store) => StoreContextField(store);

    /// <summary>The linker's <c>wasmtime_linker_t*</c>. The caller keeps the linker alive
    /// while it uses the pointer.</summary>
    /// <exception cref="InvalidOperationException">The Wasmtime package changed the field.</exception>
    public static IntPtr LinkerHandle(WasmLinker linker)
    {
        if (LinkerHandleField?.GetValue(linker) is not SafeHandle handle)
        {
            throw new InvalidOperationException(
                "Wasmtime.Linker has no SafeHandle field named 'handle'. The Wasmtime package changed its internals.");
        }

        return handle.DangerousGetHandle();
    }

    /// <summary>Throws when <paramref name="error"/> is a <c>wasmtime_error_t*</c>, which this deletes.</summary>
    public static void ThrowIfError(IntPtr error, string operation)
    {
        if (error == IntPtr.Zero)
        {
            return;
        }

        WasmByteVec message;
        wasmtime_error_message(error, &message);
        var text = Encoding.UTF8.GetString(message.Data, checked((int)message.Size));
        wasm_byte_vec_delete(&message);
        wasmtime_error_delete(error);
        throw new InvalidOperationException($"{operation} failed: {text}");
    }

    /// <summary>A trap that wasm cannot catch. The host function that returns it gives up ownership.</summary>
    public static IntPtr NewTrap(string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        fixed (byte* pointer = bytes)
        {
            return wasmtime_trap_new(pointer, (nuint)bytes.Length);
        }
    }

    /// <summary>A new <c>wasm_valtype_t*</c> that the caller owns.</summary>
    public static IntPtr NewValType(WasmValueType type) => type switch
    {
        // wasm_valtype_new aborts the process for a kind outside this list.
        WasmValueType.I32 => wasm_valtype_new(0),
        WasmValueType.I64 => wasm_valtype_new(1),
        WasmValueType.F32 => wasm_valtype_new(2),
        WasmValueType.F64 => wasm_valtype_new(3),
        WasmValueType.ExternRef => wasm_valtype_new(128),
        WasmValueType.FuncRef => wasm_valtype_new(129),
        WasmValueType.V128 => wasmtime_wasm_valtype_v128(),
        _ => throw new NotSupportedException($"Starling cannot build a WebAssembly value type for {type}."),
    };

    // wasm_valtype_kind aborts the process for v128 and for most reference types,
    // so a value type is identified by equality with each type Starling knows.
    public static WasmValueType ClassifyValType(IntPtr valType)
    {
        ReadOnlySpan<WasmValueType> known =
        [
            WasmValueType.I32, WasmValueType.I64, WasmValueType.F32, WasmValueType.F64,
            WasmValueType.V128, WasmValueType.ExternRef, WasmValueType.FuncRef,
        ];
        foreach (var candidate in known)
        {
            var other = NewValType(candidate);
            var equal = wasmtime_wasm_valtype_equal(valType, other);
            wasm_valtype_delete(other);
            if (equal)
            {
                return candidate;
            }
        }

        return WasmValueType.Other;
    }

    /// <summary>A new <c>wasm_functype_t*</c> that the caller owns.</summary>
    public static IntPtr NewFuncType(ReadOnlySpan<WasmValueType> parameters, ReadOnlySpan<WasmValueType> results)
    {
        var parameterVec = NewValTypeVec(parameters);
        var resultVec = NewValTypeVec(results);
        return wasm_functype_new(&parameterVec, &resultVec);
    }

    // wasm_functype_new takes ownership of both vectors and their value types.
    private static WasmValTypeVec NewValTypeVec(ReadOnlySpan<WasmValueType> types)
    {
        WasmValTypeVec vec;
        if (types.IsEmpty)
        {
            wasm_valtype_vec_new_empty(&vec);
            return vec;
        }

        var items = new IntPtr[types.Length];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = NewValType(types[i]);
        }

        fixed (IntPtr* pointer = items)
        {
            wasm_valtype_vec_new(&vec, (nuint)items.Length, pointer);
        }

        return vec;
    }

    [LibraryImport(Library)]
    private static partial IntPtr wasm_valtype_new(byte kind);

    [LibraryImport(Library)]
    private static partial IntPtr wasmtime_wasm_valtype_v128();

    [LibraryImport(Library)]
    private static partial void wasm_valtype_delete(IntPtr valType);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool wasmtime_wasm_valtype_equal(IntPtr a, IntPtr b);

    [LibraryImport(Library)]
    private static partial void wasm_valtype_vec_new(WasmValTypeVec* result, nuint size, IntPtr* data);

    [LibraryImport(Library)]
    private static partial void wasm_valtype_vec_new_empty(WasmValTypeVec* result);

    [LibraryImport(Library)]
    private static partial IntPtr wasm_functype_new(WasmValTypeVec* parameters, WasmValTypeVec* results);

    [LibraryImport(Library)]
    public static partial WasmValTypeVec* wasm_functype_params(IntPtr funcType);

    [LibraryImport(Library)]
    public static partial void wasm_functype_delete(IntPtr funcType);

    /// <summary>Takes ownership of <paramref name="funcType"/>.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasm_tagtype_new(IntPtr funcType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_tagtype_functype(IntPtr tagType);

    [LibraryImport(Library)]
    public static partial void wasm_tagtype_delete(IntPtr tagType);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_tag_new(IntPtr context, IntPtr tagType, WasmtimeTag* result);

    /// <summary>Returns a <c>wasm_tagtype_t*</c> that the caller owns.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_tag_type(IntPtr context, WasmtimeTag* tag);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_tag_eq(IntPtr context, WasmtimeTag* a, WasmtimeTag* b);

    /// <summary>Borrows <paramref name="fields"/>. The caller owns and unroots the result.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_exnref_new(
        IntPtr context, WasmtimeTag* tag, WasmtimeVal* fields, nuint fieldCount, WasmtimeExnRef* result);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_exnref_tag(IntPtr context, WasmtimeExnRef* exception, WasmtimeTag* result);

    [LibraryImport(Library)]
    public static partial nuint wasmtime_exnref_field_count(IntPtr context, WasmtimeExnRef* exception);

    /// <summary>The caller owns the value and unroots it with <see cref="wasmtime_val_unroot"/>.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_exnref_field(
        IntPtr context, WasmtimeExnRef* exception, nuint index, WasmtimeVal* result);

    /// <summary>The exception's GC heap reference. Two roots of one live exception
    /// give the same value.</summary>
    [LibraryImport(Library)]
    public static partial uint wasmtime_exnref_to_raw(IntPtr context, WasmtimeExnRef* exception);

    // Drops an Arc-counted root, so any thread may call it.
    [LibraryImport(Library)]
    public static partial void wasmtime_exnref_unroot(WasmtimeExnRef* exception);

    /// <summary>Borrows <paramref name="exception"/>. A host function returns the trap.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_context_set_exception(IntPtr context, WasmtimeExnRef* exception);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_context_take_exception(IntPtr context, WasmtimeExnRef* result);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_context_has_exception(IntPtr context);

    /// <summary>On failure, Wasmtime has already run <paramref name="finalizer"/> on
    /// <paramref name="data"/>.</summary>
    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_externref_new(
        IntPtr context, IntPtr data, delegate* unmanaged[Cdecl]<IntPtr, void> finalizer, WasmtimeExternRef* result);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_externref_data(IntPtr context, WasmtimeExternRef* reference);

    [LibraryImport(Library)]
    public static partial void wasmtime_externref_unroot(WasmtimeExternRef* reference);

    [LibraryImport(Library)]
    public static partial void wasmtime_val_unroot(WasmtimeVal* value);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_linker_define(
        IntPtr linker, IntPtr context, byte* module, nuint moduleLength, byte* name, nuint nameLength,
        WasmtimeExtern* item);

    /// <summary>Borrows <paramref name="funcType"/>. Wasmtime owns <paramref name="env"/>
    /// from this call on and runs <paramref name="finalizer"/> on it, even when the
    /// definition fails.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_linker_define_func(
        IntPtr linker, byte* module, nuint moduleLength, byte* name, nuint nameLength, IntPtr funcType,
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, WasmtimeVal*, nuint, WasmtimeVal*, nuint, IntPtr> callback,
        IntPtr env,
        delegate* unmanaged[Cdecl]<IntPtr, void> finalizer);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_linker_get(
        IntPtr linker, IntPtr context, byte* module, nuint moduleLength, byte* name, nuint nameLength,
        WasmtimeExtern* result);

    [LibraryImport(Library)]
    public static partial void wasmtime_extern_delete(WasmtimeExtern* item);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_caller_context(IntPtr caller);

    [LibraryImport(Library)]
    private static partial void wasmtime_error_message(IntPtr error, WasmByteVec* message);

    [LibraryImport(Library)]
    private static partial void wasmtime_error_delete(IntPtr error);

    [LibraryImport(Library)]
    private static partial void wasm_byte_vec_delete(WasmByteVec* vec);

    [LibraryImport(Library)]
    private static partial IntPtr wasmtime_trap_new(byte* message, nuint length);

    [LibraryImport(Library)]
    public static partial void wasm_trap_delete(IntPtr trap);
}

/// <summary><c>wasmtime_tag_t</c>. It identifies a tag in one store only: passing it
/// with another store's context may abort the process.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeTag
{
    [FieldOffset(0)]
    public ulong StoreId;

    [FieldOffset(8)]
    private uint _private1;

    [FieldOffset(16)]
    private uint _private2;
}

/// <summary><c>wasmtime_exnref_t</c>: a root of an exception object. A store ID of zero is null.</summary>
[StructLayout(LayoutKind.Sequential, Size = 24)]
internal struct WasmtimeExnRef
{
    public ulong StoreId;
    private uint _private1;
    private uint _private2;
    private IntPtr _private3;
}

/// <summary><c>wasmtime_externref_t</c>: a root of an external reference. A store ID of zero is null.</summary>
[StructLayout(LayoutKind.Sequential, Size = 24)]
internal struct WasmtimeExternRef
{
    public ulong StoreId;
    private uint _private1;
    private uint _private2;
    private IntPtr _private3;
}

/// <summary><c>wasmtime_val_t</c>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct WasmtimeVal
{
    public const byte KindI32 = 0;
    public const byte KindI64 = 1;
    public const byte KindF32 = 2;
    public const byte KindF64 = 3;
    public const byte KindV128 = 4;
    public const byte KindFuncRef = 5;
    public const byte KindExternRef = 6;

    [FieldOffset(0)]
    public byte Kind;

    [FieldOffset(8)]
    public int I32;

    [FieldOffset(8)]
    public long I64;

    // f32 and f64 travel as their bit patterns.
    [FieldOffset(8)]
    public uint F32Bits;

    [FieldOffset(8)]
    public ulong F64Bits;

    [FieldOffset(8)]
    public WasmtimeExternRef ExternRef;

    // The first field of wasmtime_func_t. Zero means a null funcref.
    [FieldOffset(8)]
    public ulong FuncRefStoreId;
}

/// <summary><c>wasmtime_extern_t</c>, with only the tag case declared.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct WasmtimeExtern
{
    [FieldOffset(0)]
    public byte Kind;

    [FieldOffset(8)]
    public WasmtimeTag Tag;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WasmByteVec
{
    public nuint Size;
    public byte* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WasmValTypeVec
{
    public nuint Size;
    public IntPtr* Data;
}
