// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;

namespace Starling.Js.Hosting;

/// <summary>In-memory storage for the origins visited by one host.</summary>
public sealed class WebStorage
{
    private readonly ConcurrentDictionary<StorageKey, StorageArea> _areas = new();

    /// <summary>The storage area that every window with <paramref name="key"/> shares.</summary>
    public StorageArea ForKey(StorageKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _areas.GetOrAdd(key, static _ => new StorageArea());
    }
}

public sealed class StorageArea
{
    private readonly OrderedDictionary<string, string> _items = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _items.Count;
            }
        }
    }

    public bool TryGet(string key, out string value)
    {
        lock (_lock)
        {
            return _items.TryGetValue(key, out value!);
        }
    }

    public string? GetItem(string key) => TryGet(key, out var value) ? value : null;

    /// <summary>A copy of every item, in <c>key(n)</c> order.</summary>
    public KeyValuePair<string, string>[] Snapshot()
    {
        lock (_lock)
        {
            return [.. _items];
        }
    }

    public void Set(string key, string value)
    {
        lock (_lock)
        {
            _items[key] = value;
        }
    }

    public bool Remove(string key)
    {
        lock (_lock)
        {
            return _items.Remove(key);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
        }
    }

    public string? KeyAt(int index)
    {
        lock (_lock)
        {
            return (uint)index < (uint)_items.Count ? _items.GetAt(index).Key : null;
        }
    }

    private readonly List<WeakReference<WindowStorage>> _views = [];

    // HTML setItem() steps 2 to 4: the previous value, and whether storing
    // the value changed anything.
    internal (bool Changed, string? OldValue) Exchange(string key, string value)
    {
        lock (_lock)
        {
            var had = _items.TryGetValue(key, out var oldValue);
            if (had && string.Equals(oldValue, value, StringComparison.Ordinal))
            {
                return (false, oldValue);
            }

            _items[key] = value;
            return (true, had ? oldValue : null);
        }
    }

    // The removed value, or null when the key was missing.
    internal string? Take(string key)
    {
        lock (_lock)
        {
            return _items.Remove(key, out var oldValue) ? oldValue : null;
        }
    }

    // False when the area was already empty.
    internal bool ClearAll()
    {
        lock (_lock)
        {
            if (_items.Count == 0)
            {
                return false;
            }

            _items.Clear();
            return true;
        }
    }

    internal void Subscribe(WindowStorage view)
    {
        lock (_lock)
        {
            _views.RemoveAll(static reference => !reference.TryGetTarget(out _));
            _views.Add(new WeakReference<WindowStorage>(view));
        }
    }

    // HTML §12.2.1 "broadcast": every other view of this area hears the change.
    internal void Broadcast(WindowStorage source, StorageChange change)
    {
        List<WindowStorage> targets = [];
        lock (_lock)
        {
            foreach (var reference in _views)
            {
                if (reference.TryGetTarget(out var view) && !ReferenceEquals(view, source))
                {
                    targets.Add(view);
                }
            }
        }

        foreach (var target in targets)
        {
            target.Notify(change);
        }
    }

    public string[] Keys
    {
        get
        {
            lock (_lock)
            {
                return _items.Keys.ToArray();
            }
        }
    }
}
