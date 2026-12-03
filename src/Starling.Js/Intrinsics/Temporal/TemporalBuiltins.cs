// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Defines Temporal constructors, methods and getters with the
/// built-in function shape: <c>name</c>, <c>length</c>, not a constructor,
/// extensible, inheriting from <c>Function.prototype</c>.</summary>
internal static class TemporalBuiltins
{
    /// <summary>Creates a Temporal constructor and its prototype and defines
    /// it on <paramref name="ns"/> as <c>Temporal.<paramref name="name"/></c>.
    /// The body runs only for a [[Construct]] call and receives new.target;
    /// a plain call throws TypeError first.</summary>
    public static JsNativeFunction DefineConstructor(JsRealm realm, JsObject ns, string name, int length,
        Func<JsValue, JsValue[], JsValue> construct, out JsObject prototype)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, name, length, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError($"Constructor Temporal.{name} requires 'new'"));
            }

            return construct(newTarget, args);
        }, isConstructor: true);
        ctor.SetPrototypeOf(realm.FunctionPrototype);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Temporal." + name), writable: false, enumerable: false, configurable: true));
        ns.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        prototype = proto;
        return ctor;
    }

    /// <summary>Defines a writable, non-enumerable, configurable method.</summary>
    public static JsNativeFunction DefineMethod(JsRealm realm, JsObject target, string name, int length,
        Func<JsValue, JsValue[], JsValue> body)
        => IntrinsicHelpers.DefineMethod(realm, target, name, length, body);

    /// <summary>Defines a configurable, non-enumerable accessor with a getter
    /// named <c>get <paramref name="name"/></c> and no setter.</summary>
    public static void DefineGetter(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> getter)
    {
        var fn = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) => getter(thisV));
        target.DefineOwnProperty(name, PropertyDescriptor.Accessor(fn, null));
    }

    /// <summary>The receiver as <typeparamref name="T"/>, or TypeError
    /// (spec RequireInternalSlot).</summary>
    public static T Require<T>(JsRealm realm, JsValue thisV, string method)
        where T : JsObject
        => thisV.IsObject && thisV.AsObject is T t
            ? t
            : throw new JsThrow(realm.NewTypeError($"{method} called on incompatible receiver"));

    public static JsValue Arg(JsValue[] args, int index) => index < args.Length ? args[index] : JsValue.Undefined;

    public static JsThrow RangeError(JsRealm realm, string message) => new(realm.NewRangeError(message));

    public static JsThrow TypeError(JsRealm realm, string message) => new(realm.NewTypeError(message));

    /// <summary>TypeError for a member whose lane has not built it yet.</summary>
    public static JsThrow NotImplemented(JsRealm realm, string member)
        => new(realm.NewTypeError(member + " is not implemented yet"));
}
