// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Js.Runtime;
using WasmEngine = Wasmtime.Engine;
using WasmStore = Wasmtime.Store;

namespace Starling.Bindings;

/// <summary>
/// The libwasmtime C API that Starling calls for modules, linking, instances, functions,
/// tables, memories, globals, tags and exceptions. Wasmtime.Dotnet supplies the engine, the store
/// and one parameterless host function: its module, instance and function types read value types through
/// <c>wasm_valtype_kind</c>, which aborts the process for exnref and the GC reference
/// types that a page's module may use. The declarations and layouts follow the C
/// headers of the Wasmtime release in the Wasmtime package.
/// </summary>
internal static unsafe partial class WasmtimeNative
{
    // Wasmtime.Dotnet imports the same name, so both bind to one library image.
    private const string Library = "wasmtime";

    // wasmtime_extern_kind_t, the kind of an instance's export or a linker definition.
    public const byte ExternKindFunc = 0;
    public const byte ExternKindGlobal = 1;
    public const byte ExternKindTable = 2;
    public const byte ExternKindMemory = 3;
    public const byte ExternKindTag = 5;

    // wasm_externkind_t, the kind of a module's import or export type. It numbers tags
    // differently from wasmtime_extern_kind_t.
    public const byte ExternTypeFunc = 0;
    public const byte ExternTypeGlobal = 1;
    public const byte ExternTypeTable = 2;
    public const byte ExternTypeMemory = 3;
    public const byte ExternTypeTag = 4;

    private const byte WasmPageSizeLog2 = 16;

    // Wasmtime.Dotnet keeps the context and engine pointers private. UnsafeAccessor
    // reaches the IntPtr field. It cannot reach Engine.handle, a SafeHandle of a
    // non-public type, so reflection with a literal name reads that field. The
    // trimmer keeps a field named that way.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "contextHandle")]
    private static extern ref IntPtr StoreContextField(WasmStore store);

    private static readonly FieldInfo? EngineHandleField =
        typeof(WasmEngine).GetField("handle", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>The store's <c>wasmtime_context_t*</c>.</summary>
    /// <exception cref="MissingFieldException">The Wasmtime package renamed the field.</exception>
    public static IntPtr Context(WasmStore store) => StoreContextField(store);

    /// <summary>The engine's <c>wasm_engine_t*</c>. The caller keeps the engine alive
    /// while it uses the pointer.</summary>
    /// <exception cref="InvalidOperationException">The Wasmtime package changed the field.</exception>
    public static IntPtr EngineHandle(WasmEngine engine)
    {
        if (EngineHandleField?.GetValue(engine) is not SafeHandle handle)
        {
            throw new InvalidOperationException(
                "Wasmtime.Engine has no SafeHandle field named 'handle'. The Wasmtime package changed its internals.");
        }

        return handle.DangerousGetHandle();
    }

    /// <summary>The message of <paramref name="error"/>, a <c>wasmtime_error_t*</c>, which this deletes.</summary>
    public static string TakeErrorMessage(IntPtr error)
    {
        WasmByteVec message;
        wasmtime_error_message(error, &message);
        var text = ReadUtf8(message.Data, checked((int)message.Size));
        wasm_byte_vec_delete(&message);
        wasmtime_error_delete(error);
        return text;
    }

    /// <summary>The message of <paramref name="trap"/>, a <c>wasm_trap_t*</c>, which this deletes.</summary>
    public static string TakeTrapMessage(IntPtr trap)
    {
        WasmByteVec message;
        wasm_trap_message(trap, &message);
        var size = checked((int)message.Size);

        // wasm_message_t counts a trailing NUL.
        if (size > 0 && message.Data[size - 1] == 0)
        {
            size--;
        }

        var text = ReadUtf8(message.Data, size);
        wasm_byte_vec_delete(&message);
        wasm_trap_delete(trap);
        return text;
    }

    /// <summary>The UTF-8 text of a borrowed <c>wasm_name_t</c>.</summary>
    public static string ReadName(WasmByteVec* name) => ReadUtf8(name->Data, checked((int)name->Size));

    // An empty vector may have a null data pointer, which Encoding rejects.
    private static string ReadUtf8(byte* data, int length) => length == 0 ? "" : Encoding.UTF8.GetString(data, length);

    /// <summary>The parameter and result types of a borrowed <c>wasm_functype_t*</c>.</summary>
    public static WasmFunctionSignature ReadSignature(IntPtr funcType) =>
        new(ClassifyValTypes(wasm_functype_params(funcType)), ClassifyValTypes(wasm_functype_results(funcType)));

    private static ImmutableArray<WasmValueType> ClassifyValTypes(WasmValTypeVec* types)
    {
        var builder = ImmutableArray.CreateBuilder<WasmValueType>(checked((int)types->Size));
        for (nuint i = 0; i < types->Size; i++)
        {
            builder.Add(ClassifyValType(types->Data[i]));
        }

        return builder.MoveToImmutable();
    }

    /// <summary>A new <c>wasm_memorytype_t*</c> of 64 KiB pages that the caller owns.</summary>
    public static IntPtr NewMemoryType(ulong minimum, ulong? maximum)
    {
        IntPtr memoryType;
        ThrowIfError(
            wasmtime_memorytype_new(
                minimum, maximum.HasValue, maximum ?? 0, is64: false, shared: false, WasmPageSizeLog2, &memoryType),
            "Creating a memory type");
        return memoryType;
    }

    /// <summary>Throws when <paramref name="error"/> is a <c>wasmtime_error_t*</c>, which this deletes.</summary>
    public static void ThrowIfError(IntPtr error, string operation)
    {
        if (error == IntPtr.Zero)
        {
            return;
        }

        throw new InvalidOperationException($"{operation} failed: {TakeErrorMessage(error)}");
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
    public static partial IntPtr wasmtime_module_new(IntPtr engine, byte* wasm, nuint length, IntPtr* module);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_module_validate(IntPtr engine, byte* wasm, nuint length);

    [LibraryImport(Library)]
    public static partial void wasmtime_module_delete(IntPtr module);

    /// <summary>The caller owns the vector and deletes it with <see cref="wasm_importtype_vec_delete"/>.</summary>
    [LibraryImport(Library)]
    public static partial void wasmtime_module_imports(IntPtr module, WasmPointerVec* imports);

    /// <summary>The caller owns the vector and deletes it with <see cref="wasm_exporttype_vec_delete"/>.</summary>
    [LibraryImport(Library)]
    public static partial void wasmtime_module_exports(IntPtr module, WasmPointerVec* exports);

    [LibraryImport(Library)]
    public static partial void wasm_importtype_vec_delete(WasmPointerVec* imports);

    [LibraryImport(Library)]
    public static partial void wasm_exporttype_vec_delete(WasmPointerVec* exports);

    [LibraryImport(Library)]
    public static partial WasmByteVec* wasm_importtype_module(IntPtr importType);

    [LibraryImport(Library)]
    public static partial WasmByteVec* wasm_importtype_name(IntPtr importType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_importtype_type(IntPtr importType);

    [LibraryImport(Library)]
    public static partial WasmByteVec* wasm_exporttype_name(IntPtr exportType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_exporttype_type(IntPtr exportType);

    [LibraryImport(Library)]
    public static partial byte wasm_externtype_kind(IntPtr externType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_externtype_as_functype_const(IntPtr externType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_externtype_as_tabletype_const(IntPtr externType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_externtype_as_memorytype_const(IntPtr externType);

    [LibraryImport(Library)]
    private static partial WasmValTypeVec* wasm_functype_results(IntPtr funcType);

    /// <summary>Borrowed from the table type.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasm_tabletype_element(IntPtr tableType);

    /// <summary>Takes ownership of <paramref name="element"/>.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasm_tabletype_new(IntPtr element, WasmLimits* limits);

    [LibraryImport(Library)]
    public static partial void wasm_tabletype_delete(IntPtr tableType);

    [LibraryImport(Library)]
    private static partial IntPtr wasmtime_memorytype_new(
        ulong minimum,
        [MarshalAs(UnmanagedType.U1)] bool hasMaximum,
        ulong maximum,
        [MarshalAs(UnmanagedType.U1)] bool is64,
        [MarshalAs(UnmanagedType.U1)] bool shared,
        byte pageSizeLog2,
        IntPtr* memoryType);

    [LibraryImport(Library)]
    public static partial ulong wasmtime_memorytype_minimum(IntPtr memoryType);

    [LibraryImport(Library)]
    public static partial void wasm_memorytype_delete(IntPtr memoryType);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_linker_new(IntPtr engine);

    [LibraryImport(Library)]
    public static partial void wasmtime_linker_delete(IntPtr linker);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_linker_instantiate(
        IntPtr linker, IntPtr context, IntPtr module, WasmtimeInstance* instance, IntPtr* trap);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_instance_export_get(
        IntPtr context, WasmtimeInstance* instance, byte* name, nuint nameLength, WasmtimeExtern* item);

    /// <summary>Returns a <c>wasm_functype_t*</c> that the caller owns.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_func_type(IntPtr context, WasmtimeFunc* function);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_func_call(
        IntPtr context, WasmtimeFunc* function, WasmtimeVal* args, nuint argCount,
        WasmtimeVal* results, nuint resultCount, IntPtr* trap);

    /// <summary>A <c>VMFuncRef</c> address. An imported function can have more than one address.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_func_to_raw(IntPtr context, WasmtimeFunc* function);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_externtype_as_globaltype_const(IntPtr externType);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_globaltype_content(IntPtr type);

    [LibraryImport(Library)]
    public static partial byte wasm_globaltype_mutability(IntPtr type);

    [LibraryImport(Library)]
    public static partial IntPtr wasm_globaltype_new(IntPtr content, byte mutability);

    [LibraryImport(Library)]
    public static partial void wasm_globaltype_delete(IntPtr type);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_global_new(IntPtr context, IntPtr type, WasmtimeVal* value, WasmtimeGlobal* global);

    [LibraryImport(Library)]
    public static partial void wasmtime_global_get(IntPtr context, WasmtimeGlobal* global, WasmtimeVal* value);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_global_set(IntPtr context, WasmtimeGlobal* global, WasmtimeVal* value);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_table_new(
        IntPtr context, IntPtr tableType, WasmtimeVal* initial, WasmtimeTable* table);

    /// <summary>Returns a <c>wasm_tabletype_t*</c> that the caller owns.</summary>
    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_table_type(IntPtr context, WasmtimeTable* table);

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool wasmtime_table_get(IntPtr context, WasmtimeTable* table, ulong index, WasmtimeVal* value);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_table_set(IntPtr context, WasmtimeTable* table, ulong index, WasmtimeVal* value);

    [LibraryImport(Library)]
    public static partial ulong wasmtime_table_size(IntPtr context, WasmtimeTable* table);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_table_grow(
        IntPtr context, WasmtimeTable* table, ulong delta, WasmtimeVal* initial, ulong* previousSize);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_memory_new(IntPtr context, IntPtr memoryType, WasmtimeMemory* memory);

    [LibraryImport(Library)]
    public static partial byte* wasmtime_memory_data(IntPtr context, WasmtimeMemory* memory);

    [LibraryImport(Library)]
    public static partial nuint wasmtime_memory_data_size(IntPtr context, WasmtimeMemory* memory);

    /// <summary>The size in pages.</summary>
    [LibraryImport(Library)]
    public static partial ulong wasmtime_memory_size(IntPtr context, WasmtimeMemory* memory);

    [LibraryImport(Library)]
    public static partial IntPtr wasmtime_memory_grow(
        IntPtr context, WasmtimeMemory* memory, ulong delta, ulong* previousSize);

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
    private static partial void wasm_trap_message(IntPtr trap, WasmByteVec* message);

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

    /// <summary>A store ID of zero is a null funcref.</summary>
    [FieldOffset(8)]
    public WasmtimeFunc FuncRef;
}

/// <summary><c>wasmtime_extern_t</c>, without the shared memory case.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct WasmtimeExtern
{
    [FieldOffset(0)]
    public byte Kind;

    [FieldOffset(8)]
    public WasmtimeFunc Func;

    [FieldOffset(8)]
    public WasmtimeGlobal Global;

    [FieldOffset(8)]
    public WasmtimeTable Table;

    [FieldOffset(8)]
    public WasmtimeMemory Memory;

    [FieldOffset(8)]
    public WasmtimeTag Tag;
}

// The function, table, memory and instance handles index into one store. Passing one
// with another store's context may abort the process, so each owner checks the store.

/// <summary><c>wasmtime_func_t</c>. A store ID of zero is a null funcref.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct WasmtimeFunc
{
    public ulong StoreId;
    private IntPtr _private;
}

/// <summary><c>wasmtime_global_t</c>. Compare the fields, excluding trailing padding.</summary>
[StructLayout(LayoutKind.Sequential, Size = 24)]
internal struct WasmtimeGlobal
{
    private ulong _store;
    private uint _private1;
    private uint _private2;
    private uint _private3;

    public readonly (ulong, uint, uint, uint) Identity => (_store, _private1, _private2, _private3);
}

/// <summary><c>wasmtime_table_t</c>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeTable
{
    [FieldOffset(0)]
    public ulong StoreId;

    [FieldOffset(8)]
    private uint _private1;

    [FieldOffset(16)]
    private uint _private2;
}

/// <summary><c>wasmtime_memory_t</c>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeMemory
{
    [FieldOffset(0)]
    public ulong StoreId;

    [FieldOffset(8)]
    private uint _private1;

    [FieldOffset(16)]
    private uint _private2;

    /// <summary>Equal for two handles to the same memory, however each was obtained.</summary>
    public readonly (ulong, uint, uint) Identity => (StoreId, _private1, _private2);
}

/// <summary><c>wasmtime_instance_t</c>.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct WasmtimeInstance
{
    public ulong StoreId;
    private nuint _private;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WasmLimits
{
    public uint Minimum;
    public uint Maximum;
}

/// <summary>A <c>wasm_importtype_vec_t</c> or <c>wasm_exporttype_vec_t</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WasmPointerVec
{
    public nuint Size;
    public IntPtr* Data;
}

/// <summary>Owns a <c>wasmtime_module_t*</c>. Modules are reference counted, so any thread may release one.</summary>
internal sealed class WasmtimeModuleHandle : SafeHandle
{
    public WasmtimeModuleHandle(IntPtr module, byte[] bytes)
        : base(IntPtr.Zero, ownsHandle: true)
    {
        SetHandle(module);
        ExportFunctions = ReadExportFunctions(bytes);
    }

    public int[] ExportFunctions { get; }

    // The C API describes exports in declaration order but omits their function indices.
    // Read just the export section after validation. Never retain the module byte array.
    private static int[] ReadExportFunctions(byte[] bytes)
    {
        var reader = new Starling.Wasm.Reader(bytes);
        reader.Skip(8);
        var hasImports = false;
        while (!reader.Eof)
        {
            var section = reader.ReadByte();
            var length = reader.ReadU32();
            if (section == 2)
            {
                hasImports = true;
            }

            if (section != 7)
            {
                reader.Skip(length);
                continue;
            }

            if (!hasImports)
            {
                return [];
            }

            var indices = new int[reader.ReadCount()];
            for (var i = 0; i < indices.Length; i++)
            {
                reader.Skip(reader.ReadU32());
                var kind = reader.ReadByte();
                var index = reader.ReadU32();
                indices[i] = kind == WasmtimeNative.ExternTypeFunc ? checked((int)index) : -1;
            }

            return indices;
        }

        return [];
    }

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.wasmtime_module_delete(handle);
        return true;
    }
}

/// <summary>Owns a <c>wasmtime_linker_t*</c>.</summary>
internal sealed class WasmtimeLinkerHandle : SafeHandle
{
    // Function indices count only function imports, including plain script callbacks.
    public List<JsObject?> ImportedFunctions { get; } = [];

    public WasmtimeLinkerHandle(IntPtr linker)
        : base(IntPtr.Zero, ownsHandle: true) => SetHandle(linker);

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.wasmtime_linker_delete(handle);
        return true;
    }
}

/// <summary>A function type as the JS API sees it.</summary>
internal sealed record WasmFunctionSignature(ImmutableArray<WasmValueType> Parameters, ImmutableArray<WasmValueType> Results)
{
    /// <summary>Whether script can pass every parameter and result. [WASM-JS-API] makes a call
    /// with a v128 or exnref a TypeError. Starling also has no conversion for references.</summary>
    public bool ScriptCanCall => Parameters.All(IsNumeric) && Results.All(IsNumeric);

    private static bool IsNumeric(WasmValueType type) =>
        type is WasmValueType.I32 or WasmValueType.I64 or WasmValueType.F32 or WasmValueType.F64;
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
