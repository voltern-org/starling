// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Kernel;

/// <summary>A JS value was thrown and no JS code caught it.</summary>
public sealed class KernelJsException : Exception
{
    public KernelJsException()
    {
    }

    public KernelJsException(string message)
        : base(message)
    {
    }

    public KernelJsException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Unwinds C# frames to the interpreter entry while a JS throw is in
/// flight. The thrown value is in the VM, where the collector sees it.</summary>
internal sealed class JsThrowSignal : Exception
{
    public JsThrowSignal()
    {
    }

    public JsThrowSignal(string message)
        : base(message)
    {
    }

    public JsThrowSignal(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// Object allocation and the property paths that inline caches do not answer.
// A method here that allocates says which of its arguments the caller roots.
public sealed unsafe partial class KernelVm
{
    /// <summary>Inline slots of an object from a literal or from <c>new</c>.</summary>
    internal const byte ObjectInlineCapacity = 4;

    // An index store may leave at most this many holes below it.
    private const uint MaxHoleRun = 1 << 16;

    internal Shape ShapeOf(byte* obj) => _shapes[Cell.ShapeId(obj)];

    /// <summary>The empty shape for a prototype. Marks the prototype, so that
    /// a change to it invalidates the inline caches that depend on it.</summary>
    internal Shape RootShape(Value prototype, CellKind kind, byte inlineCapacity)
    {
        if (prototype.IsCell)
        {
            prototype.AsCell[Cell.FlagsOffset] |= Cell.PrototypeFlag;
        }

        return _shapes.Root(prototype, kind, inlineCapacity);
    }

    /// <summary>Allocates a JS object of the shape's kind with no properties.
    /// The caller writes the fields of the kind before the next allocation.</summary>
    internal byte* AllocateObject(Shape shape)
    {
        var inlineCapacity = shape.InlineCapacity;
        var cell = AllocateCell(shape.SlotBase + (inlineCapacity << 3), shape.Kind);
        cell[Cell.InlineCapacityOffset] = inlineCapacity;
        *(uint*)(cell + Cell.ShapeIdOffset) = shape.Id;
        Cell.Field(cell, Cell.AuxOffset) = Value.Undefined;
        new Span<Value>(cell + shape.SlotBase, inlineCapacity).Fill(Value.Undefined);
        return cell;
    }

    internal byte* NewArray()
    {
        var array = AllocateObject(_arrayShape);
        Cell.Field(array, Cell.ArrayElements) = Value.Undefined;
        *(ulong*)(array + Cell.ArrayLength) = 0;
        return array;
    }

    /// <summary>The caller roots <paramref name="upvalues"/>.</summary>
    internal byte* NewFunction(FunctionInfo* info, Value upvalues)
    {
        var function = AllocateObject(_functionShape);
        Cell.Field(function, Cell.FunctionUpvalues) = upvalues;
        *(FunctionInfo**)(function + Cell.FunctionInfo) = info;
        *(ulong*)(function + Cell.FunctionConstructProto) = 0;
        *(ulong*)(function + Cell.FunctionConstructShape) = 0;
        return function;
    }

    internal byte* NewNative(delegate* managed<KernelVm, Value*, int, Value> entry, NativeBehavior behavior)
    {
        var native = AllocateObject(_nativeShape);
        *(nint*)(native + Cell.NativeEntry) = (nint)entry;
        *(long*)(native + Cell.NativeBehavior) = (long)behavior;
        return native;
    }

    /// <summary>The caller roots <paramref name="value"/>.</summary>
    internal byte* NewBox(Value value)
    {
        var box = AllocateCell(Cell.BoxSize, CellKind.Box);
        Cell.Field(box, Cell.BoxValue) = value;
        return box;
    }

    internal byte* NewString(string text)
    {
        var cell = AllocateCell(Cell.StringChars + (text.Length * sizeof(char)), CellKind.String);
        *(long*)(cell + Cell.StringLength) = text.Length;
        text.CopyTo(new Span<char>(cell + Cell.StringChars, text.Length));
        return cell;
    }

    internal static string ReadString(byte* cell) =>
        new((char*)(cell + Cell.StringChars), 0, (int)*(long*)(cell + Cell.StringLength));

    /// <summary>The address of a property slot. The object has this shape, so
    /// the slot is inside the cell, or inside its aux cell, which
    /// <see cref="AddProperty"/> sizes before it sets a shape.</summary>
    internal static Value* SlotAddress(byte* obj, Shape shape, int slot)
    {
        var inlineCapacity = shape.InlineCapacity;
        return slot < inlineCapacity
            ? (Value*)(obj + shape.SlotBase) + slot
            : (Value*)(Cell.Field(obj, Cell.AuxOffset).AsCell + Cell.ValuesItems) + (slot - inlineCapacity);
    }

    private static int CacheOffset(Shape shape, int slot) =>
        slot < shape.InlineCapacity ? shape.SlotBase + (slot << 3) : ~(slot - shape.InlineCapacity);

    /// <summary>Adds a property and moves the object to the next shape. The
    /// caller roots <paramref name="obj"/> and <paramref name="value"/>.</summary>
    internal Shape AddProperty(byte* obj, Shape shape, int atom, byte flags, Value value)
    {
        var next = _shapes.Transition(shape, atom, flags);
        var slot = next.SlotCount - 1;
        var inlineCapacity = shape.InlineCapacity;
        if (slot >= inlineCapacity)
        {
            var index = slot - inlineCapacity;
            var aux = Cell.Field(obj, Cell.AuxOffset);
            var capacity = aux.IsCell ? ValuesCapacity(aux.AsCell) : 0;
            if (index >= capacity)
            {
                var grown = AllocateValues(Math.Max(4, capacity * 2), Value.Undefined);
                if (capacity > 0)
                {
                    new Span<Value>(aux.AsCell + Cell.ValuesItems, capacity)
                        .CopyTo(new Span<Value>(grown + Cell.ValuesItems, capacity));
                }

                Cell.Field(obj, Cell.AuxOffset) = Value.FromCell(grown);
            }
        }

        *SlotAddress(obj, next, slot) = value;
        *(uint*)(obj + Cell.ShapeIdOffset) = next.Id;
        if ((obj[Cell.FlagsOffset] & Cell.PrototypeFlag) != 0)
        {
            BumpEpoch();
        }

        return next;
    }

    /// <summary>Defines a data property on an object the VM is building. The
    /// caller roots both.</summary>
    internal void DefineOwn(byte* obj, int atom, Value value, byte flags = Shape.DefaultData)
    {
        var shape = ShapeOf(obj);
        if (!shape.TryLookup(atom, out var slot, out var existing))
        {
            AddProperty(obj, shape, atom, flags, value);
            return;
        }

        // The slot of an accessor property holds an Accessor cell, which a getter cache reads as one.
        if ((existing & Shape.Accessor) != 0)
        {
            throw new KernelUnsupportedException("Redefining an accessor as a data property is outside the kernel subset.");
        }

        *SlotAddress(obj, shape, slot) = value;
    }

    /// <summary>
    /// Reads a named property and fills the cache. When the property is an
    /// accessor, returns its getter in <paramref name="getter"/> and the
    /// caller calls it with the receiver.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal Value GetPropertySlow(Value receiver, int atom, InlineCache* cache, out bool isGetter, out Value getter)
    {
        isGetter = false;
        getter = Value.Undefined;
        var obj = ObjectOrThrow(receiver, atom, "read");
        var kind = Cell.Kind(obj);
        var shape = ShapeOf(obj);
        if (kind == CellKind.Array && atom == AtomTable.Length)
        {
            if (cache != _uncached)
            {
                cache->ShapeId = shape.Id;
                cache->Kind = InlineCacheKind.ArrayLength;
            }

            return Value.FromUInt32(*(uint*)(obj + Cell.ArrayLength));
        }

        if (shape.TryLookup(atom, out var slot, out var flags))
        {
            var value = *SlotAddress(obj, shape, slot);
            if ((flags & Shape.Accessor) != 0)
            {
                getter = Cell.Field(value.AsCell, Cell.AccessorGetter);
                isGetter = !getter.IsUndefined;
                return Value.Undefined;
            }

            if (cache != _uncached)
            {
                cache->ShapeId = shape.Id;
                cache->Kind = InlineCacheKind.OwnSlot;
                cache->Offset = CacheOffset(shape, slot);
            }

            return value;
        }

        if (kind == CellKind.Function && atom == AtomTable.Prototype)
        {
            return MaterializePrototype(obj);
        }

        for (var prototype = shape.Prototype; prototype.IsCell;)
        {
            var holder = prototype.AsCell;
            var holderShape = ShapeOf(holder);
            if (Cell.Kind(holder) == CellKind.Array && atom == AtomTable.Length)
            {
                return Value.FromUInt32(*(uint*)(holder + Cell.ArrayLength));
            }

            if (holderShape.TryLookup(atom, out slot, out flags))
            {
                var address = SlotAddress(holder, holderShape, slot);
                var isAccessor = (flags & Shape.Accessor) != 0;
                if (cache != _uncached)
                {
                    cache->ShapeId = shape.Id;
                    cache->Kind = isAccessor ? InlineCacheKind.ProtoGetter : InlineCacheKind.ProtoSlot;
                    cache->Epoch = _epoch;
                    cache->Slot = address;
                }

                if (isAccessor)
                {
                    getter = Cell.Field((*address).AsCell, Cell.AccessorGetter);
                    isGetter = !getter.IsUndefined;
                    return Value.Undefined;
                }

                return *address;
            }

            prototype = holderShape.Prototype;
        }

        return Value.Undefined;
    }

    /// <summary>Reads a named property, calling a getter if there is one. The
    /// caller roots the receiver.</summary>
    internal Value GetProperty(Value receiver, int atom)
    {
        var value = GetPropertySlow(receiver, atom, _uncached, out var isGetter, out var getter);
        return isGetter ? CallFunction(getter, receiver, null, 0) : value;
    }

    /// <summary>Gives an ordinary function its <c>prototype</c> object at the
    /// first read. The caller roots the function.</summary>
    private Value MaterializePrototype(byte* function)
    {
        var info = *(FunctionInfo**)(function + Cell.FunctionInfo);
        if ((info->Flags & FunctionFlags.Method) != 0)
        {
            return Value.Undefined;
        }

        var mark = _handleTop;
        var prototype = AllocateObject(RootShape(_intrinsics[Intrinsic.ObjectPrototype], CellKind.Object, ObjectInlineCapacity));
        Protect(Value.FromCell(prototype));
        DefineOwn(prototype, AtomTable.Constructor, Value.FromCell(function), Shape.Writable | Shape.Configurable);
        DefineOwn(function, AtomTable.Prototype, Value.FromCell(prototype), Shape.Writable);
        _handleTop = mark;
        return Value.FromCell(prototype);
    }

    /// <summary>[[Set]] of a named property. The caller roots the receiver and the value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void SetPropertySlow(Value receiver, int atom, Value value, InlineCache* cache, bool strict)
    {
        var obj = ObjectOrThrow(receiver, atom, "set");
        var shape = ShapeOf(obj);
        if (Cell.Kind(obj) == CellKind.Array && atom == AtomTable.Length)
        {
            throw new KernelUnsupportedException("A write to an array length is outside the kernel subset.");
        }

        if (shape.TryLookup(atom, out var slot, out var flags))
        {
            var address = SlotAddress(obj, shape, slot);
            if ((flags & Shape.Accessor) != 0)
            {
                CallSetter(*address, receiver, value, atom, strict);
                return;
            }

            if ((flags & Shape.Writable) == 0)
            {
                if (strict)
                {
                    throw TypeError($"Cannot assign to read only property '{Atoms.NameOf(atom)}'");
                }

                return;
            }

            *address = value;
            if (cache != _uncached)
            {
                cache->ShapeId = shape.Id;
                cache->Kind = InlineCacheKind.StoreSlot;
                cache->Offset = CacheOffset(shape, slot);
            }

            return;
        }

        for (var prototype = shape.Prototype; prototype.IsCell;)
        {
            var holder = prototype.AsCell;
            var holderShape = ShapeOf(holder);
            if (holderShape.TryLookup(atom, out slot, out flags))
            {
                if ((flags & Shape.Accessor) != 0)
                {
                    CallSetter(*SlotAddress(holder, holderShape, slot), receiver, value, atom, strict);
                    return;
                }

                if ((flags & Shape.Writable) == 0)
                {
                    if (strict)
                    {
                        throw TypeError($"Cannot assign to read only property '{Atoms.NameOf(atom)}'");
                    }

                    return;
                }

                break;
            }

            prototype = holderShape.Prototype;
        }

        var epoch = _epoch;
        var next = AddProperty(obj, shape, atom, Shape.DefaultData, value);

        // An object that is itself a prototype changes the epoch as it gains the property.
        if (cache != _uncached && epoch == _epoch)
        {
            cache->ShapeId = shape.Id;
            cache->Kind = InlineCacheKind.StoreAdd;
            cache->Offset = CacheOffset(next, next.SlotCount - 1);
            cache->NextShapeId = next.Id;
            cache->Epoch = epoch;
        }
    }

    private void CallSetter(Value accessor, Value receiver, Value value, int atom, bool strict)
    {
        var setter = Cell.Field(accessor.AsCell, Cell.AccessorSetter);
        if (setter.IsUndefined)
        {
            if (strict)
            {
                throw TypeError($"Cannot set property '{Atoms.NameOf(atom)}', which has only a getter");
            }

            return;
        }

        CallFunction(setter, receiver, &value, 1);
    }

    /// <summary>CreateDataProperty on an object literal. The caller roots the object and the value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void DefineDataPropertySlow(Value target, int atom, Value value, InlineCache* cache)
    {
        if (!Cell.IsObject(target))
        {
            throw new InvalidOperationException("DefineDataProperty needs an object.");
        }

        var obj = target.AsCell;
        var shape = ShapeOf(obj);
        if (shape.TryLookup(atom, out var slot, out var flags))
        {
            if ((flags & Shape.Accessor) != 0)
            {
                throw new KernelUnsupportedException("Redefining an accessor as a data property is outside the kernel subset.");
            }

            *SlotAddress(obj, shape, slot) = value;
            return;
        }

        var next = AddProperty(obj, shape, atom, Shape.DefaultData, value);
        if (cache != _uncached)
        {
            cache->ShapeId = shape.Id;
            cache->Kind = InlineCacheKind.DefineAdd;
            cache->Offset = CacheOffset(next, next.SlotCount - 1);
            cache->NextShapeId = next.Id;
        }
    }

    private byte* ObjectOrThrow(Value receiver, int atom, string verb)
    {
        if (Cell.IsObject(receiver))
        {
            return receiver.AsCell;
        }

        if (receiver.IsNullish)
        {
            throw TypeError(
                $"Cannot {verb} properties of {(receiver.IsNull ? "null" : "undefined")} ({verb}ing '{Atoms.NameOf(atom)}')");
        }

        throw new KernelUnsupportedException("A property of a primitive is outside the kernel subset.");
    }

    /// <summary>The caller roots the array and the value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ArrayAppend(byte* array, Value value)
    {
        var length = *(uint*)(array + Cell.ArrayLength);
        if (length == *(uint*)(array + Cell.ArrayCapacity))
        {
            GrowElements(array, length + 1);
        }

        // length < capacity, and the elements cell holds at least capacity values.
        ((Value*)(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems))[length] = value;
        *(uint*)(array + Cell.ArrayLength) = length + 1;
    }

    /// <summary>Gives the array room for <paramref name="needed"/> elements.
    /// The caller roots the array.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void GrowElements(byte* array, uint needed)
    {
        if (needed > MaxElements)
        {
            throw RangeError("Invalid array length");
        }

        var capacity = *(uint*)(array + Cell.ArrayCapacity);
        var target = Math.Min(Math.Max(needed, Math.Max(capacity * 2, 4)), MaxElements);
        var grown = AllocateValues((int)target, Value.Hole);
        var length = (int)*(uint*)(array + Cell.ArrayLength);
        if (length > 0)
        {
            new Span<Value>(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems, length)
                .CopyTo(new Span<Value>(grown + Cell.ValuesItems, length));
        }

        Cell.Field(array, Cell.ArrayElements) = Value.FromCell(grown);
        *(uint*)(array + Cell.ArrayCapacity) = (uint)Math.Min(ValuesCapacity(grown), MaxElements);
    }

    /// <summary>True when the key is an array index, as an int32 or a double.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryIndex(Value key, out uint index)
    {
        if (key.IsInt32)
        {
            index = (uint)key.AsInt32;
            return key.AsInt32 >= 0;
        }

        if (key.IsNumber)
        {
            var number = key.AsDouble;
            var integer = (int)number;
            index = (uint)integer;
            return integer == number && integer >= 0;
        }

        index = 0;
        return false;
    }

    /// <summary>An element read that the interpreter's array path did not answer.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal Value GetElementSlow(Value receiver, Value key)
    {
        if (!Cell.Is(receiver, CellKind.Array) || !key.IsNumber)
        {
            if (receiver.IsNullish)
            {
                throw TypeError($"Cannot read properties of {(receiver.IsNull ? "null" : "undefined")}");
            }

            throw new KernelUnsupportedException("A computed read that is not a number key of an array is outside the kernel subset.");
        }

        // A hole, an index past the length, or a number that is not an index.
        // No object in the subset has a number as a property key, so neither
        // the array nor its prototype chain has this one.
        return Value.Undefined;
    }

    /// <summary>An element write that the interpreter's array path did not
    /// answer. The caller roots the receiver and the value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void SetElementSlow(Value receiver, Value key, Value value)
    {
        if (!Cell.Is(receiver, CellKind.Array) || !TryIndex(key, out var index))
        {
            if (receiver.IsNullish)
            {
                throw TypeError($"Cannot set properties of {(receiver.IsNull ? "null" : "undefined")}");
            }

            throw new KernelUnsupportedException("A computed write that is not an array index is outside the kernel subset.");
        }

        var array = receiver.AsCell;
        var length = *(uint*)(array + Cell.ArrayLength);
        if (index < length)
        {
            ((Value*)(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems))[index] = value;
            return;
        }

        if (index - length > MaxHoleRun)
        {
            throw new KernelUnsupportedException("A sparse array is outside the kernel subset.");
        }

        if (index >= *(uint*)(array + Cell.ArrayCapacity))
        {
            GrowElements(array, index + 1);
        }

        // New capacity is filled with holes, so only the element and the length change.
        ((Value*)(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems))[index] = value;
        *(uint*)(array + Cell.ArrayLength) = index + 1;
    }

    internal JsThrowSignal TypeError(string message) => Error(Intrinsic.TypeErrorPrototype, message);

    internal JsThrowSignal RangeError(string message) => Error(Intrinsic.RangeErrorPrototype, message);

    internal JsThrowSignal ReferenceError(string message) => Error(Intrinsic.ReferenceErrorPrototype, message);

    /// <summary>Makes an error object the thrown value in flight and returns the signal to throw.</summary>
    private JsThrowSignal Error(int prototype, string message)
    {
        var mark = _handleTop;
        var text = Protect(Value.FromCell(NewString(message)));
        var error = AllocateObject(RootShape(_intrinsics[prototype], CellKind.Object, ObjectInlineCapacity));
        _pendingException = Value.FromCell(error);
        DefineOwn(error, AtomTable.Message, *text, Shape.Writable | Shape.Configurable);
        _handleTop = mark;
        return new JsThrowSignal();
    }

    /// <summary>The text of a thrown value for a C# caller.</summary>
    private string DescribeThrown(Value thrown)
    {
        if (thrown.IsNumber)
        {
            return thrown.AsNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (Cell.Is(thrown, CellKind.String))
        {
            return ReadString(thrown.AsCell);
        }

        if (!Cell.IsObject(thrown))
        {
            return thrown.IsUndefined ? "undefined" : thrown.IsNull ? "null" : thrown == Value.True ? "true" : "false";
        }

        var name = FindData(thrown.AsCell, AtomTable.Name);
        var message = FindData(thrown.AsCell, AtomTable.Message);
        var nameText = Cell.Is(name, CellKind.String) ? ReadString(name.AsCell) : "Error";
        return Cell.Is(message, CellKind.String) ? $"{nameText}: {ReadString(message.AsCell)}" : nameText;
    }

    /// <summary>A data property on the object or its prototype chain, without calling a getter.</summary>
    private Value FindData(byte* obj, int atom)
    {
        for (var current = Value.FromCell(obj); current.IsCell;)
        {
            var shape = ShapeOf(current.AsCell);
            if (shape.TryLookup(atom, out var slot, out var flags))
            {
                return (flags & Shape.Accessor) != 0 ? Value.Undefined : *SlotAddress(current.AsCell, shape, slot);
            }

            current = shape.Prototype;
        }

        return Value.Undefined;
    }
}
