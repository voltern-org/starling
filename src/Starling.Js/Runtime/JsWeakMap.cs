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

    public bool Has(WeakKey key) => EntriesOf(key) is { } entries && entries.TryGetValue(this, out _);

    public bool TryGetValue(WeakKey key, out JsValue value)
    {
        if (EntriesOf(key) is { } entries)
        {
            return entries.TryGetValue(this, out value);
        }

        value = JsValue.Undefined;
        return false;
    }

    public void Set(WeakKey key, JsValue value)
    {
        ref var entries = ref EntriesOf(key);
        entries ??= new WeakMapEntries();
        entries.Set(this, value);
    }

    public bool Delete(WeakKey key) => EntriesOf(key) is { } entries && entries.Remove(this);

    private static ref WeakMapEntries? EntriesOf(WeakKey key)
    {
        switch (key.Target)
        {
            case JsObject obj:
                return ref obj.WeakMapEntries;
            case JsSymbol symbol:
                return ref symbol.WeakMapEntries;
            default:
                throw new UnreachableException();
        }
    }
}
