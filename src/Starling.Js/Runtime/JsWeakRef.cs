namespace Starling.Js.Runtime;

/// <summary>
/// §26.1 WeakRef Objects — a weakly-held reference to a single object target.
/// Backed by .NET's <see cref="WeakReference{T}"/>, which gives us
/// GC-correctness for free (the target may be reclaimed when no other strong
/// references exist).
/// </summary>
/// <remarks>
/// The "kept alive" pin required by §26.1.3.2 (every successful
/// <c>deref()</c> must keep the target alive for the rest of the current
/// job) is approximated at the realm level: <see cref="JsRealm.KeptAlive"/>
/// is a strong set that <c>deref</c> adds the target to, and the runtime
/// clears at the bottom of every <see cref="JsRuntime.DrainMicrotasks"/>
/// call. Per-job clearing is a small spec deviation but unobservable in
/// practice — JS can't directly trigger a GC between two <c>deref</c> calls
/// inside the same job.
/// </remarks>
public sealed class JsWeakRef : JsObject
{
    private readonly WeakReference<JsObject>? _object;

    // A symbol target is held strongly. The spec allows an implementation to
    // keep any target alive, and the kept-alive set only holds objects.
    private readonly JsSymbol? _symbol;

    public JsWeakRef(JsRealm realm, WeakKey target) : base(realm.WeakRefPrototype)
    {
        if (target.Value.IsObject)
        {
            _object = new WeakReference<JsObject>(target.Value.AsObject);
        }
        else
        {
            _symbol = target.Value.AsSymbol;
        }
    }

    /// <summary>The target, or undefined once it is reclaimed.</summary>
    public JsValue Deref()
    {
        if (_symbol is not null)
        {
            return JsValue.Symbol(_symbol);
        }

        return _object!.TryGetTarget(out var obj) ? JsValue.Object(obj) : JsValue.Undefined;
    }
}
