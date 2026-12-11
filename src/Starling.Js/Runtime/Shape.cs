namespace Starling.Js.Runtime;

/// <summary>
/// A hidden class ("shape") for the fast-path storage of an ordinary object's
/// <em>string-keyed data properties</em>. Shapes form a transition tree rooted
/// at <see cref="Root"/>: adding a property transitions to a child shape that is
/// cached on the parent, so two objects that gain the same properties (same
/// keys, same order, same attributes) end up sharing the <em>same</em> Shape
/// instance. That shared identity is what makes an inline cache's
/// <c>ReferenceEquals(obj.Shape, cachedShape)</c> check meaningful across many
/// objects.
/// </summary>
/// <remarks>
/// <para>Scope is deliberately narrow. A Shape describes only string-keyed DATA
/// properties. Accessors, deletion, attribute redefinition, sealing/freezing,
/// and non-extensible adds all push the object into "dictionary mode"
/// (<c>JsObject</c> with a null shape), where the legacy dictionary storage runs
/// unchanged. Symbol-keyed properties never enter a shape. This keeps the fast
/// path small and the intricate spec validators untouched.</para>
/// <para>Each data property occupies exactly one slot in the object's slot
/// array; the slot index equals the property's position in creation order
/// (<see cref="AddedSlot"/>). Slot indices are stable across the transition
/// tree — a child never moves a parent's slots — so a cached (shape, slot) pair
/// stays valid for the life of that shape.</para>
/// <para><b>Thread-safety.</b> Shapes can be shared across host callbacks and
/// realms. The lazily-built transition cache and flattened lookup table are
/// guarded by <see cref="_gate"/>; the immutable per-shape data (parent, key,
/// flags, slot count) needs no lock. Inline-cache hot reads never touch a
/// Shape's mutable state — they only compare references and index the object's
/// slot array.</para>
/// </remarks>
internal sealed class Shape
{
    // Attribute bits — mirror PropertyDescriptor's layout for data properties.
    // (Accessor (bit 3) never appears in a shape; accessors force dictionary mode.)
    internal const byte Writable = 1 << 0;
    internal const byte Enumerable = 1 << 1;
    internal const byte Configurable = 1 << 2;
    internal const byte DefaultData = Writable | Enumerable | Configurable;

    /// <summary>The process-wide empty root shape. Every fresh ordinary object
    /// starts here.</summary>
    public static readonly Shape Root = new();

    /// <summary>The empty root shape of array exotic objects. A separate tree
    /// keeps an inline cache filled from an ordinary object from matching an
    /// array, which owns <c>length</c> and its elements outside its storage.</summary>
    public static readonly Shape ArrayRoot = new();

    private readonly Shape? _parent;
    private readonly string? _key;   // key added relative to _parent; null only for the root
    private readonly byte _flags;    // attributes of the added data property

    /// <summary>Number of slots an object of this shape uses — equivalently the
    /// number of own string data properties, equivalently the depth in the
    /// transition tree.</summary>
    public int SlotCount { get; }

    private readonly object _gate = new();
    private Dictionary<TransitionKey, Shape>? _transitions;   // lazy child cache
    private Dictionary<string, ShapeProp>? _table;            // lazy flattened lookup

    private Shape() { SlotCount = 0; }

    private Shape(Shape parent, string key, byte flags)
    {
        _parent = parent;
        _key = key;
        _flags = flags;
        SlotCount = parent.SlotCount + 1;
    }

    /// <summary>The slot the property added by this shape occupies. Equal to the
    /// parent's slot count, so slots fill densely 0,1,2,… in creation order.</summary>
    public int AddedSlot => SlotCount - 1;

    /// <summary>Return the child shape reached by adding string data property
    /// <paramref name="key"/> with the given attribute <paramref name="flags"/>,
    /// creating and caching it on first use. Shared, so the same add from the
    /// same parent always yields the same child.</summary>
    public Shape Transition(string key, byte flags)
    {
        // A child's key and flags are immutable, so the last child taken can
        // be checked without the lock.
        var last = _lastChild;
        if (last is not null && last._flags == flags && string.Equals(last._key, key, System.StringComparison.Ordinal))
        {
            return last;
        }

        var tk = new TransitionKey(key, flags);
        lock (_gate)
        {
            _transitions ??= new Dictionary<TransitionKey, Shape>();
            if (!_transitions.TryGetValue(tk, out var child))
            {
                child = new Shape(this, key, flags);
                _transitions[tk] = child;
                RecordDescendant(child.SlotCount, branched: _transitions.Count > 1);
            }

            _lastChild = child;
            return child;
        }
    }

    /// <summary>The child that <see cref="Transition"/> returned last.</summary>
    private Shape? _lastChild;

    // Slot-capacity hint. Objects that reach this shape have so far gone no
    // deeper than _deepestSlotCount, and while no shape in this subtree has
    // two children, they all went down the same chain of keys. These fields
    // only size slot arrays, so unsynchronized updates are harmless.
    private int _deepestSlotCount;
    private bool _subtreeBranched;

    /// <summary>Most slots an object needs on its first slot-array
    /// allocation, when the hint is too uncertain to follow further.</summary>
    private const int MaxSlotCapacityHint = 8;

    private void RecordDescendant(int slotCount, bool branched)
    {
        // Each ancestor's values cover its descendants', so the walk stops at
        // the first ancestor that already covers this one.
        for (var s = this; s is not null; s = s._parent)
        {
            if (s._deepestSlotCount >= slotCount && (s._subtreeBranched || !branched))
            {
                return;
            }

            s._deepestSlotCount = Math.Max(s._deepestSlotCount, slotCount);
            s._subtreeBranched |= branched;
        }
    }

    /// <summary>The slot-array length for an object that grows into this
    /// shape from <paramref name="currentLength"/> slots.</summary>
    public int SlotCapacity(int currentLength)
    {
        if (currentLength == 0 && !_subtreeBranched && _deepestSlotCount <= MaxSlotCapacityHint)
        {
            return Math.Max(SlotCount, _deepestSlotCount);
        }

        var cap = currentLength == 0 ? 4 : currentLength * 2;
        return Math.Max(cap, SlotCount);
    }

    /// <summary>True iff this shape is <paramref name="parent"/> plus data
    /// property <paramref name="key"/> with <paramref name="flags"/>.</summary>
    public bool IsAddOf(Shape parent, string key, byte flags)
        => ReferenceEquals(_parent, parent) && _flags == flags && string.Equals(_key, key, System.StringComparison.Ordinal);

    // ── Flattening heuristics ────────────────────────────────────────────
    // The flattened table is only a lookup accelerator; the transition chain
    // itself is the source of truth. Flattening eagerly on first lookup was
    // the engine's single largest retained-memory cost (x.com at peak: 251 MB
    // of Dictionary<string,ShapeProp> entries — 39% of the managed heap —
    // across ~36k shapes), because every looked-up shape copied its parent's
    // whole table: a chain of N properties materialized N tables of sizes
    // 1..N. A shape now flattens only when it is BOTH deep and warm:
    //  - SlotCount <= FlattenSlotThreshold: never flatten. Walking <= 8
    //    parent links (one reference load + ordinal compare each) costs about
    //    the same as a single dictionary probe, and small shapes are the
    //    overwhelming majority.
    //  - Deeper shapes flatten once their lookup count reaches their own
    //    depth, min(SlotCount, FlattenLookupCap). Scaling the threshold with
    //    depth makes the table cost-proportional: a table of N entries is only
    //    built after ~N lookups' worth of chain-walk work, so a shape that is
    //    grown and read a handful of times per property (the React/spread
    //    pattern — each intermediate shape of a growing object sees ~2-4
    //    lookups, regardless of depth) never flattens, while a shape that
    //    keeps fielding lookups pays the one-time flatten and from then on
    //    behaves exactly like the old always-flattened code. The cap bounds
    //    the pre-flatten walk work for very wide objects (a 10k-slot shape
    //    flattens after 256 lookups, not 10k).
    private const int FlattenSlotThreshold = 8;
    private const int FlattenLookupCap = 256;

    /// <summary>Approximate lookup counter for the heat heuristic. Plain
    /// (no Interlocked/volatile) on purpose: under a race a lost increment
    /// merely delays flattening and a duplicate one triggers it early —
    /// <see cref="Flatten"/> itself is gated, so the table is built once.</summary>
    private int _lookups;

    /// <summary>Look up a string key in this shape. Returns false if absent.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool TryGet(string key, out ShapeProp prop)
    {
        var t = _table;
        if (t is not null)
        {
            return t.TryGetValue(key, out prop);
        }

        return TryGetSlow(key, out prop);
    }

    public bool Contains(string key)
    {
        var t = _table;
        if (t is not null)
        {
            return t.ContainsKey(key);
        }

        return TryGetSlow(key, out _);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool TryGetSlow(string key, out ShapeProp prop)
    {
        if (SlotCount > FlattenSlotThreshold)
        {
            var n = ++_lookups;
            if (n >= SlotCount || n >= FlattenLookupCap)
            {
                return Flatten().TryGetValue(key, out prop);
            }
        }

        // Chain walk — allocation-free. Each link holds the one key it added
        // (keys are unique along a chain: a Transition is only taken for a key
        // the shape does not already contain). A materialized ancestor table
        // answers for the entire chain above it, so deep-but-cold children of
        // a hot flattened shape stop after a few links.
        var s = this;
        while (s._key is not null)
        {
            if (string.Equals(s._key, key, System.StringComparison.Ordinal))
            {
                prop = new ShapeProp(s.AddedSlot, s._flags);
                return true;
            }
            s = s._parent!;
            var t = s._table;
            if (t is not null)
            {
                return t.TryGetValue(key, out prop);
            }
        }
        prop = default;
        return false;
    }

    /// <summary>Materialize this shape's flattened table. Copies from the
    /// nearest ancestor that already has one — never forcing ancestors to
    /// flatten — and chain-walks only the links in between.</summary>
    private Dictionary<string, ShapeProp> Flatten()
    {
        lock (_gate)
        {
            if (_table is not null)
            {
                return _table;
            }

            var anchor = _parent;
            while (anchor is not null && anchor._table is null)
            {
                anchor = anchor._parent;
            }

            var t = new Dictionary<string, ShapeProp>(SlotCount, StringComparer.Ordinal);
            if (anchor?._table is { } src)
            {
                foreach (var kv in src)
                {
                    t.Add(kv.Key, kv.Value);
                }
            }

            for (var s = this; !ReferenceEquals(s, anchor) && s._key is not null; s = s._parent!)
            {
                t.Add(s._key, new ShapeProp(s.AddedSlot, s._flags));
            }

            _table = t;
            return t;
        }
    }

    /// <summary>The own properties in creation (slot) order — element <c>i</c>
    /// describes slot <c>i</c>. One chain walk; never materializes the
    /// flattened table. For bulk exports (dictionary-mode migration).</summary>
    public ShapeProp[] OrderedProps()
    {
        if (SlotCount == 0)
        {
            return System.Array.Empty<ShapeProp>();
        }

        var props = new ShapeProp[SlotCount];
        var s = this;
        while (s._key is not null)
        {
            props[s.AddedSlot] = new ShapeProp(s.AddedSlot, s._flags);
            s = s._parent!;
        }
        return props;
    }

    /// <summary>The own string keys in creation (slot) order — the
    /// transition chain from root to here, oldest first.</summary>
    public IReadOnlyList<string> OrderedKeys()
    {
        if (SlotCount == 0)
        {
            return System.Array.Empty<string>();
        }

        var keys = new string[SlotCount];
        var s = this;
        while (s._key is not null)
        {
            keys[s.AddedSlot] = s._key;
            s = s._parent!;
        }
        return keys;
    }

    private EnumerableSlots? _enumerable;

    private static readonly EnumerableSlots HasIndexKeys = new([], []);

    /// <summary>The enumerable properties of this shape in §10.1.11.1
    /// OrdinaryOwnPropertyKeys order, or null when a key is an array index,
    /// which moves ahead of creation order. Built once per shape.</summary>
    internal EnumerableSlots? EnumerableProperties
    {
        get
        {
            var e = _enumerable ??= BuildEnumerableSlots();
            return ReferenceEquals(e, HasIndexKeys) ? null : e;
        }
    }

    private EnumerableSlots BuildEnumerableSlots()
    {
        var keys = OrderedKeys();
        var props = OrderedProps();
        var names = new List<string>(keys.Count);
        var slots = new List<int>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            if (JsArray.IsArrayIndex(keys[i], out _))
            {
                return HasIndexKeys;
            }

            if (props[i].Enumerable)
            {
                names.Add(keys[i]);
                slots.Add(props[i].Slot);
            }
        }

        return new EnumerableSlots([.. names], [.. slots]);
    }

    private readonly struct TransitionKey : System.IEquatable<TransitionKey>
    {
        private readonly string _key;
        private readonly byte _flags;
        public TransitionKey(string key, byte flags) { _key = key; _flags = flags; }
        public bool Equals(TransitionKey other)
            => _flags == other._flags && string.Equals(_key, other._key, System.StringComparison.Ordinal);
        public override bool Equals(object? obj) => obj is TransitionKey o && Equals(o);
        public override int GetHashCode()
            => System.HashCode.Combine(System.StringComparer.Ordinal.GetHashCode(_key), _flags);
    }
}

/// <summary>The names of a shape's enumerable properties and, at the same
/// positions, their slots.</summary>
internal sealed class EnumerableSlots(string[] names, int[] slots)
{
    public string[] Names { get; } = names;
    public int[] Slots { get; } = slots;
}

/// <summary>A property's location and attributes within a <see cref="Shape"/>:
/// its slot index plus the data-attribute flags.</summary>
internal readonly struct ShapeProp
{
    public readonly int Slot;
    public readonly byte Flags;
    public ShapeProp(int slot, byte flags) { Slot = slot; Flags = flags; }
    public bool Writable => (Flags & Shape.Writable) != 0;
    public bool Enumerable => (Flags & Shape.Enumerable) != 0;
    public bool Configurable => (Flags & Shape.Configurable) != 0;
}

/// <summary>What an <see cref="InlineCache"/> entry describes. Each kind
/// names the fields it uses; the factory methods set no others.</summary>
internal enum InlineCacheKind : byte
{
    /// <summary>Never filled.</summary>
    Empty = 0,

    /// <summary>Read of an own data property: <see cref="InlineCache.Shape"/>,
    /// <see cref="InlineCache.Slot"/>.</summary>
    OwnSlot,

    /// <summary>Read of a data property that a fast-mode prototype holds:
    /// <see cref="InlineCache.Target"/> is the holder and
    /// <see cref="InlineCache.Slot"/> its slot.</summary>
    ProtoSlot,

    /// <summary>Read of a data property that a dictionary-mode prototype holds:
    /// <see cref="InlineCache.Target"/> is the holder, <see cref="InlineCache.Slot"/>
    /// its entry index and <see cref="InlineCache.Layout"/> the holder's
    /// <see cref="PropertyMap.Layout"/>. The value is read from the entry on
    /// every hit, because a write to an existing dictionary data property does
    /// not bump the epoch.</summary>
    ProtoDictionaryData,

    /// <summary>Read of an accessor property that a prototype holds:
    /// <see cref="InlineCache.Target"/> is the getter function.</summary>
    ProtoGetter,

    /// <summary>Write to an existing own writable data property:
    /// <see cref="InlineCache.Shape"/>, <see cref="InlineCache.Slot"/>.</summary>
    StoreSlot,

    /// <summary>Write that adds an own data property:
    /// <see cref="InlineCache.NextShape"/> is the shape after the add and
    /// <see cref="InlineCache.Slot"/> the new slot. It never hits for a
    /// receiver with <see cref="JsObject.HasUnshadowedNames"/>, which may
    /// already expose the name outside its storage.</summary>
    StoreAdd,

    /// <summary>CreateDataProperty that adds an own data property with the
    /// default attributes: <see cref="InlineCache.NextShape"/> is the shape
    /// after the add and <see cref="InlineCache.Slot"/> the new slot. A define
    /// does not read the prototype chain, so only the shape is checked. Like
    /// <see cref="StoreAdd"/>, it never hits for a receiver with
    /// <see cref="JsObject.HasUnshadowedNames"/>.</summary>
    DefineAdd,
}

/// <summary>
/// Per-call-site monomorphic inline cache for a named property read or write.
/// </summary>
/// <remarks>
/// <para>Every kind hits only for a receiver whose shape is <see cref="Shape"/>.
/// A shape fixes the receiver's own string keys, so that check alone proves an
/// own slot, and proves the absence of an own property for the other kinds.</para>
/// <para>The prototype kinds and <see cref="InlineCacheKind.StoreAdd"/> also
/// require the receiver's prototype to be <see cref="Proto"/> and
/// <see cref="JsObject.ProtoEpoch"/> to equal <see cref="Epoch"/>. Shapes do
/// not record the prototype, so the first link is compared directly. Every
/// later object on the chain is some object's prototype, so the unchanged
/// epoch proves that none of them was relinked and none gained, lost or
/// redefined a string-keyed property. The chain walked at fill time is
/// therefore the chain now, and the holder still has what the entry
/// recorded.</para>
/// <para>Stored as a value type in <c>Chunk.Caches</c> (no per-entry
/// allocation). Continuation frames resume on the same thread, so cache reads
/// and refills from suspendable bodies are ordinary interpreter work.</para>
/// </remarks>
internal readonly struct InlineCache
{
    public readonly InlineCacheKind Kind;

    /// <summary>Slot index; see <see cref="InlineCacheKind"/> for its owner.</summary>
    public readonly int Slot;

    /// <summary><see cref="JsObject.ProtoEpoch"/> when the entry was filled.</summary>
    public readonly int Epoch;

    /// <summary>Holder layout for <see cref="InlineCacheKind.ProtoDictionaryData"/>.</summary>
    public readonly int Layout;

    /// <summary>Shape the receiver must have. Null only when empty.</summary>
    public readonly Shape? Shape;

    /// <summary>Prototype the receiver must have, for the kinds that check it.</summary>
    public readonly JsObject? Proto;

    /// <summary>The holder or the getter; see <see cref="InlineCacheKind"/>.</summary>
    public readonly JsObject? Target;

    public readonly Shape? NextShape;

    private InlineCache(InlineCacheKind kind, Shape shape, int slot, int epoch, JsObject? proto, JsObject? target, Shape? nextShape, int layout)
    {
        Kind = kind;
        Layout = layout;
        Shape = shape;
        Slot = slot;
        Epoch = epoch;
        Proto = proto;
        Target = target;
        NextShape = nextShape;
    }

    public static InlineCache OwnSlot(Shape shape, int slot)
        => new(InlineCacheKind.OwnSlot, shape, slot, 0, null, null, null, 0);

    public static InlineCache ProtoSlot(Shape shape, JsObject proto, int epoch, JsObject holder, int slot)
        => new(InlineCacheKind.ProtoSlot, shape, slot, epoch, proto, holder, null, 0);

    public static InlineCache ProtoDictionaryData(Shape shape, JsObject proto, int epoch, JsObject holder, int index, int layout)
        => new(InlineCacheKind.ProtoDictionaryData, shape, index, epoch, proto, holder, null, layout);

    public static InlineCache ProtoGetter(Shape shape, JsObject proto, int epoch, JsObject getter)
        => new(InlineCacheKind.ProtoGetter, shape, 0, epoch, proto, getter, null, 0);

    public static InlineCache StoreSlot(Shape shape, int slot)
        => new(InlineCacheKind.StoreSlot, shape, slot, 0, null, null, null, 0);

    /// <summary>The receiver of an add may have no prototype, so <paramref name="proto"/> may be null.</summary>
    public static InlineCache StoreAdd(Shape shape, JsObject? proto, int epoch, Shape nextShape, int slot)
        => new(InlineCacheKind.StoreAdd, shape, slot, epoch, proto, null, nextShape, 0);

    public static InlineCache DefineAdd(Shape shape, Shape nextShape, int slot)
        => new(InlineCacheKind.DefineAdd, shape, slot, 0, null, null, nextShape, 0);
}
