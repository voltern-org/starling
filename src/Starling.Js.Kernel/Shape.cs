// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Js.Kernel;

/// <summary>
/// The property keys, prototype, cell kind and inline slot capacity of a set
/// of objects. Two objects with the same shape id have the same layout, so an
/// inline cache that matches the id may read the slot it recorded.
/// </summary>
internal sealed class Shape
{
    public const byte Writable = 1;
    public const byte Enumerable = 2;
    public const byte Configurable = 4;

    /// <summary>The slot holds an Accessor cell, not the property value.</summary>
    public const byte Accessor = 8;
    public const byte DefaultData = Writable | Enumerable | Configurable;

    // Past this depth a lookup builds a table instead of walking the parents.
    private const int WalkLimit = 8;

    private Dictionary<long, Shape>? _transitions;
    private Shape? _lastChild;
    private Dictionary<int, int>? _table;

    internal Shape(uint id, Value prototype, CellKind kind, byte inlineCapacity)
    {
        Id = id;
        Key = -1;
        Prototype = prototype;
        Kind = kind;
        InlineCapacity = inlineCapacity;
        SlotBase = Cell.SlotBase(kind);
    }

    private Shape(uint id, Shape parent, int key, byte flags)
    {
        Id = id;
        Parent = parent;
        Key = key;
        Flags = flags;
        SlotCount = parent.SlotCount + 1;
        Prototype = parent.Prototype;
        Kind = parent.Kind;
        InlineCapacity = parent.InlineCapacity;
        SlotBase = parent.SlotBase;
    }

    public uint Id { get; }

    public Shape? Parent { get; }

    /// <summary>The atom this shape adds to its parent. -1 for a root.</summary>
    public int Key { get; }

    public byte Flags { get; }

    public int SlotCount { get; }

    /// <summary>An object cell or Null.</summary>
    public Value Prototype { get; }

    public CellKind Kind { get; }

    public byte InlineCapacity { get; }

    /// <summary>Byte offset of inline slot 0 in a cell of <see cref="Kind"/>.</summary>
    public int SlotBase { get; }

    public bool TryLookup(int atom, out int slot, out byte flags)
    {
        if (SlotCount > WalkLimit)
        {
            if ((_table ??= BuildTable()).TryGetValue(atom, out var packed))
            {
                slot = packed & 0xFFFFFF;
                flags = (byte)(packed >> 24);
                return true;
            }

            slot = -1;
            flags = 0;
            return false;
        }

        for (var s = this; s.Parent is not null; s = s.Parent)
        {
            if (s.Key == atom)
            {
                slot = s.SlotCount - 1;
                flags = s.Flags;
                return true;
            }
        }

        slot = -1;
        flags = 0;
        return false;
    }

    private Dictionary<int, int> BuildTable()
    {
        var table = new Dictionary<int, int>(SlotCount);
        for (var s = this; s.Parent is not null; s = s.Parent)
        {
            table[s.Key] = (s.SlotCount - 1) | (s.Flags << 24);
        }

        return table;
    }

    internal Shape? FindChild(int atom, byte flags)
    {
        var last = _lastChild;
        if (last is not null && last.Key == atom && last.Flags == flags)
        {
            return last;
        }

        if (_transitions is not null && _transitions.TryGetValue(TransitionKey(atom, flags), out var child))
        {
            _lastChild = child;
            return child;
        }

        return null;
    }

    internal Shape AddChild(uint id, int atom, byte flags)
    {
        var child = new Shape(id, this, atom, flags);
        (_transitions ??= []).Add(TransitionKey(atom, flags), child);
        _lastChild = child;
        return child;
    }

    private static long TransitionKey(int atom, byte flags) => ((long)atom << 8) | flags;
}

/// <summary>The shapes of one VM, by id. Shapes live as long as the VM.</summary>
internal sealed unsafe class ShapeTable : IDisposable
{
    /// <summary>The id an empty inline cache holds. No shape has it.</summary>
    public const uint NoShape = uint.MaxValue;

    private readonly List<Shape?> _shapes = [null];
    private readonly Dictionary<(ulong Prototype, CellKind Kind, byte InlineCapacity), Shape> _roots = [];

    // The prototype of each shape by id, for the collector.
    private Value* _prototypes;
    private int _prototypeCapacity;

    public ShapeTable()
    {
        _prototypeCapacity = 256;
        _prototypes = (Value*)NativeMemory.Alloc((nuint)_prototypeCapacity, (nuint)sizeof(Value));
        _prototypes[0] = Value.Null;
    }

    public Shape this[uint id] => _shapes[(int)id]!;

    /// <summary>The prototype of the shape with this id. The caller read the
    /// id from a live JS object, so it is in range.</summary>
    public Value PrototypeOf(uint id) => _prototypes[id];

    /// <summary>The shape of an object with no properties, for this
    /// prototype, cell kind and inline capacity.</summary>
    public Shape Root(Value prototype, CellKind kind, byte inlineCapacity)
    {
        var key = (prototype.Bits, kind, inlineCapacity);
        if (!_roots.TryGetValue(key, out var shape))
        {
            shape = new Shape(NextId(), prototype, kind, inlineCapacity);
            Register(shape);
            _roots.Add(key, shape);
        }

        return shape;
    }

    public Shape Transition(Shape shape, int atom, byte flags)
    {
        var child = shape.FindChild(atom, flags);
        if (child is null)
        {
            child = shape.AddChild(NextId(), atom, flags);
            Register(child);
        }

        return child;
    }

    /// <summary>
    /// Forgets the root shapes of freed prototypes. A new object at a freed
    /// address then gets new shape ids, so no inline cache filled for the old
    /// object can match an object that has the new one as its prototype.
    /// </summary>
    public void RemoveRoots(HashSet<ulong> freedPrototypes)
    {
        List<(ulong, CellKind, byte)>? dead = null;
        foreach (var key in _roots.Keys)
        {
            if (freedPrototypes.Contains(key.Prototype))
            {
                (dead ??= []).Add(key);
            }
        }

        if (dead is not null)
        {
            foreach (var key in dead)
            {
                _roots.Remove(key);
            }
        }
    }

    private uint NextId()
    {
        // Ids are never reused: an inline cache may still hold an old one.
        if (_shapes.Count >= int.MaxValue - 1)
        {
            throw new InvalidOperationException("Out of shape ids.");
        }

        return (uint)_shapes.Count;
    }

    private void Register(Shape shape)
    {
        _shapes.Add(shape);
        if (_shapes.Count > _prototypeCapacity)
        {
            _prototypeCapacity *= 2;
            _prototypes = (Value*)NativeMemory.Realloc(_prototypes, (nuint)_prototypeCapacity * (nuint)sizeof(Value));
        }

        _prototypes[shape.Id] = shape.Prototype;
    }

    public void Dispose()
    {
        NativeMemory.Free(_prototypes);
        _prototypes = null;
    }
}

/// <summary>Property keys as integers. A string key has one atom per VM.</summary>
internal sealed class AtomTable
{
    public const int Length = 0;
    public const int Prototype = 1;
    public const int Constructor = 2;
    public const int Next = 3;
    public const int Return = 4;
    public const int Message = 5;
    public const int Name = 6;

    /// <summary>The well-known symbol <c>Symbol.iterator</c>. No string maps to it.</summary>
    public const int SymbolIterator = 7;

    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly List<string> _names = [];

    public AtomTable()
    {
        Add("length");
        Add("prototype");
        Add("constructor");
        Add("next");
        Add("return");
        Add("message");
        Add("name");
        _names.Add("Symbol(Symbol.iterator)");
    }

    public int Intern(string name)
    {
        if (!_ids.TryGetValue(name, out var id))
        {
            id = Add(name);
        }

        return id;
    }

    public string NameOf(int atom) => _names[atom];

    private int Add(string name)
    {
        var id = _names.Count;
        _names.Add(name);
        _ids.Add(name, id);
        return id;
    }
}
