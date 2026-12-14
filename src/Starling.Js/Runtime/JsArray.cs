using System.Globalization;
using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

/// <summary>
/// ES2024 §10.4.2 Array exotic object. Dense backing storage for the common
/// case, a virtual <c>length</c> that can exceed the materialized slots, real
/// holes, and a fallback to the ordinary property bag for attribute-deviating
/// or far-sparse elements.
/// </summary>
/// <remarks>
/// <para>The exotic dispatch lives in our overridden
/// GetOwnPropertyDescriptor / DefineOwnProperty / HasOwn / Delete / Keys /
/// OwnPropertyKeys / EnumerableKeys. We also override the virtual
/// <see cref="JsObject.Get(string)"/> / <see cref="JsObject.Set(string, JsValue)"/>
/// pair so intrinsic helpers reading <c>arr.length</c> or <c>arr[3]</c>
/// don't allocate a descriptor struct.</para>
/// <para><b>Storage model:</b> <see cref="_items"/> is the dense prefix.
/// <see cref="_length"/> is authoritative and may exceed the dense count
/// (a virtual all-holes tail — <c>new Array(1e9)</c> materializes nothing).
/// <see cref="_holes"/> marks dense-range indices that are ABSENT (delete,
/// elision). <see cref="_bagIndices"/> marks indices whose authoritative
/// property lives in the base bag: attribute-deviating (accessor,
/// non-writable, …) or far-sparse elements. <see cref="_slow"/> is true when
/// either set is non-empty, so the dense fast path stays one flag check. A
/// dense slot holds <see cref="JsValue.NoElement"/> exactly when its index is
/// in one of the sets, so element access checks the slot, not the sets.</para>
/// </remarks>
public sealed class JsArray : JsObject
{
    // A mutable struct: never copy it or mark the field readonly.
    private ElementStore _items = new();
    private readonly JsRealm _realm;
    private uint _length;

    /// <summary>Dense-range indices with NO property (holes). Disjoint from
    /// <see cref="_bagIndices"/>; always &lt; <c>_items.Count</c>.</summary>
    private HashSet<uint>? _holes;

    /// <summary>Indices whose authoritative property lives in the base bag.
    /// Entries &lt; <c>_items.Count</c> keep a dense placeholder slot.</summary>
    private HashSet<uint>? _bagIndices;

    /// <summary>True when <see cref="_holes"/> or <see cref="_bagIndices"/>
    /// is non-empty — the single flag the dense fast paths check.</summary>
    private bool _slow;

    /// <summary>§10.4.2.1 — `length` can be made non-writable via
    /// defineProperty; a non-writable length rejects value changes and pins
    /// index growth.</summary>
    private bool _lengthWritable = true;

    /// <summary>Set only on arrays used as prototypes.</summary>
    private PrototypeCache? _protoCache;

    /// <summary>Sparse writes beyond this gap go to the property bag instead
    /// of materializing dense hole placeholders.</summary>
    private const uint MaxDenseGap = 64;

    public JsArray(JsRealm realm) : base(realm.ArrayPrototype) { _realm = realm; UseArrayStorage(); }

    /// <summary>Takes exclusive ownership of a fully populated dense array.</summary>
    internal static JsArray FromOwnedElements(JsRealm realm, JsValue[] items)
        => new(realm) { _items = new ElementStore(items), _length = (uint)items.Length };

    internal JsArray(JsRealm realm, JsValue onlyElement) : this(realm)
    {
        _items = new ElementStore(onlyElement);
        _length = 1;
    }

    /// <summary>%Array.prototype% is itself an array exotic object (§23.1.3)
    /// — this overload exists for realm bootstrap, before
    /// <see cref="JsRealm.ArrayPrototype"/> is assigned.</summary>
    internal JsArray(JsRealm realm, JsObject? prototype, bool asIntrinsicPrototype)
        : base(prototype)
    {
        _realm = realm;
        _ = asIntrinsicPrototype;
        UseArrayStorage();
    }

    /// <summary>Create an empty array whose dense backing is pre-sized to
    /// <paramref name="capacity"/> slots, so a known number of subsequent
    /// <see cref="Push(JsValue)"/> calls grow the list without reallocating.
    /// Length stays 0 until items are added.</summary>
    public JsArray(JsRealm realm, int capacity) : base(realm.ArrayPrototype)
    {
        _realm = realm;
        UseArrayStorage();
        if (capacity > 0)
        {
            _items.EnsureCapacity(capacity);
        }
    }

    public JsArray(JsRealm realm, IReadOnlyList<JsValue> items) : base(realm.ArrayPrototype)
    {
        _realm = realm;
        UseArrayStorage();
        _items.EnsureCapacity(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            _items.Add(items[i]);
        }

        _length = (uint)_items.Count;
    }

    /// <summary>Lets inline caches read the named properties in storage, such as
    /// methods on %Array.prototype%. <c>length</c> and the elements live outside
    /// storage and may also be stored on a prototype, so the VM never caches a
    /// lookup of those names through an array (<see cref="IsOwnExoticName"/>).</summary>
    private void UseArrayStorage()
    {
        AdoptShape(Shape.ArrayRoot, []);
        ExposeOnlyUnshadowedNames();
    }

    /// <summary>Whether <paramref name="name"/> is <c>length</c> or an array
    /// index: a name an array answers without its storage.</summary>
    internal static bool IsOwnExoticName(string name)
        => name == "length" || IsArrayIndex(name, out _);

    /// <summary>The array length clamped to int for native-side consumers.
    /// See <see cref="LengthLong"/> for the authoritative value.</summary>
    public int Length => _length <= int.MaxValue ? (int)_length : int.MaxValue;

    /// <summary>Authoritative §10.4.2 length (0 … 2^32-1).</summary>
    public long LengthLong => _length;

    /// <summary>Append without going through descriptor machinery. Only valid
    /// while building a dense array (native result builders).</summary>
    public void Push(JsValue value)
    {
        _items.Add(value);
        if (_length < (uint)_items.Count)
        {
            _length = (uint)_items.Count;
        }
    }

    /// <summary>Create <paramref name="value"/> as the element at index
    /// <c>length</c>: one element of an array literal, a spread, or an argument
    /// list (§13.2.4.1 ArrayAccumulation). Unlike <see cref="Push"/> it appends
    /// after trailing holes. Only valid on an array that the VM is still
    /// building, which is extensible and has a writable length.</summary>
    public void Append(JsValue value)
    {
        if (_length == (uint)_items.Count)
        {
            _items.Add(value);
            _length++;
            return;
        }

        SetIndexChecked(_length, value);
    }

    /// <summary>Leave the index at <c>length</c> empty: an elision in an array
    /// literal. Same precondition as <see cref="Append"/>.</summary>
    public void AppendHole() => _length++;

    /// <summary>Direct access to the element at <paramref name="index"/>. The
    /// getter falls back to the full [[Get]] (prototype chain included) when
    /// the array is not plainly dense.</summary>
    public JsValue this[int index]
    {
        get
        {
            if (!_slow && (uint)index < (uint)_items.Count)
            {
                return _items[index];
            }

            return index >= 0 ? Get(IndexToString((uint)index)) : JsValue.Undefined;
        }
        set
        {
            if (index < 0)
            {
                return;
            }

            if ((uint)index < (uint)_items.Count && IsPlainSlot((uint)index))
            {
                _items[index] = value;
            }
            else
            {
                Set(IndexToString((uint)index), value);
            }
        }
    }

    /// <summary>Dense fast-path read: true when <paramref name="index"/> hits
    /// a materialized slot that is neither a hole nor bag-resident.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetDense(long index, out JsValue value)
    {
        if ((ulong)index < (ulong)_items.Count && IsPlainSlot((uint)index))
        {
            value = _items[(int)index];
            return true;
        }

        value = JsValue.Undefined;
        return false;
    }

    /// <summary>Dense fast-path OVERWRITE of an existing plain slot. Appends
    /// and hole fills must take a spec path: [[Set]] goes through
    /// <see cref="TrySetIndexed"/> and [[DefineOwnProperty]] through
    /// <see cref="TrySetDense"/>.</summary>
    internal bool TryOverwriteDense(long index, JsValue value)
    {
        if ((ulong)index < (ulong)_items.Count && IsPlainSlot((uint)index))
        {
            _items[(int)index] = value;
            return true;
        }

        return false;
    }

    /// <summary>[[Set]](index, value, this array) without the string-key
    /// round trip. Returns false when the caller must take the generic path,
    /// which also decides whether a rejected write throws.</summary>
    internal bool TrySetIndexed(long index, JsValue value)
    {
        var count = (uint)_items.Count;
        if ((ulong)index > count)
        {
            return false;
        }

        var idx = (uint)index;
        if (idx < count)
        {
            if (IsPlainSlot(idx))
            {
                _items[(int)idx] = value;
                return true;
            }

            // A bag element can be an accessor or read-only.
            if (IsBag(idx) || !CanCreateIndexBySet(idx))
            {
                return false;
            }

            _items[(int)idx] = value;
            _holes!.Remove(idx);
            RecomputeSlow();
            return true;
        }

        // A far-sparse write can leave a bag element exactly at the append slot.
        if (count >= Array.MaxLength || IsBag(idx) || !CanCreateIndexBySet(idx))
        {
            return false;
        }

        _items.Add(value);
        if (idx >= _length)
        {
            _length = idx + 1;
        }

        return true;
    }

    /// <summary>Whether [[Set]] of an index this array does not own reduces to
    /// adding a plain data element. §10.1.9.2 OrdinarySetWithOwnDescriptor
    /// walks the prototype chain, where an accessor or a read-only element at
    /// the index would win; without any indexed prototype property it ends in
    /// CreateDataProperty. §10.4.2.1 [[DefineOwnProperty]] then needs an
    /// extensible array and, at or above length, a writable length.</summary>
    private bool CanCreateIndexBySet(uint idx)
        => Extensible && (_lengthWritable || idx < _length) && PrototypeChainHasNoIndices();

    /// <summary>For an index below the dense count: whether the slot holds an
    /// own writable, enumerable, configurable data element.</summary>
    private bool IsPlainSlot(uint idx) => !_items[(int)idx].IsNoElement;

    /// <summary>Dense fast-path define: in-range overwrite or exact append on
    /// a hole-free, bag-free array (CreateDataProperty semantics — prototype
    /// setters do NOT fire). Returns false when the caller must take the
    /// generic (spec-observable) path.</summary>
    internal bool TrySetDense(long index, JsValue value)
    {
        if (_slow || (ulong)index > (ulong)_items.Count)
        {
            return false;
        }

        var i = (int)index;
        if (i < _items.Count)
        {
            _items[i] = value;
            return true;
        }

        if (!Extensible || (!_lengthWritable && (uint)i >= _length))
        {
            return false;
        }

        _items.Add(value);
        if (_length < (uint)_items.Count)
        {
            _length = (uint)_items.Count;
        }

        return true;
    }

    /// <summary>True when every index below <c>length</c> is an own, writable,
    /// enumerable, configurable data element in the dense store. Element reads
    /// and overwrites below <c>length</c> then never reach the prototype chain
    /// or run user code.</summary>
    private bool IsPlainDense => !_slow && _length == (uint)_items.Count;

    /// <summary>Array.prototype.push on a plain dense array. Appending creates
    /// new indices, so [[Set]] would consult the prototype chain; the fast
    /// path requires a chain without indexed properties. Returns false when
    /// the caller must take the spec path.</summary>
    internal bool TryPushDense(ReadOnlySpan<JsValue> values)
    {
        if (!IsPlainDense || !Extensible || !_lengthWritable
            || _items.Count > Array.MaxLength - values.Length
            || !PrototypeChainHasNoIndices())
        {
            return false;
        }

        _items.Splice(_items.Count, 0, values);
        _length = (uint)_items.Count;
        return true;
    }

    /// <summary>Array.prototype.shift on a plain dense array. Every move
    /// overwrites an own data element and the last one is deleted, so the
    /// prototype chain is never consulted.</summary>
    internal bool TryShiftDense(out JsValue first)
    {
        if (!IsPlainDense || _length == 0 || !_lengthWritable)
        {
            first = JsValue.Undefined;
            return false;
        }

        first = _items[0];
        _items.Splice(0, 1, default);
        _length--;
        return true;
    }

    /// <summary>Array.prototype.pop on a plain dense array. Reading, deleting
    /// the last own data element and shrinking a writable length consult no
    /// prototype and run no user code.</summary>
    internal bool TryPopDense(out JsValue last)
    {
        if (!IsPlainDense || _length == 0 || !_lengthWritable)
        {
            last = JsValue.Undefined;
            return false;
        }

        last = _items.RemoveLast();
        _length--;
        return true;
    }

    /// <summary>Set(array, "length", <paramref name="len"/>, true) when it can
    /// neither fail nor run user code: the length is writable and no bag
    /// element can stop a shrink (§10.4.2.4 ArraySetLength).</summary>
    internal bool TrySetLength(long len)
    {
        if (!_lengthWritable || (ulong)len > uint.MaxValue || _bagIndices is { Count: > 0 })
        {
            return false;
        }

        _ = ApplyLength((uint)len);
        return true;
    }

    /// <summary>CreateDataPropertyOrThrow of <paramref name="values"/> at
    /// <paramref name="index"/>, <paramref name="index"/> + 1, … on an array
    /// with no element at or above <paramref name="index"/>. Defining an own
    /// element consults no prototype. <paramref name="values"/> must not view
    /// this array's storage.</summary>
    internal bool TryCreateDenseRange(long index, ReadOnlySpan<JsValue> values)
    {
        if (_slow || index != _items.Count || !Extensible
            || _items.Count > Array.MaxLength - values.Length
            || (!_lengthWritable && index + values.Length > _length))
        {
            return false;
        }

        _items.Splice(_items.Count, 0, values);
        if (_length < (uint)_items.Count)
        {
            _length = (uint)_items.Count;
        }

        return true;
    }

    /// <summary>Array.prototype.splice element moves on a plain dense array of
    /// length <paramref name="len"/>, after the removed elements were copied.
    /// Growth creates new indices, so it needs an extensible array and a
    /// prototype chain without indexed properties. Unshift is a splice at 0.</summary>
    internal bool TrySpliceDense(long len, long start, long deleteCount, ReadOnlySpan<JsValue> insert)
    {
        if (!IsPlainDense || len != _length || !_lengthWritable)
        {
            return false;
        }

        if (insert.Length > deleteCount
            && (!Extensible
                || _items.Count > Array.MaxLength - (insert.Length - (int)deleteCount)
                || !PrototypeChainHasNoIndices()))
        {
            return false;
        }

        _items.Splice((int)start, (int)deleteCount, insert);
        _length = (uint)_items.Count;
        return true;
    }

    /// <summary>The elements of a plain dense array, or false. The span is a
    /// view of live storage: copy it before running user code.</summary>
    internal bool TryGetDenseSpan(out ReadOnlySpan<JsValue> items)
    {
        if (!IsPlainDense)
        {
            items = default;
            return false;
        }

        items = _items.AsSpan();
        return true;
    }

    /// <summary>Overwrite an existing writable dense prefix. Recheck after
    /// comparators have had a chance to change the receiver.</summary>
    internal bool TryOverwriteDensePrefix(ReadOnlySpan<JsValue> values)
    {
        if (!IsPlainDense || values.Length > _items.Count)
        {
            return false;
        }
        values.CopyTo(_items.AsSpan());
        return true;
    }

    /// <summary>Spread (<c>[...src]</c>, <c>f(...src)</c>) of a plain dense
    /// array whose iteration is the unmodified %Array.prototype.values% with
    /// %ArrayIteratorPrototype%.next. That iteration reads each element in
    /// order and runs no user code, so copying the elements gives the same
    /// result without iterator and result objects.</summary>
    internal bool TryAppendSpread(JsValue iterable)
    {
        if (!iterable.IsObject || iterable.AsObject is not JsArray src || ReferenceEquals(src, this)
            || !src.CanCopySpread())
        {
            return false;
        }

        var items = src._items.AsSpan();
        if (IsPlainDense && Extensible && _lengthWritable && _items.Count <= Array.MaxLength - items.Length)
        {
            _items.Splice(_items.Count, 0, items);
            _length = (uint)_items.Count;
            return true;
        }

        foreach (var v in items)
        {
            Append(v);
        }

        return true;
    }

    internal bool CanCopySpread() => IsPlainDense && IntrinsicIterationRealm() is not null;

    /// <summary>The realm of %Array.prototype.values% when this array iterates
    /// with it and %ArrayIteratorPrototype%.next unmodified, else null.</summary>
    private JsRealm? IntrinsicIterationRealm()
    {
        if (Prototype is not JsArray proto || proto._protoCache is not { ValuesFn: { } values, IteratorNext: { } next })
        {
            return null;
        }

        if (GetOwnPropertyDescriptor(Intrinsics.SymbolCtor.Iterator) is not null)
        {
            return null;
        }

        return proto.GetOwnPropertyDescriptor(Intrinsics.SymbolCtor.Iterator) is { IsAccessor: false } iter
            && iter.Value.IsObject && ReferenceEquals(iter.Value.AsObject, values)
            && proto._realm.ArrayIteratorPrototype.GetOwnPropertyDescriptor("next") is { IsAccessor: false } nx
            && nx.Value.IsObject && ReferenceEquals(nx.Value.AsObject, next)
                ? proto._realm
                : null;
    }

    /// <summary>§7.4.3 GetIterator(array, sync) when the array iterates with
    /// the unmodified %Array.prototype.values% and
    /// %ArrayIteratorPrototype%.next. Those lookups and the values() call run
    /// no user code, so the record is a new array iterator and that next.</summary>
    internal bool TryGetIntrinsicIterator(out IteratorRecord record)
    {
        if (IntrinsicIterationRealm() is not { } realm)
        {
            record = default;
            return false;
        }

        var iterator = new Intrinsics.JsArrayIterator(realm, this, Intrinsics.ArrayIteratorKind.Value);
        record = new IteratorRecord(JsValue.Object(iterator), JsValue.Object(realm.ArrayIteratorNext!), Done: false);
        return true;
    }

    /// <summary>Record the intrinsic iteration functions on %Array.prototype%
    /// so <see cref="TryAppendSpread"/> can detect a modified protocol.</summary>
    internal void SetIntrinsicValues(JsObject valuesFn) => (_protoCache ??= new()).ValuesFn = valuesFn;

    internal void SetIntrinsicIteratorNext(JsObject next) => (_protoCache ??= new()).IteratorNext = next;

    /// <summary>True when no prototype can hold an array index: the chain is
    /// arrays without elements followed only by ordinary objects without
    /// index keys. A [[Set]] that appends then creates an own data element
    /// without meeting an inherited setter or non-writable element.</summary>
    private bool PrototypeChainHasNoIndices()
    {
        for (var o = Prototype; o is not null; o = o.Prototype)
        {
            if (o is not JsArray pa || pa._items.Count != 0 || pa._bagIndices is { Count: > 0 })
            {
                return false;
            }

            if (pa.OrdinaryAncestorsHaveNoIndices())
            {
                return true;
            }
        }

        return true;
    }

    /// <summary>Whether every ancestor of this array is an ordinary object
    /// without index keys. Cached per <see cref="JsObject.ProtoEpoch"/>: an
    /// ancestor that is used as a prototype bumps the epoch when it gains a
    /// key or is relinked.</summary>
    private bool OrdinaryAncestorsHaveNoIndices()
    {
        var cache = _protoCache ??= new();
        if (!cache.CheckedValid || cache.CheckedEpoch != ProtoEpoch)
        {
            cache.NoIndices = ScanOrdinaryAncestors();
            cache.CheckedEpoch = ProtoEpoch;
            cache.CheckedValid = true;
        }

        return cache.NoIndices;
    }

    private bool ScanOrdinaryAncestors()
    {
        for (var o = Prototype; o is not null; o = o.Prototype)
        {
            if (o.GetType() != typeof(JsObject))
            {
                return false;
            }

            foreach (var key in o.Keys)
            {
                if (IsArrayIndex(key, out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>State kept only on arrays that serve as prototypes, such as
    /// %Array.prototype%.</summary>
    private sealed class PrototypeCache
    {
        public JsObject? ValuesFn;
        public JsObject? IteratorNext;
        public int CheckedEpoch;
        public bool CheckedValid;
        public bool NoIndices;
    }

    /// <summary>§7.2.2 IsArray. Proxies around arrays unwrap recursively and
    /// revoked proxies throw.</summary>
    public static bool IsArray(JsValue v, JsRealm? realm = null)
    {
        if (!v.IsObject)
        {
            return false;
        }

        var obj = v.AsObject;
        while (obj is JsProxy proxy)
        {
            if (proxy.Target is null)
            {
                throw new JsThrow(realm is not null
                    ? realm.NewTypeError("Cannot perform IsArray on a revoked proxy")
                    : JsValue.String("Cannot perform IsArray on a revoked proxy"));
            }

            obj = proxy.Target;
        }
        return obj is JsArray;
    }

    /// <summary>Canonical array index per §6.1.7: a String <c>P</c> such that
    /// <c>ToString(ToUint32(P)) === P</c> and value &lt; 2^32 - 1.</summary>
    public static bool IsArrayIndex(string key, out uint index)
    {
        index = 0;
        if (key.Length == 0)
        {
            return false;
        }
        // No leading zeros (except literal "0").
        if (key[0] == '0' && key.Length > 1)
        {
            return false;
        }
        // Digits-only check.
        for (var i = 0; i < key.Length; i++)
        {
            if (key[i] < '0' || key[i] > '9')
            {
                return false;
            }
        }
        if (!uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index))
        {
            return false;
        }

        return index < uint.MaxValue;
    }

    public static string IndexToString(uint i) => i.ToString(CultureInfo.InvariantCulture);

    private bool IsHole(uint idx) => _holes is { } h && h.Contains(idx);

    private bool IsBag(uint idx) => _bagIndices is { } b && b.Contains(idx);

    private void RecomputeSlow()
        => _slow = _holes is { Count: > 0 } || _bagIndices is { Count: > 0 };

    private void MakeHole(uint idx)
    {
        _items[(int)idx] = JsValue.NoElement;
        (_holes ??= new HashSet<uint>()).Add(idx);
        _slow = true;
    }

    // ---------------- Overridden hot-path accessors ----------------

    public override JsValue Get(string name)
    {
        if (name == "length")
        {
            return JsValue.Number(_length);
        }

        if (IsArrayIndex(name, out var idx))
        {
            if (idx < (uint)_items.Count)
            {
                if (!_slow)
                {
                    return _items[(int)idx];
                }

                if (IsBag(idx))
                {
                    return base.Get(name);
                }

                if (!IsHole(idx))
                {
                    return _items[(int)idx];
                }
            }
            // Hole or beyond the dense prefix — bag miss falls through to the
            // prototype chain via the base walk.
            return base.Get(name);
        }

        return base.Get(name);
    }

    public override void Set(string name, JsValue value)
    {
        if (name == "length")
        {
            SetLengthValue(value);
            return;
        }
        if (IsArrayIndex(name, out var idx))
        {
            if (IsBag(idx))
            {
                base.Set(name, value);
                return;
            }

            SetIndexChecked(idx, value);
            return;
        }
        base.Set(name, value);
    }

    public override bool HasOwn(string name)
    {
        if (name == "length")
        {
            return true;
        }

        if (IsArrayIndex(name, out var idx))
        {
            if (idx < (uint)_items.Count)
            {
                if (!_slow)
                {
                    return true;
                }

                if (IsBag(idx))
                {
                    return base.HasOwn(name);
                }

                return !IsHole(idx);
            }
            return _slow && IsBag(idx) && base.HasOwn(name);
        }

        return base.HasOwn(name);
    }

    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        if (name == "length")
        {
            return PropertyDescriptor.Data(JsValue.Number(_length), writable: _lengthWritable, enumerable: false, configurable: false);
        }

        if (IsArrayIndex(name, out var idx))
        {
            if (idx < (uint)_items.Count)
            {
                if (!_slow)
                {
                    return PropertyDescriptor.Data(_items[(int)idx], writable: true, enumerable: true, configurable: true);
                }

                if (IsBag(idx))
                {
                    return base.GetOwnPropertyDescriptor(name);
                }

                if (!IsHole(idx))
                {
                    return PropertyDescriptor.Data(_items[(int)idx], writable: true, enumerable: true, configurable: true);
                }

                return null;
            }
            return _slow && IsBag(idx) ? base.GetOwnPropertyDescriptor(name) : null;
        }

        return base.GetOwnPropertyDescriptor(name);
    }

    public override bool DefineOwnProperty(string name, PropertyDescriptor desc)
    {
        if (name == "length")
        {
            if (desc.IsAccessor)
            {
                return false;
            }

            // §10.4.2.1 ArraySetLength steps 3-5 — BOTH coercions (and the
            // RangeError) run BEFORE OrdinaryDefineOwnProperty validation.
            var newLen = ToUint32Checked(desc.Value);
            if (desc.Configurable || desc.Enumerable)
            {
                return false;
            }

            if (!_lengthWritable && (newLen != _length || desc.Writable))
            {
                return false;
            }

            var ok = ApplyLength(newLen);
            if (!desc.Writable)
            {
                _lengthWritable = false;
            }

            return ok;
        }
        if (IsArrayIndex(name, out var idx))
        {
            // Defining an index at/above length is a length change — rejected
            // when length is non-writable.
            if (!_lengthWritable && idx >= _length)
            {
                return false;
            }

            var inBag = IsBag(idx);
            if (!inBag && !desc.IsAccessor && desc.Writable && desc.Enumerable && desc.Configurable)
            {
                return SetIndexChecked(idx, desc.Value);
            }

            // Deviating attributes (or an accessor) migrate the element to the
            // base bag, which owns validation from here on.
            if (!inBag && idx < (uint)_items.Count && !IsHole(idx))
            {
                // Seed the bag with the current dense descriptor so redefine
                // validation sees the real prior state.
                ForceDefineOwnProperty(name, PropertyDescriptor.Data(_items[(int)idx], writable: true, enumerable: true, configurable: true));
            }

            if (!base.DefineOwnProperty(name, desc))
            {
                return false;
            }

            if (!inBag)
            {
                (_bagIndices ??= new HashSet<uint>()).Add(idx);
                _slow = true;
                _holes?.Remove(idx);
                if (idx < (uint)_items.Count)
                {
                    _items[(int)idx] = JsValue.NoElement;
                }
            }

            if (idx >= _length)
            {
                _length = idx + 1;
            }

            return true;
        }
        return base.DefineOwnProperty(name, desc);
    }

    /// <summary>Write an index slot honoring the exotic invariants: dense
    /// overwrite/append, small-gap growth with real holes, far-sparse bag
    /// storage. Returns false when the write is rejected (non-writable length
    /// growth, non-extensible add).</summary>
    private bool SetIndexChecked(uint idx, JsValue value)
    {
        var count = (uint)_items.Count;
        if (idx < count)
        {
            if (IsHole(idx))
            {
                if (!Extensible)
                {
                    return false;
                }

                _items[(int)idx] = value;
                _holes!.Remove(idx);
                RecomputeSlow();
                return true;
            }

            _items[(int)idx] = value;
            return true;
        }

        // New property — growth/extensibility checks apply.
        if (!Extensible)
        {
            return false;
        }

        if (!_lengthWritable && idx >= _length)
        {
            return false;
        }

        if (idx == count)
        {
            _items.Add(value);
        }
        else if (idx - count <= MaxDenseGap && idx < int.MaxValue)
        {
            // A far-sparse element below idx keeps its bag entry and gets a
            // placeholder slot; marking it a hole too would hide it.
            var holes = _holes ??= new HashSet<uint>();
            for (var j = count; j < idx; j++)
            {
                _items.Add(JsValue.NoElement);
                if (!IsBag(j))
                {
                    holes.Add(j);
                }
            }

            _items.Add(value);
            _slow = true;
        }
        else
        {
            ForceDefineOwnProperty(IndexToString(idx),
                PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
            (_bagIndices ??= new HashSet<uint>()).Add(idx);
            _slow = true;
        }

        if (idx >= _length)
        {
            _length = idx + 1;
        }

        return true;
    }

    /// <summary>For an array-index or <c>length</c> string key the partial
    /// define must reach the dense backing (or the magic <c>length</c> setter),
    /// not the base property-bag — so we route it through the array's own
    /// [[DefineOwnProperty]] with a descriptor that merges the caller's
    /// specified fields onto the current slot's attributes. Non-index string
    /// keys and symbol keys defer to the base ordinary-object partial path.</summary>
    protected internal override bool DefineOwnPropertyPartial(JsPropertyKey key, PropertyDescriptor desc, DescriptorFields present)
    {
        if (!key.IsSymbol)
        {
            var s = key.AsString;
            if (s == "length")
            {
                // An attribute-only redefine (no value field) must not re-run
                // the length coercion/validation with the synthesized current
                // value — apply the writable bit directly.
                if (!present.HasValue)
                {
                    if (desc.IsAccessor || (present.HasEnumerable && desc.Enumerable) || (present.HasConfigurable && desc.Configurable))
                    {
                        return false;
                    }

                    if (present.HasWritable)
                    {
                        if (!_lengthWritable && desc.Writable)
                        {
                            return false;
                        }

                        _lengthWritable = desc.Writable;
                    }

                    return true;
                }

                var mergedLen = MergeForExotic(GetOwnPropertyDescriptor(s), desc, present);
                return DefineOwnProperty(s, mergedLen);
            }
            if (IsArrayIndex(s, out _))
            {
                var cur = GetOwnPropertyDescriptor(s);
                var merged = MergeForExotic(cur, desc, present);
                return DefineOwnProperty(s, merged);
            }
        }
        return base.DefineOwnPropertyPartial(key, desc, present);
    }

    /// <summary>Fold the <paramref name="present"/> fields of <paramref name="desc"/>
    /// onto <paramref name="cur"/> (or onto default false/undefined for a
    /// fresh slot) to produce the resolved descriptor an exotic
    /// [[DefineOwnProperty]] expects. Mirrors the inheritance the base
    /// <see cref="JsObject.DefineOwnPropertyPartial"/> performs but returns
    /// the merged value instead of writing it.</summary>
    private static PropertyDescriptor MergeForExotic(PropertyDescriptor? cur, PropertyDescriptor desc, DescriptorFields present)
    {
        // §10.1.6.3 — the RESULT kind follows field presence: a generic
        // descriptor ({} / attributes only) keeps the current kind's payload.
        var wantsData = present.HasValue || present.HasWritable;
        var wantsAccessor = present.HasGet || present.HasSet;
        if (cur is null)
        {
            return wantsAccessor
                ? PropertyDescriptor.Accessor(
                    present.HasGet ? desc.Getter : null,
                    present.HasSet ? desc.Setter : null,
                    present.HasEnumerable && desc.Enumerable,
                    present.HasConfigurable && desc.Configurable)
                : PropertyDescriptor.Data(
                    present.HasValue ? desc.Value : JsValue.Undefined,
                    present.HasWritable && desc.Writable,
                    present.HasEnumerable && desc.Enumerable,
                    present.HasConfigurable && desc.Configurable);
        }
        var c = cur.Value;
        var enumerable = present.HasEnumerable ? desc.Enumerable : c.Enumerable;
        var configurable = present.HasConfigurable ? desc.Configurable : c.Configurable;
        var resultIsAccessor = wantsAccessor || (c.IsAccessor && !wantsData);
        if (resultIsAccessor)
        {
            return PropertyDescriptor.Accessor(
                present.HasGet ? desc.Getter : (c.IsAccessor ? c.Getter : null),
                present.HasSet ? desc.Setter : (c.IsAccessor ? c.Setter : null),
                enumerable, configurable);
        }
        var writable = present.HasWritable ? desc.Writable : (!c.IsAccessor && c.Writable);
        var value = present.HasValue ? desc.Value : (c.IsAccessor ? JsValue.Undefined : c.Value);
        return PropertyDescriptor.Data(value, writable, enumerable, configurable);
    }

    public override bool Delete(string name)
    {
        if (name == "length")
        {
            return false; // non-configurable
        }

        if (IsArrayIndex(name, out var idx))
        {
            if (IsBag(idx))
            {
                if (!base.Delete(name))
                {
                    return false; // non-configurable element
                }

                _bagIndices!.Remove(idx);
                if (idx < (uint)_items.Count)
                {
                    MakeHole(idx);
                }

                RecomputeSlow();
                return true;
            }
            if (idx < (uint)_items.Count)
            {
                if (!IsHole(idx))
                {
                    MakeHole(idx);
                }

                return true;
            }
            return true; // absent — delete succeeds
        }
        return base.Delete(name);
    }

    // ---------------- Enumeration ----------------

    /// <summary>Bag indices at/above the dense prefix, ascending — they sort
    /// after every dense index so a simple append preserves spec order.</summary>
    private List<uint>? SortedBagTail()
    {
        if (_bagIndices is not { Count: > 0 } bag)
        {
            return null;
        }

        List<uint>? tail = null;
        var count = (uint)_items.Count;
        foreach (var i in bag)
        {
            if (i >= count)
            {
                (tail ??= new List<uint>()).Add(i);
            }
        }

        tail?.Sort();
        return tail;
    }

    public override IEnumerable<string> Keys
    {
        get
        {
            for (var i = 0u; i < (uint)_items.Count; i++)
            {
                if (_slow && IsHole(i))
                {
                    continue;
                }

                yield return IndexToString(i);
            }

            if (SortedBagTail() is { } tail)
            {
                foreach (var i in tail)
                {
                    yield return IndexToString(i);
                }
            }

            yield return "length";
            foreach (var key in base.Keys)
            {
                if (IsArrayIndex(key, out _))
                {
                    continue; // bag-resident indices already yielded in order
                }

                yield return key;
            }
        }
    }

    public override IEnumerable<JsPropertyKey> OwnPropertyKeys
    {
        get
        {
            foreach (var key in Keys)
            {
                yield return JsPropertyKey.String(key);
            }

            foreach (var key in base.OwnPropertyKeys)
            {
                if (!key.IsSymbol)
                {
                    continue; // string keys already yielded (spec order)
                }

                yield return key;
            }
        }
    }

    public override IEnumerable<string> EnumerableKeys()
    {
        for (var i = 0u; i < (uint)_items.Count; i++)
        {
            if (_slow)
            {
                if (IsHole(i))
                {
                    continue;
                }

                if (IsBag(i)
                    && base.GetOwnPropertyDescriptor(IndexToString(i)) is { Enumerable: false })
                {
                    continue;
                }
            }

            yield return IndexToString(i);
        }

        if (SortedBagTail() is { } tail)
        {
            foreach (var i in tail)
            {
                if (base.GetOwnPropertyDescriptor(IndexToString(i)) is { Enumerable: true })
                {
                    yield return IndexToString(i);
                }
            }
        }

        foreach (var key in base.EnumerableKeys())
        {
            if (IsArrayIndex(key, out _))
            {
                continue;
            }

            yield return key;
        }
    }

    // ---------------- Internals ----------------

    private void SetLengthValue(JsValue value)
    {
        // §10.4.2.1 — the coercion (and its RangeError) runs even when the
        // write will be rejected by a non-writable length.
        var newLen = ToUint32Checked(value);
        if (!_lengthWritable)
        {
            return; // sloppy write to a non-writable length is ignored
        }

        _ = ApplyLength(newLen);
    }

    /// <summary>ArraySetLength steps 3-5: ToUint32(V) and ToNumber(V) are BOTH
    /// evaluated (observable valueOf calls), then compared; a mismatch is a
    /// RangeError.</summary>
    private uint ToUint32Checked(JsValue value)
    {
        var vm = _realm.ActiveVm;
        var prim1 = AbstractOperations.ToPrimitive(vm, value, "number");
        var n1 = JsValue.ToNumber(prim1);
        var nu = ToUint32(n1);
        var prim2 = value.IsObject ? AbstractOperations.ToPrimitive(vm, value, "number") : prim1;
        var n2 = JsValue.ToNumber(prim2);
        if (double.IsNaN(n2) || nu != n2)
        {
            // The abrupt completion belongs to the RUNNING execution context's
            // realm (§10.4.2.1 runs ToUint32 there), not the array's realm.
            var throwRealm = JsVm.ActiveOnThread?.Realm ?? vm?.Realm ?? _realm;
            throw new JsThrow(throwRealm.NewRangeError("Invalid array length"));
        }

        return nu;
    }

    private static uint ToUint32(double n)
    {
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            return 0;
        }

        var t = Math.Truncate(n);
        var m = t % 4294967296d;
        if (m < 0)
        {
            m += 4294967296d;
        }

        return (uint)m;
    }

    /// <summary>§10.4.2.1 ArraySetLength steps 14-16 — shrinking deletes
    /// elements from high to low and STOPS at the first non-configurable one:
    /// length ends at that index + 1 and the operation reports failure (the
    /// defineProperty caller turns that into a TypeError).</summary>
    private bool ApplyLength(uint newLen)
    {
        if (newLen < _length)
        {
            // A non-configurable bag element ≥ newLen clamps the shrink.
            if (_bagIndices is { Count: > 0 } bag)
            {
                var clamp = -1L;
                foreach (var i in bag)
                {
                    if (i >= newLen
                        && base.GetOwnPropertyDescriptor(IndexToString(i)) is { Configurable: false })
                    {
                        clamp = Math.Max(clamp, i);
                    }
                }

                if (clamp >= 0)
                {
                    ShrinkTo((uint)clamp + 1);
                    return false;
                }
            }

            ShrinkTo(newLen);
        }
        else
        {
            _length = newLen;
        }

        return true;
    }

    private void ShrinkTo(uint newLen)
    {
        if (newLen < (uint)_items.Count)
        {
            _items.Splice((int)newLen, _items.Count - (int)newLen, default);
        }

        _holes?.RemoveWhere(i => i >= newLen);
        if (_bagIndices is { Count: > 0 } bag)
        {
            List<uint>? gone = null;
            foreach (var i in bag)
            {
                if (i >= newLen)
                {
                    (gone ??= new List<uint>()).Add(i);
                }
            }

            if (gone is not null)
            {
                foreach (var i in gone)
                {
                    base.Delete(IndexToString(i));
                    bag.Remove(i);
                }
            }
        }

        _length = newLen;
        RecomputeSlow();
    }

    public override string ToString() => "[object Array]";

    /// <summary>The dense element store: a contiguous run inside a buffer with
    /// free slots at both ends. Removing or inserting near either end moves
    /// the shorter side, so shift and unshift are amortized O(1) like push.
    /// Callers bound every index by <see cref="Count"/>.</summary>
    private struct ElementStore
    {
        private JsValue[] _buf;
        private int _head;

        public ElementStore()
        {
            _buf = [];
            _head = 0;
            Count = 0;
        }

        public ElementStore(JsValue[] items)
        {
            _buf = items;
            Count = items.Length;
        }

        public ElementStore(JsValue onlyElement)
        {
            _buf = [onlyElement];
            Count = 1;
        }

        public int Count { get; private set; }

        public JsValue this[int index]
        {
            get => _buf[_head + index];
            set => _buf[_head + index] = value;
        }

        public Span<JsValue> AsSpan() => _buf.AsSpan(_head, Count);

        public void EnsureCapacity(int capacity)
        {
            if (capacity > _buf.Length - _head)
            {
                ReserveTail(capacity - Count);
            }
        }

        public JsValue RemoveLast()
        {
            Count--;
            ref var slot = ref _buf[_head + Count];
            var last = slot;
            slot = default;
            if (Count == 0)
            {
                _head = 0;
            }

            return last;
        }

        public void Add(JsValue value)
        {
            if (_head + Count == _buf.Length)
            {
                ReserveTail(1);
            }

            _buf[_head + Count] = value;
            Count++;
        }

        /// <summary>Replace <paramref name="deleteCount"/> elements at
        /// <paramref name="start"/> with <paramref name="insert"/>, which must
        /// not alias this store.</summary>
        public void Splice(int start, int deleteCount, ReadOnlySpan<JsValue> insert)
        {
            var tail = Count - start - deleteCount;
            var delta = insert.Length - deleteCount;
            if (delta != 0)
            {
                if (start < tail)
                {
                    // Move the prefix instead of the longer suffix.
                    if (delta > _head)
                    {
                        ReserveHead(delta);
                    }

                    var newHead = _head - delta;
                    Array.Copy(_buf, _head, _buf, newHead, start);
                    if (delta < 0)
                    {
                        Array.Clear(_buf, _head, -delta);
                    }

                    _head = newHead;
                }
                else
                {
                    if (delta > 0 && _head + Count + delta > _buf.Length)
                    {
                        ReserveTail(delta);
                    }

                    Array.Copy(_buf, _head + start + deleteCount, _buf, _head + start + insert.Length, tail);
                    if (delta < 0)
                    {
                        Array.Clear(_buf, _head + Count + delta, -delta);
                    }
                }

                Count += delta;
            }

            insert.CopyTo(_buf.AsSpan(_head + start));
            if (Count == 0)
            {
                _head = 0;
            }
        }

        /// <summary>Make room for <paramref name="extra"/> elements after the
        /// run. Reuses front slack when at least half the buffer is free.</summary>
        private void ReserveTail(int extra)
        {
            var needed = Count + extra;
            if (needed <= _buf.Length / 2)
            {
                Array.Copy(_buf, _head, _buf, 0, Count);
                Array.Clear(_buf, Math.Max(Count, _head), _head + Count - Math.Max(Count, _head));
                _head = 0;
                return;
            }

            var next = new JsValue[Grow(needed)];
            Array.Copy(_buf, _head, next, 0, Count);
            _buf = next;
            _head = 0;
        }

        /// <summary>Make room for <paramref name="extra"/> elements before the
        /// run, keeping the old tail slack and adding as much again in front.</summary>
        private void ReserveHead(int extra)
        {
            var needed = Count + extra;
            if (needed <= _buf.Length / 2)
            {
                // Enough room already: slide the run toward the end and keep
                // half of the free slots in front, instead of growing.
                var slid = extra + ((_buf.Length - needed) / 2);
                Array.Copy(_buf, _head, _buf, slid, Count);
                Array.Clear(_buf, _head, Math.Min(Count, slid - _head));
                _head = slid;
                return;
            }

            var tailSlack = _buf.Length - _head - Count;
            var capacity = Grow(needed + tailSlack);
            var next = new JsValue[capacity];
            var newHead = capacity - tailSlack - Count;
            Array.Copy(_buf, _head, next, newHead, Count);
            _buf = next;
            _head = newHead;
        }

        private int Grow(int needed)
        {
            var capacity = Math.Max(4, _buf.Length * 2L);
            if (capacity > Array.MaxLength)
            {
                capacity = Array.MaxLength;
            }

            return (int)Math.Max(capacity, needed);
        }
    }
}
