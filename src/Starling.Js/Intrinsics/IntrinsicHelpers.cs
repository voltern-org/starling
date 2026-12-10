using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// Shared helpers used by intrinsic install paths. Built-in methods created
/// here inherit from <c>realm.FunctionPrototype</c>, so they expose
/// <c>call</c>, <c>apply</c>, and <c>bind</c>.
/// </summary>
internal static class IntrinsicHelpers
{
    /// <summary>
    /// Install a writable + non-enumerable + configurable method on a
    /// prototype/namespace object (the §17 default attributes for built-in
    /// functions). The function inherits from <c>realm.FunctionPrototype</c>
    /// and has its <c>name</c> + <c>length</c> own properties stamped by the
    /// realm-aware <see cref="JsNativeFunction"/> ctor.
    /// </summary>
    public static JsNativeFunction DefineMethod(
        JsRealm realm,
        JsObject target,
        string name,
        int length,
        Func<JsValue, JsValue[], JsValue> body,
        bool isConstructor = false)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(target);
        var fn = new JsNativeFunction(realm, name, length, body, isConstructor);
        target.DefineOwnProperty(name, PropertyDescriptor.BuiltinMethod(JsValue.Object(fn)));
        return fn;
    }

    /// <summary>One string-keyed data property to bulk-install on a prototype:
    /// either a builtin method created from <paramref name="Body"/>, or — when
    /// <paramref name="Body"/> is null — a pre-built value (e.g. the
    /// <c>constructor</c> back-reference, or <c>Function.prototype.length</c>)
    /// carried in <paramref name="Value"/>. <paramref name="Flags"/> are the
    /// data-property attributes (default builtin = W=true/E=false/C=true,
    /// <see cref="PropertyDescriptor.BuiltinMethod"/>); pass an explicit value for
    /// non-default data properties (e.g. a non-writable <c>length</c>/<c>name</c>).
    /// Order in the caller's array is creation order.</summary>
    internal readonly record struct BulkMember(
        string Name,
        int Length,
        Func<JsValue, JsValue[], JsValue>? Body,
        JsValue Value = default,
        byte Flags = Shape.Writable | Shape.Configurable);

    /// <summary>Bulk-install an ordered set of string-keyed builtin data
    /// properties (methods + optional <c>constructor</c>) on a freshly-created
    /// prototype by adopting ONE precomputed terminal <see cref="Shape"/> plus a
    /// filled slot array, instead of N sequential <c>DefineOwnProperty</c> calls.
    ///
    /// <para>The terminal shape is built once via <see cref="Shape.Transition"/>
    /// using each member's builtin attributes (W=true/E=false/C=true,
    /// <see cref="PropertyDescriptor.BuiltinMethod"/>), so its identity is exactly
    /// what the incremental path would have produced — inline caches and
    /// dictionary migration see no difference, and <c>getOwnPropertyNames(proto)</c>
    /// order is unchanged. The result is byte-identical to installing each member
    /// with <see cref="DefineMethod"/> / a builtin-method <c>DefineOwnProperty</c>.</para>
    ///
    /// <para>HAZARDS the caller must respect: (1) every member must be a
    /// string-keyed DATA property with builtin attributes — symbol-keyed members
    /// (e.g. <c>@@iterator</c>) can never enter a shape and must be installed via
    /// the dictionary path AFTER this call; (2) <paramref name="target"/> must
    /// still be in its initial fast state (root shape, no own properties); (3) any
    /// accessor or non-builtin-attribute property forces the incremental path.</para>
    /// </summary>
    internal static void BulkInstallBuiltins(JsRealm realm, JsObject target, System.ReadOnlySpan<BulkMember> members)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(target);

        var shape = target is JsArray ? Shape.ArrayRoot : Shape.Root;
        var slots = new JsValue[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            var m = members[i];
            JsValue value;
            if (m.Body is not null)
            {
                var fn = new JsNativeFunction(realm, m.Name, m.Length, m.Body, isConstructor: false);
                value = JsValue.Object(fn);
            }
            else
            {
                value = m.Value;
            }
            slots[i] = value;
            shape = shape.Transition(m.Name, m.Flags);
        }
        target.AdoptShape(shape, slots);
    }

    /// <summary>Install a constant data property (non-writable, non-enumerable, non-configurable).</summary>
    public static void DefineConstant(JsObject target, string name, JsValue value)
    {
        target.DefineOwnProperty(name,
            PropertyDescriptor.Data(value, writable: false, enumerable: false, configurable: false));
    }

    // ====================================================================
    //  Subclassing support — new.target threading for native constructors
    // ====================================================================
    //
    // A native constructor body is `Func<JsValue thisV, JsValue[] args>`. The
    // VM's calling convention puts new.target in the `thisV` slot when the
    // builtin is invoked through [[Construct]]: `AbstractOperations.Construct`
    // calls `nat.Body(JsValue.Object(newTarget), args)`. So:
    //   * `new X()`            → thisV is the ctor object X (its own new.target).
    //   * derived `super(...)` → thisV is the DERIVED class constructor.
    //   * plain `X()` call     → thisV is undefined / the receiver (NOT a ctor).
    // A plain call can also pass a constructor as the receiver
    // (`Symbol.call(Object)`), so the dispatch records which one happened; the
    // new.target is the object whose `.prototype` OrdinaryCreateFromConstructor
    // uses for the instance's [[Prototype]].

    /// <summary>True iff a native constructor body was reached as a
    /// [[Construct]] (`new`/derived `super()`) rather than a plain call.</summary>
    public static bool IsConstructInvocation(JsValue thisV)
        => AbstractOperations.IsNativeConstruct(thisV);

    /// <summary>§10.1.13 OrdinaryCreateFromConstructor prototype resolution for a
    /// native constructor. Given the new.target carried in <paramref name="thisV"/>
    /// (see notes above), returns <c>newTarget.prototype</c> when it is an object,
    /// otherwise <paramref name="defaultProto"/>. When not a construct invocation
    /// (plain call) the default is returned. This is what lets
    /// `class X extends Builtin {}` produce instances whose [[Prototype]] is
    /// <c>X.prototype</c> while still carrying the builtin's internal slots.</summary>
    public static JsObject NewTargetPrototype(JsRealm realm, JsValue thisV, JsObject defaultProto)
        => NewTargetPrototype(realm, thisV, defaultProto, intrinsicSelector: null);

    /// <summary>§10.1.13 GetPrototypeFromConstructor: when new.target's
    /// `prototype` is not an object, the intrinsic default comes from
    /// new.target's FUNCTION REALM (§7.3.25), selected by
    /// <paramref name="intrinsicSelector"/>; <paramref name="defaultProto"/>
    /// covers the callers that haven't opted in and function objects whose
    /// realm is unknown.</summary>
    public static JsObject NewTargetPrototype(JsRealm realm, JsValue thisV, JsObject defaultProto,
        Func<JsRealm, JsObject>? intrinsicSelector)
    {
        var vm = realm.ActiveVm;
        if (AbstractOperations.IsNativeConstruct(thisV))
        {
            var proto = AbstractOperations.Get(vm, thisV.AsObject, "prototype");
            if (proto.IsObject)
            {
                return proto.AsObject;
            }

            // GetFunctionRealm runs even without a selector: a revoked proxy
            // new.target must throw.
            if (FunctionRealm(thisV.AsObject, realm) is { } fnRealm && intrinsicSelector is not null)
            {
                return intrinsicSelector(fnRealm);
            }
        }
        return defaultProto;
    }

    /// <summary>§7.3.24 GetFunctionRealm. A revoked proxy throws a TypeError of
    /// <paramref name="currentRealm"/>, the realm of the running built-in.</summary>
    internal static JsRealm? FunctionRealm(JsObject fn, JsRealm currentRealm)
    {
        while (true)
        {
            switch (fn)
            {
                case JsFunction f:
                    return f.Realm;
                case JsNativeFunction n:
                    return n.Realm;
                case JsBoundFunction bf:
                    fn = bf.Target;
                    continue;
                case JsProxy proxy:
                    fn = proxy.LiveTarget("GetFunctionRealm", currentRealm);
                    continue;
                default:
                    return null;
            }
        }
    }
}
