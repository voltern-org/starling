using System.Diagnostics;

namespace Starling.Js.Runtime;

/// <summary>
/// §24.3 WeakMap Objects — map keyed by <see cref="WeakKey"/> values. Each
/// key stores its own entries (<see cref="WeakMapEntries"/>), so an entry does
/// not keep its key alive and a dead key takes its values with it. Not
/// iterable; no <c>size</c>.
/// </summary>
public sealed class JsWeakMap : JsObject
{
    public JsWeakMap(JsRealm realm) : base(realm.WeakMapPrototype) { }

    // Well-known symbols are one object for every runtime in the process, so
    // agents on other threads can use the same symbol key at once. A symbol key
    // locks itself; an object key belongs to one agent and needs no lock.
    public bool Has(WeakKey key)
    {
        if (key.Target is JsSymbol symbol)
        {
            lock (symbol)
            {
                return HasCore(key);
            }
        }

        return HasCore(key);
    }

    public bool TryGetValue(WeakKey key, out JsValue value)
    {
        if (key.Target is JsSymbol symbol)
        {
            lock (symbol)
            {
                return TryGetValueCore(key, out value);
            }
        }

        return TryGetValueCore(key, out value);
    }

    public void Set(WeakKey key, JsValue value)
    {
        if (key.Target is JsSymbol symbol)
        {
            lock (symbol)
            {
                SetCore(key, value);
            }

            return;
        }

        SetCore(key, value);
    }

    public bool Delete(WeakKey key)
    {
        if (key.Target is JsSymbol symbol)
        {
            lock (symbol)
            {
                return DeleteCore(key);
            }
        }

        return DeleteCore(key);
    }

    private bool HasCore(WeakKey key) => EntriesOf(key) is { } entries && entries.TryGetValue(this, out _);

    private bool TryGetValueCore(WeakKey key, out JsValue value)
    {
        if (EntriesOf(key) is { } entries)
        {
            return entries.TryGetValue(this, out value);
        }

        value = JsValue.Undefined;
        return false;
    }

    private void SetCore(WeakKey key, JsValue value)
    {
        ref var entries = ref EntriesForWrite(key);
        entries ??= new WeakMapEntries();
        entries.Set(this, value);
    }

    private bool DeleteCore(WeakKey key) => EntriesOf(key) is { } entries && entries.Remove(this);

    private static WeakMapEntries? EntriesOf(WeakKey key) => key.Target switch
    {
        JsObject obj => obj.WeakMapEntries,
        JsSymbol symbol => symbol.WeakMapEntries,
        _ => throw new UnreachableException(),
    };

    private static ref WeakMapEntries? EntriesForWrite(WeakKey key)
    {
        switch (key.Target)
        {
            case JsObject obj:
                return ref obj.WeakMapEntriesForWrite;
            case JsSymbol symbol:
                return ref symbol.WeakMapEntries;
            default:
                throw new UnreachableException();
        }
    }
}
