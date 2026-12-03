using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

/// <summary>
/// §24.3 WeakMap Objects — map keyed by <see cref="WeakKey"/> values, with weak references so entries
/// don't keep their keys alive. Backed by .NET's
/// <see cref="ConditionalWeakTable{TKey,TValue}"/>, which gives us
/// GC-correctness for free (entries are reclaimed when the key has no other
/// strong references). Not iterable; no <c>size</c>.
/// </summary>
public sealed class JsWeakMap : JsObject
{
    private readonly ConditionalWeakTable<object, BoxedValue> _table = new();

    public JsWeakMap(JsRealm realm) : base(realm.WeakMapPrototype) { }

    public bool Has(WeakKey key) => _table.TryGetValue(key.Target, out _);

    public bool TryGetValue(WeakKey key, out JsValue value)
    {
        if (_table.TryGetValue(key.Target, out var box))
        {
            value = box.Value;
            return true;
        }

        value = JsValue.Undefined;
        return false;
    }

    public void Set(WeakKey key, JsValue value)
    {
        // ConditionalWeakTable.Add throws on duplicate keys, so an existing
        // entry is updated in place.
        if (_table.TryGetValue(key.Target, out var existing))
        {
            existing.Value = value;
            return;
        }

        _table.Add(key.Target, new BoxedValue(value));
    }

    public bool Delete(WeakKey key) => _table.Remove(key.Target);

    /// <summary>Box so the ConditionalWeakTable's value slot is a single
    /// reference we can mutate in place when a key gets re-set.</summary>
    private sealed class BoxedValue
    {
        public JsValue Value;
        public BoxedValue(JsValue value) { Value = value; }
    }
}
