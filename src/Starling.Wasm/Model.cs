// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Wasm;

public enum WasmEdition { Core10, Core20, Core30 }

public enum ValType : byte
{
    ExternRef = 0x6F,
    FuncRef = 0x70,
    V128 = 0x7B,
    F64 = 0x7C,
    F32 = 0x7D,
    I64 = 0x7E,
    I32 = 0x7F,
}

public sealed class ExternId(ulong id)
{
    public ulong Id { get; } = id;
}

public sealed class I31Obj(int value)
{
    public int Value { get; } = value;
}

public sealed class StructObj
{
    internal StructObj(int typeIndex, CompType[] types, Slot[] fields)
    {
        TypeIndex = typeIndex;
        Types = types;
        Fields = fields;
    }

    public int TypeIndex { get; }
    internal CompType[] Types { get; }
    internal Slot[] Fields { get; }
    public ulong Id { get; set; }
}

public sealed class ArrayObj
{
    internal ArrayObj(int typeIndex, CompType[] types, Slot[] items)
    {
        TypeIndex = typeIndex;
        Types = types;
        Items = items;
    }

    public int TypeIndex { get; }
    internal CompType[] Types { get; }
    internal Slot[] Items { get; }
    public ulong Id { get; set; }
}

// A host extern internalized to anyref. It is not a subtype of eq.
public sealed class AnyHost(ulong id)
{
    public ulong Id { get; } = id;
}

// An internal reference externalized to externref. HostId is set for host values.
public sealed class ExternWrap(object inner, ulong hostId)
{
    public object Inner { get; } = inner;
    public ulong HostId { get; } = hostId;
}

public enum TrapCode
{
    Unreachable,
    MemoryBounds,
    DivideByZero,
    IntegerOverflow,
    InvalidConversion,
    TableBounds,
    UninitializedElement,
    IndirectCallTypeMismatch,
    ArrayBounds,
    CastFailure,
    NullReference,
}

// Each failure kind fixes its own message, so the standard constructor set does not apply.
#pragma warning disable RCS1194
public abstract class WasmRuntimeException(string message) : Exception(message);

public sealed class MalformedException(string message) : WasmRuntimeException(message);
public sealed class InvalidException(string message) : WasmRuntimeException(message);
public sealed class UnlinkableException(string message) : WasmRuntimeException(message);
public sealed class ExhaustionException() : WasmRuntimeException("call stack exhausted");
public sealed class UncaughtException(string message = "uncaught exception") : WasmRuntimeException(message)
{
    internal UncaughtException(ExnObj exn) : this() => Exn = exn;
    internal ExnObj? Exn { get; }
}

public sealed class TrapException(TrapCode code, bool duringInit = false) : WasmRuntimeException(code.ToString())
{
    public TrapCode Code { get; } = code;
    public bool DuringInit { get; } = duringInit;
}
#pragma warning restore RCS1194

public readonly record struct WasmValue(ValType Type, ulong Bits, ulong High = 0, bool Null = false)
{
    public object? Ref { get; init; }
    // Static heap kind of a reference result. Nulls keep this kind when reported to the host.
    public HeapKind? Shape { get; init; }

    public static WasmValue FromRef(ValType type, ulong? id) =>
        new(type, id ?? 0, Null: id is null) { Ref = id is ulong value ? new ExternId(value) : null };

    public static WasmValue FromInt32(int value) => new(ValType.I32, unchecked((uint)value));

    /// <summary>The value of an <c>i32</c>, as a signed integer.</summary>
    /// <exception cref="InvalidOperationException">The value is not an <c>i32</c>.</exception>
    public int ToInt32() => Type == ValType.I32
        ? unchecked((int)(uint)Bits)
        : throw new InvalidOperationException($"The value is {Type}, not I32.");
}

struct Slot
{
    public ulong Lo;
    public ulong Hi;
    public object? Ref;
    // Bottom heap of a null reference. Ignored when Ref is set.
    public HeapKind NullHeap;
    public Slot(ulong lo) => Lo = lo;
}

enum ExternalKind : byte { Func, Table, Memory, Global, Tag }

enum StackType : byte { I32, I64, F32, F64, V128, FuncRef, ExternRef, Bot, Ref }

public enum HeapKind : byte
{
    Def = 0,
    Exn = 0x69,
    Array = 0x6A,
    Struct = 0x6B,
    I31 = 0x6C,
    Eq = 0x6D,
    Any = 0x6E,
    Extern = 0x6F,
    Func = 0x70,
    None = 0x71,
    NoExtern = 0x72,
    NoFunc = 0x73,
    NoExn = 0x74,
}

readonly struct RType : IEquatable<RType>
{
    public bool Nullable { get; init; }
    public HeapKind Heap { get; init; }
    public int Index { get; init; }

    public bool Equals(RType other) => Nullable == other.Nullable && Heap == other.Heap && Index == other.Index;
    public override bool Equals(object? obj) => obj is RType other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Nullable, (byte)Heap, Index);
}

readonly struct VTy : IEquatable<VTy>
{
    public StackType Kind { get; init; }
    public RType Ref { get; init; }
    public bool IsRef => Kind is StackType.FuncRef or StackType.ExternRef or StackType.Ref;

    public static implicit operator VTy(StackType kind) => new() { Kind = kind };
    public static VTy FromRef(RType type) => new() { Kind = StackType.Ref, Ref = type };

    public bool Equals(VTy other) => Kind == other.Kind && (Kind != StackType.Ref || Ref.Equals(other.Ref));
    public override bool Equals(object? obj) => obj is VTy other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Kind, Ref);
    public static bool operator ==(VTy left, VTy right) => left.Equals(right);
    public static bool operator !=(VTy left, VTy right) => !left.Equals(right);
}

enum ControlKind : byte { Func, Block, Loop, If, Else, Try }

sealed class FuncType
{
    public VTy[] Params { get; init; } = [];
    public VTy[] Results { get; init; } = [];

    public bool Equals(FuncType other) =>
        Params.AsSpan().SequenceEqual(other.Params) && Results.AsSpan().SequenceEqual(other.Results);
}

enum CompKind : byte { Func, Struct, Array }

sealed class FieldType
{
    public bool Mutable;
    public int Pack;
    public VTy Type;
}

sealed class CompType
{
    public CompKind Kind;
    public bool Final = true;
    public int Super = -1;
    public int RecStart;
    public int RecCount = 1;
    public FuncType Func = new();
    public FieldType[] Fields = [];
}

readonly struct Limits(ulong min, ulong? max, bool index64 = false)
{
    public ulong Min { get; } = min;
    public ulong? Max { get; } = max;
    public bool Index64 { get; } = index64;
}

readonly struct GlobalType(ValType type, bool mutable, VTy value = default)
{
    public ValType Type { get; } = type;
    public bool Mutable { get; } = mutable;
    public VTy Value { get; } = value;
}

sealed class ImportDesc
{
    public required string Module { get; init; }
    public required string Name { get; init; }
    public ExternalKind Kind { get; init; }
    public int TypeIndex { get; init; }
    public Limits Limits { get; init; }
    public GlobalType Global { get; init; }
    public ValType Elem { get; init; }
    public VTy ElemValue { get; init; }
}

sealed class ExportDesc
{
    public required string Name { get; init; }
    public ExternalKind Kind { get; init; }
    public int Index { get; init; }
}

struct Instr
{
    public byte Op;
    public int A;
    public int B;
    public int D;
    public ulong Imm;
    public ulong ImmHi;
}

struct Branch
{
    public int Pc;
    public int Arity;
    public int Height;
}

// A try_table covers [Start, End) in its function body. Catches are outside that label.
sealed class TryHandler
{
    public int Start;
    public int End;
    public ExnCatch[] Catches = [];
}

struct ExnCatch
{
    public byte Kind;
    public int Tag;
    public int Branch;
}

sealed class Compiled
{
    public Instr[] Code { get; init; } = [];
    public Branch[] Branches { get; init; } = [];
    public int Locals { get; init; }
    public int Params { get; init; }
    // Bottom heap for each local. Empty when every local is a number.
    public HeapKind[] LocalNulls { get; init; } = [];
    public TryHandler[] Handlers { get; init; } = [];
}

sealed class GlobalInit
{
    public GlobalType Type { get; init; }
    public Compiled Expr { get; init; } = new();
}

sealed class ElementSegment
{
    public int Mode;
    public int Table;
    public ValType Type { get; init; } = ValType.FuncRef;
    public VTy Elem { get; init; }
    public Compiled Offset { get; init; } = new();
    public int[] Funcs { get; init; } = [];
    public Compiled[] Exprs { get; init; } = [];
}

sealed class DataSegment
{
    public int Mode;
    public int Memory;
    public Compiled Offset { get; init; } = new();
    public byte[] Bytes { get; init; } = [];
}

sealed class ModuleImage
{
    public CompType[] Types { get; init; } = [];
    public ImportDesc[] Imports { get; init; } = [];
    public int FuncImports { get; init; }
    public int TableImports { get; init; }
    public int MemoryImports { get; init; }
    public int GlobalImports { get; init; }
    public int[] DefinedFuncTypes { get; init; } = [];
    public WasmEdition Edition { get; init; }
    public ValType[] TableTypes { get; init; } = [];
    public VTy[] TableValues { get; init; } = [];
    public Limits[] DefinedTables { get; init; } = [];
    public ValType[] DefinedTableTypes { get; init; } = [];
    public VTy[] DefinedTableValues { get; init; } = [];
    public Limits? DefinedTable { get; init; }
    public Limits? DefinedMemory { get; init; }
    public Limits[] DefinedMemories { get; init; } = [];
    public Compiled?[] DefinedTableInits { get; init; } = [];
    public int[] TagTypes { get; init; } = [];
    public int TagImports { get; init; }
    public GlobalInit[] DefinedGlobals { get; init; } = [];
    public ExportDesc[] Exports { get; init; } = [];
    public int? Start { get; init; }
    public ElementSegment[] Elements { get; init; } = [];
    public Compiled[] Bodies { get; init; } = [];
    public DataSegment[] Data { get; init; } = [];
    public FuncType[] FuncTypes { get; init; } = [];
    public GlobalType[] Globals { get; init; } = [];
    public bool HasTable { get; init; }
    public bool HasMemory { get; init; }
}

static class WasmTypes
{
    public static RType AsRef(VTy type) => type.Kind switch
    {
        StackType.Ref => type.Ref,
        StackType.FuncRef => new RType { Nullable = true, Heap = HeapKind.Func },
        StackType.ExternRef => new RType { Nullable = true, Heap = HeapKind.Extern },
        _ => default,
    };

    public static ValType Concrete(VTy type) => type.Kind switch
    {
        StackType.I32 => ValType.I32,
        StackType.I64 => ValType.I64,
        StackType.F32 => ValType.F32,
        StackType.F64 => ValType.F64,
        StackType.V128 => ValType.V128,
        StackType.FuncRef => ValType.FuncRef,
        StackType.ExternRef => ValType.ExternRef,
        StackType.Ref => AsRef(type).Heap is HeapKind.Extern or HeapKind.NoExtern ? ValType.ExternRef : ValType.FuncRef,
        _ => ValType.I32,
    };

    public static HeapKind NullBottom(IReadOnlyList<CompType> types, RType type) => type.Heap switch
    {
        HeapKind.Func or HeapKind.NoFunc => HeapKind.NoFunc,
        HeapKind.Extern or HeapKind.NoExtern => HeapKind.NoExtern,
        HeapKind.Exn or HeapKind.NoExn => HeapKind.NoExn,
        HeapKind.Def when IsKind(types, type.Index, CompKind.Func) => HeapKind.NoFunc,
        _ => HeapKind.None,
    };

    public static HeapKind NullBottom(IReadOnlyList<CompType> types, VTy type) =>
        type.IsRef ? NullBottom(types, AsRef(type)) : HeapKind.None;

    public static bool RefTest(IReadOnlyList<CompType> actualTypes, RType actual, IReadOnlyList<CompType> expectTypes, RType expect) =>
        RefSub(actualTypes, actual, expectTypes, expect, new HashSet<(int, int, int)>());

    public static bool Assignable(IReadOnlyList<CompType> actualTypes, VTy actual, IReadOnlyList<CompType> expectTypes, VTy expect)
    {
        if (actual.Kind == StackType.Bot || expect.Kind == StackType.Bot)
        {
            return true;
        }

        if (!actual.IsRef && !expect.IsRef)
        {
            return actual.Kind == expect.Kind;
        }

        if (!actual.IsRef || !expect.IsRef)
        {
            return false;
        }

        return RefSub(actualTypes, AsRef(actual), expectTypes, AsRef(expect), new HashSet<(int, int, int)>());
    }

    static bool Assignable(IReadOnlyList<CompType> actualTypes, VTy actual, IReadOnlyList<CompType> expectTypes, VTy expect, HashSet<(int, int, int)> seen)
    {
        if (actual.Kind == StackType.Bot || expect.Kind == StackType.Bot)
        {
            return true;
        }

        if (!actual.IsRef && !expect.IsRef)
        {
            return actual.Kind == expect.Kind;
        }

        if (!actual.IsRef || !expect.IsRef)
        {
            return false;
        }

        return RefSub(actualTypes, AsRef(actual), expectTypes, AsRef(expect), seen);
    }

    public static bool Equivalent(IReadOnlyList<CompType> actualTypes, VTy actual, IReadOnlyList<CompType> expectTypes, VTy expect) =>
        Assignable(actualTypes, actual, expectTypes, expect) && Assignable(expectTypes, expect, actualTypes, actual);

    public static bool Accepts(IReadOnlyList<CompType> actualTypes, FuncType actual, IReadOnlyList<CompType> expectTypes, FuncType expect) =>
        FuncSub(actualTypes, actual, expectTypes, expect, new HashSet<(int, int, int)>());

    public static bool Matches(IReadOnlyList<CompType> types, int actual, int expect) =>
        Structurally(types, actual, types, expect, new HashSet<(int, int, int)>());

    static bool RefSub(IReadOnlyList<CompType> actualTypes, RType actual, IReadOnlyList<CompType> expectTypes, RType expect, HashSet<(int, int, int)> seen)
    {
        if (actual.Nullable && !expect.Nullable)
        {
            return false;
        }

        return HeapSub(actualTypes, actual, expectTypes, expect, seen);
    }

    static bool HeapSub(IReadOnlyList<CompType> actualTypes, RType actual, IReadOnlyList<CompType> expectTypes, RType expect, HashSet<(int, int, int)> seen)
    {
        if (actual.Heap == expect.Heap && actual.Index == expect.Index &&
            (actual.Heap != HeapKind.Def || ReferenceEquals(actualTypes, expectTypes)))
        {
            return true;
        }

        if (actual.Heap == HeapKind.NoFunc && expect.Heap == HeapKind.Func)
        {
            return true;
        }

        if (actual.Heap == HeapKind.NoFunc && expect.Heap == HeapKind.Def && IsKind(expectTypes, expect.Index, CompKind.Func))
        {
            return true;
        }

        if (actual.Heap == HeapKind.NoExtern && expect.Heap == HeapKind.Extern)
        {
            return true;
        }

        if (actual.Heap == HeapKind.NoExn && expect.Heap == HeapKind.Exn)
        {
            return true;
        }

        if (actual.Heap is HeapKind.None or HeapKind.I31 or HeapKind.Struct or HeapKind.Array &&
            expect.Heap is HeapKind.Eq or HeapKind.Any)
        {
            return true;
        }

        if (actual.Heap == HeapKind.Eq && expect.Heap == HeapKind.Any)
        {
            return true;
        }

        if (actual.Heap == HeapKind.None && expect.Heap is HeapKind.None or HeapKind.I31 or HeapKind.Struct or HeapKind.Array or HeapKind.Eq or HeapKind.Any)
        {
            return true;
        }

        if (actual.Heap == HeapKind.Def && expect.Heap == HeapKind.Func && IsKind(actualTypes, actual.Index, CompKind.Func))
        {
            return true;
        }

        if (actual.Heap == HeapKind.Def && expect.Heap == HeapKind.Struct && IsKind(actualTypes, actual.Index, CompKind.Struct))
        {
            return true;
        }

        if (actual.Heap == HeapKind.Def && expect.Heap == HeapKind.Array && IsKind(actualTypes, actual.Index, CompKind.Array))
        {
            return true;
        }

        if (actual.Heap == HeapKind.Def && expect.Heap is HeapKind.Eq or HeapKind.Any && IsAggregate(actualTypes, actual.Index))
        {
            return true;
        }

        if (actual.Heap == HeapKind.None && expect.Heap == HeapKind.Def && IsAggregate(expectTypes, expect.Index))
        {
            return true;
        }

        if (actual.Heap == HeapKind.Def && expect.Heap == HeapKind.Def &&
            InRange(actualTypes, actual.Index) && InRange(expectTypes, expect.Index))
        {
            return Canonical(actualTypes, actual.Index, expectTypes, expect.Index);
        }

        return false;
    }

    // Isorecursive identity plus the declared super chain. Group position is part of the identity.
    public static bool Canonical(IReadOnlyList<CompType> actualTypes, int actual, IReadOnlyList<CompType> expectTypes, int expect)
    {
        var guard = new HashSet<int>();
        int cur = actual;
        while (InRange(actualTypes, cur) && guard.Add(cur))
        {
            if (Iso(actualTypes, cur, expectTypes, expect, []))
            {
                return true;
            }

            cur = actualTypes[cur].Super;
        }
        return false;
    }

    static bool Iso(IReadOnlyList<CompType> aTypes, int a, IReadOnlyList<CompType> bTypes, int b, HashSet<(int, int)> seen)
    {
        if (!InRange(aTypes, a) || !InRange(bTypes, b))
        {
            return false;
        }

        if (ReferenceEquals(aTypes, bTypes) && a == b)
        {
            return true;
        }

        var left = aTypes[a];
        var right = bTypes[b];
        if (left.RecCount != right.RecCount || a - left.RecStart != b - right.RecStart)
        {
            return false;
        }

        // All comparisons in one traversal use the same two type lists in the same order.
        if (!seen.Add((left.RecStart, right.RecStart)))
        {
            return true;
        }

        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new InvalidException("type nesting too deep");
        }

        for (int i = 0; i < left.RecCount; i++)
        {
            if (!SameBody(aTypes, left.RecStart + i, bTypes, right.RecStart + i, left.RecStart, right.RecStart, seen))
            {
                return false;
            }
        }

        return true;
    }

    static bool SameBody(IReadOnlyList<CompType> aTypes, int a, IReadOnlyList<CompType> bTypes, int b, int aStart, int bStart, HashSet<(int, int)> seen)
    {
        var left = aTypes[a];
        var right = bTypes[b];
        if (left.Kind != right.Kind || left.Final != right.Final)
        {
            return false;
        }

        if (!SameIndex(aTypes, left.Super, aStart, left.RecCount, bTypes, right.Super, bStart, seen))
        {
            return false;
        }

        if (left.Kind == CompKind.Func)
        {
            return SameSig(aTypes, left.Func, aStart, left.RecCount, bTypes, right.Func, bStart, seen);
        }

        if (left.Fields.Length != right.Fields.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Fields.Length; i++)
        {
            var x = left.Fields[i];
            var y = right.Fields[i];
            if (x.Mutable != y.Mutable || x.Pack != y.Pack)
            {
                return false;
            }

            if (x.Pack == 0 && !SameVal(aTypes, x.Type, aStart, left.RecCount, bTypes, y.Type, bStart, seen))
            {
                return false;
            }
        }
        return true;
    }

    static bool SameSig(IReadOnlyList<CompType> aTypes, FuncType left, int aStart, int count, IReadOnlyList<CompType> bTypes, FuncType right, int bStart, HashSet<(int, int)> seen)
    {
        if (left.Params.Length != right.Params.Length || left.Results.Length != right.Results.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Params.Length; i++)
        {
            if (!SameVal(aTypes, left.Params[i], aStart, count, bTypes, right.Params[i], bStart, seen))
            {
                return false;
            }
        }

        for (int i = 0; i < left.Results.Length; i++)
        {
            if (!SameVal(aTypes, left.Results[i], aStart, count, bTypes, right.Results[i], bStart, seen))
            {
                return false;
            }
        }

        return true;
    }

    static bool SameVal(IReadOnlyList<CompType> aTypes, VTy left, int aStart, int count, IReadOnlyList<CompType> bTypes, VTy right, int bStart, HashSet<(int, int)> seen)
    {
        if (!left.IsRef || !right.IsRef)
        {
            return left.Kind == right.Kind;
        }

        var a = AsRef(left);
        var b = AsRef(right);
        if (a.Nullable != b.Nullable || a.Heap != b.Heap)
        {
            return false;
        }

        if (a.Heap != HeapKind.Def)
        {
            return true;
        }

        return SameIndex(aTypes, a.Index, aStart, count, bTypes, b.Index, bStart, seen);
    }

    static bool SameIndex(IReadOnlyList<CompType> aTypes, int aIndex, int aStart, int count, IReadOnlyList<CompType> bTypes, int bIndex, int bStart, HashSet<(int, int)> seen)
    {
        if (aIndex < 0 || bIndex < 0)
        {
            return aIndex < 0 && bIndex < 0;
        }

        bool insideA = aIndex >= aStart && aIndex < aStart + count;
        bool insideB = bIndex >= bStart && bIndex < bStart + count;
        if (insideA || insideB)
        {
            return insideA && insideB && aIndex - aStart == bIndex - bStart;
        }

        return Iso(aTypes, aIndex, bTypes, bIndex, seen);
    }

    static bool InRange(IReadOnlyList<CompType> types, int index) => (uint)index < (uint)types.Count;

    static bool IsKind(IReadOnlyList<CompType> types, int index, CompKind kind) =>
        InRange(types, index) && types[index].Kind == kind;

    static bool IsAggregate(IReadOnlyList<CompType> types, int index) =>
        IsKind(types, index, CompKind.Struct) || IsKind(types, index, CompKind.Array);

    static bool Nominal(IReadOnlyList<CompType> types, int actual, int expect)
    {
        var seen = new HashSet<int>();
        while (InRange(types, actual) && seen.Add(actual))
        {
            if (actual == expect)
            {
                return true;
            }

            actual = types[actual].Super;
        }
        return false;
    }

    static bool Structurally(IReadOnlyList<CompType> actualTypes, int actual, IReadOnlyList<CompType> expectTypes, int expect, HashSet<(int, int, int)> seen)
    {
        var left = actualTypes[actual];
        var right = expectTypes[expect];
        if (left.Kind != right.Kind)
        {
            return false;
        }

        if (left.Kind == CompKind.Func)
        {
            return FuncSub(actualTypes, left.Func, expectTypes, right.Func, seen);
        }

        if (left.Kind == CompKind.Array)
        {
            return left.Fields.Length == 1 && right.Fields.Length == 1 &&
                FieldSub(actualTypes, left.Fields[0], expectTypes, right.Fields[0], seen);
        }

        if (left.Fields.Length < right.Fields.Length)
        {
            return false;
        }

        for (int i = 0; i < right.Fields.Length; i++)
        {
            if (!FieldSub(actualTypes, left.Fields[i], expectTypes, right.Fields[i], seen))
            {
                return false;
            }
        }

        return true;
    }

    static bool FieldSub(IReadOnlyList<CompType> actualTypes, FieldType actual, IReadOnlyList<CompType> expectTypes, FieldType expect, HashSet<(int, int, int)> seen)
    {
        if (actual.Mutable != expect.Mutable || actual.Pack != expect.Pack)
        {
            return false;
        }

        if (actual.Pack != 0)
        {
            return true;
        }

        if (!Assignable(actualTypes, actual.Type, expectTypes, expect.Type, seen))
        {
            return false;
        }

        return !actual.Mutable || Assignable(expectTypes, expect.Type, actualTypes, actual.Type, seen);
    }

    static bool FuncSub(IReadOnlyList<CompType> actualTypes, FuncType actual, IReadOnlyList<CompType> expectTypes, FuncType expect, HashSet<(int, int, int)> seen)
    {
        if (actual.Params.Length != expect.Params.Length || actual.Results.Length != expect.Results.Length)
        {
            return false;
        }

        for (int i = 0; i < expect.Params.Length; i++)
        {
            if (!Assignable(expectTypes, expect.Params[i], actualTypes, actual.Params[i], seen))
            {
                return false;
            }
        }

        for (int i = 0; i < actual.Results.Length; i++)
        {
            if (!Assignable(actualTypes, actual.Results[i], expectTypes, expect.Results[i], seen))
            {
                return false;
            }
        }

        return true;
    }
}

static class Op
{
    public const byte Unreachable = 0x00;
    public const byte Nop = 0x01;
    public const byte Block = 0x02;
    public const byte Loop = 0x03;
    public const byte If = 0x04;
    public const byte Else = 0x05;
    public const byte Jump = 0x06;
    public const byte End = 0x0B;
    public const byte Br = 0x0C;
    public const byte BrIf = 0x0D;
    public const byte BrTable = 0x0E;
    public const byte Return = 0x0F;
    public const byte Call = 0x10;
    public const byte CallIndirect = 0x11;
    public const byte Drop = 0x1A;
    public const byte Select = 0x1B;
    public const byte LocalGet = 0x20;
    public const byte LocalSet = 0x21;
    public const byte LocalTee = 0x22;
    public const byte GlobalGet = 0x23;
    public const byte GlobalSet = 0x24;
}
