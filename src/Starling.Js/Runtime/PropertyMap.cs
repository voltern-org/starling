// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Js.Runtime;

/// <summary>
/// Dictionary-mode storage for an object's string-keyed properties.
/// </summary>
/// <remarks>
/// Entries sit in one array in creation order, which §10.1.11.1 requires for
/// own-key enumeration. A delete leaves an empty entry and a re-added key
/// appends, so an index never names a different key until
/// <see cref="Layout"/> changes. The global binding cache relies on that to
/// revalidate a hit by reading the entry's flags instead of hashing the name.
/// </remarks>
internal sealed class PropertyMap
{
    /// <summary>Set on every entry that holds a property. An empty entry has no
    /// flags, so a flags test also rejects a deleted property.</summary>
    internal const byte Live = 0x80;

    internal sealed class NativeAccessor(JsRealm realm, Func<JsValue, JsValue[], JsValue> get, Func<JsValue, JsValue[], JsValue>? set)
    {
        public PropertyDescriptor Create(string name) => PropertyDescriptor.Accessor(
            new JsNativeFunction(realm, $"get {name}", 0, get),
            set is null ? null : new JsNativeFunction(realm, $"set {name}", 1, set),
            enumerable: true, configurable: true);
    }

    /// <summary>One property. <see cref="Flags"/> holds
    /// <see cref="PropertyDescriptor.Flags"/> plus <see cref="Live"/>.</summary>
    internal struct Entry
    {
        public string? Key;
        public JsValue Value;
        // Reuse the getter slot rather than growing every dictionary entry.
        private object? _getterOrPending;
        public JsObject? Setter;
        public byte Flags;

        public readonly JsObject? Getter => (JsObject?)_getterOrPending;

        public void Materialize()
        {
            if (_getterOrPending is NativeAccessor pending)
            {
                Set(pending.Create(Key!));
            }
        }

        public void Set(in PropertyDescriptor desc)
        {
            Value = desc.Value;
            _getterOrPending = desc.Getter;
            Setter = desc.Setter;
            Flags = (byte)(desc.Flags | Live);
        }

        public void Defer(NativeAccessor accessor)
        {
            Set(PropertyDescriptor.Accessor(null, null, enumerable: true, configurable: true));
            _getterOrPending = accessor;
        }
    }

    private const int MinCompactDeleted = 8;

    private readonly Dictionary<string, int> _indices;
    private Entry[] _entries;
    private int _used;
    private int _deleted;

    public PropertyMap(int capacity)
    {
        _indices = new Dictionary<string, int>(capacity, StringComparer.Ordinal);
        _entries = capacity == 0 ? System.Array.Empty<Entry>() : new Entry[capacity];
    }

    /// <summary>Changes whenever entries move to new indices or a cached index
    /// must stop matching.</summary>
    public int Layout { get; private set; }

    public int Count => _indices.Count;

    /// <summary>Grows on every add and falls only when <see cref="Layout"/>
    /// changes, so an unchanged pair of the two proves no name was added.</summary>
    public int EntryCount => _used;

    public bool ContainsKey(string name) => _indices.ContainsKey(name);

    /// <summary>The entry index of <paramref name="name"/>, or -1.</summary>
    public int IndexOf(string name) => _indices.TryGetValue(name, out var index) ? index : -1;

    /// <summary>The entry at <paramref name="index"/>. The reference is valid
    /// until the next add or delete.</summary>
    public ref Entry EntryAt(int index)
    {
        ref var entry = ref _entries[index];
        if ((entry.Flags & PropertyDescriptor.AccessorFlag) != 0)
        {
            entry.Materialize();
        }

        return ref entry;
    }

    public bool TryGetValue(string name, out PropertyDescriptor desc)
    {
        if (_indices.TryGetValue(name, out var index))
        {
            ref var entry = ref EntryAt(index);
            desc = PropertyDescriptor.FromFlags(entry.Value, entry.Getter, entry.Setter, entry.Flags);
            return true;
        }

        desc = default;
        return false;
    }

    /// <summary>Adds <paramref name="name"/> at the end, or replaces its
    /// descriptor in place so it keeps its creation position.</summary>
    public void Put(string name, in PropertyDescriptor desc) => GetOrAdd(name).Set(desc);

    public void Put(string name, NativeAccessor accessor) => GetOrAdd(name).Defer(accessor);

    private ref Entry GetOrAdd(string name)
    {
        ref var index = ref CollectionsMarshal.GetValueRefOrAddDefault(_indices, name, out var exists);
        if (!exists)
        {
            if (_used == _entries.Length)
            {
                System.Array.Resize(ref _entries, _entries.Length == 0 ? 4 : _entries.Length * 2);
            }

            index = _used++;
        }

        ref var entry = ref _entries[index];
        entry.Key = name;
        return ref entry;
    }

    public bool Remove(string name)
    {
        if (!_indices.Remove(name, out var index))
        {
            return false;
        }

        _entries[index] = default;
        _deleted++;
        if (_deleted >= MinCompactDeleted && _deleted > _indices.Count)
        {
            Compact();
        }

        return true;
    }

    /// <summary>The value of the data property at <paramref name="index"/>,
    /// when <see cref="Layout"/> still equals <paramref name="layout"/> and the
    /// entry is live. Use a layout that this map has never had for an unset
    /// index.</summary>
    public bool TryGetDataAt(int index, int layout, out JsValue value)
    {
        if (layout == Layout)
        {
            ref var entry = ref _entries[index];
            if ((entry.Flags & (Live | PropertyDescriptor.AccessorFlag)) == Live)
            {
                value = entry.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Makes every index taken before this call stop matching.</summary>
    public void InvalidateIndices() => Layout++;

    /// <summary>The keys in creation order, as a new array.</summary>
    public string[] KeysInCreationOrder()
    {
        var keys = new string[_indices.Count];
        var n = 0;
        for (var i = 0; i < _used; i++)
        {
            if (_entries[i].Key is { } key)
            {
                keys[n++] = key;
            }
        }

        return keys;
    }

    private void Compact()
    {
        var entries = new Entry[Math.Max(_indices.Count * 2, 4)];
        var n = 0;
        for (var i = 0; i < _used; i++)
        {
            if (_entries[i].Key is { } key)
            {
                entries[n] = _entries[i];
                _indices[key] = n;
                n++;
            }
        }

        _entries = entries;
        _used = n;
        _deleted = 0;
        Layout++;
    }
}
