using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

/// <summary>
/// §24.4 WeakSet Objects — object-only set with weak membership. Same
/// rationale as <see cref="JsWeakMap"/>: ConditionalWeakTable handles GC
/// eligibility, and a sentinel value populates the unused value slot.
/// </summary>
public sealed class JsWeakSet : JsObject
{
    private static readonly object Sentinel = new();

    private readonly ConditionalWeakTable<object, object> _table = new();

    public JsWeakSet(JsRealm realm) : base(realm.WeakSetPrototype) { }

    public bool Has(WeakKey value) => _table.TryGetValue(value.Target, out _);

    public void Add(WeakKey value)
    {
        if (_table.TryGetValue(value.Target, out _))
        {
            return;
        }

        _table.Add(value.Target, Sentinel);
    }

    public bool Delete(WeakKey value) => _table.Remove(value.Target);
}
