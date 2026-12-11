// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Kernel;

/// <summary>What a heap cell holds. The JS object kinds are contiguous.</summary>
internal enum CellKind : byte
{
    /// <summary>Not allocated. Fresh block memory is zero, so it reads as free.</summary>
    Free = 0,
    Object = 1,
    Array = 2,
    Function = 3,
    NativeFunction = 4,
    HostObject = 5,
    ArrayIterator = 6,

    /// <summary>The getter and setter of one accessor property.</summary>
    Accessor = 8,

    /// <summary>One captured variable.</summary>
    Box = 9,

    /// <summary>An array of values that fills its cell: elements, extra
    /// property slots, or the captured boxes of a closure.</summary>
    Values = 10,
    String = 11,

    /// <summary>The iterator and <c>next</c> method of a running for-of loop.</summary>
    ForOfRecord = 12,
}

/// <summary>
/// Cell layout. Every cell starts with an 8-byte header: kind, flags, size
/// class, inline slot capacity, and a 32-bit word. The word is the shape id
/// of a JS object and zero for every other kind, so a shape id match proves
/// both that the cell is a JS object and where its slots are.
/// </summary>
internal static unsafe class Cell
{
    public const int HeaderSize = 8;
    public const int FlagsOffset = 1;
    public const int SizeClassOffset = 2;
    public const int InlineCapacityOffset = 3;
    public const int ShapeIdOffset = 4;

    public const byte MarkFlag = 1;

    /// <summary>Some shape names this object as its prototype.</summary>
    public const byte PrototypeFlag = 2;

    // Every JS object: a Values cell with the slots that do not fit inline, or Undefined.
    public const int AuxOffset = 8;

    public const int ObjectSlots = 16;

    public const int ArrayElements = 16;
    public const int ArrayLength = 24;
    public const int ArrayCapacity = 28;
    public const int ArraySlots = 32;

    public const int FunctionUpvalues = 16;
    public const int FunctionInfo = 24;

    // The prototype value last used to construct, kept only for comparison, and the root shape for it.
    public const int FunctionConstructProto = 32;
    public const int FunctionConstructShape = 40;
    public const int FunctionConstructEpoch = 44;
    public const int FunctionSlots = 48;

    public const int NativeEntry = 16;
    public const int NativeBehavior = 24;
    public const int NativeSlots = 32;

    public const int HostPeer = 16;
    public const int HostSlots = 24;

    public const int IteratorTarget = 16;
    public const int IteratorIndex = 24;
    public const int IteratorSlots = 32;

    public const int AccessorGetter = 8;
    public const int AccessorSetter = 16;
    public const int AccessorSize = 24;

    public const int BoxValue = 8;
    public const int BoxSize = 16;

    public const int ValuesItems = 8;

    public const int StringLength = 8;
    public const int StringChars = 16;

    public const int ForOfIterator = 8;
    public const int ForOfNext = 16;
    public const int ForOfDone = 24;
    public const int ForOfSize = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CellKind Kind(byte* cell) => (CellKind)(*cell);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsObjectKind(CellKind kind) => (uint)(kind - CellKind.Object) <= CellKind.ArrayIterator - CellKind.Object;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ShapeId(byte* cell) => *(uint*)(cell + ShapeIdOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref Value Field(byte* cell, int offset) => ref *(Value*)(cell + offset);

    public static int SlotBase(CellKind kind) => kind switch
    {
        CellKind.Object => ObjectSlots,
        CellKind.Array => ArraySlots,
        CellKind.Function => FunctionSlots,
        CellKind.NativeFunction => NativeSlots,
        CellKind.HostObject => HostSlots,
        CellKind.ArrayIterator => IteratorSlots,
        _ => throw new InvalidOperationException($"A {kind} cell has no property slots."),
    };

    /// <summary>True when the value is a JS object.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsObject(Value value) => value.IsCell && IsObjectKind(Kind(value.AsCell));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Is(Value value, CellKind kind) => value.IsCell && Kind(value.AsCell) == kind;
}
