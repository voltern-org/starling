// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>Explicit resource management: the SuppressedError constructor and prototype.</summary>
internal static class SuppressedErrorCtor
{
    public static void Install(JsRealm realm)
    {
        var proto = new JsObject(realm.ErrorPrototype);
        realm.SuppressedErrorPrototype = proto;
        var errorCtor = realm.ErrorPrototype.Get("constructor");

        var ctor = new JsNativeFunction(realm, "SuppressedError", 3, (newTarget, args) =>
        {
            // A plain call uses the active function as new.target, so the
            // default prototype applies.
            var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto,
                static r => r.SuppressedErrorPrototype!);
            var message = args.Length > 2 ? args[2] : JsValue.Undefined;
            var instance = new JsObject(instProto) { IsErrorExotic = true };
            if (!message.IsUndefined)
            {
                var text = AbstractOperations.ToStringJs(realm.ActiveVm, message);
                DefineHidden(instance, "message", JsValue.String(text));
            }

            DefineHidden(instance, "error", args.Length > 0 ? args[0] : JsValue.Undefined);
            DefineHidden(instance, "suppressed", args.Length > 1 ? args[1] : JsValue.Undefined);
            return JsValue.Object(instance);
        }, isConstructor: true);
        if (errorCtor.IsObject)
        {
            ctor.SetPrototypeOf(errorCtor.AsObject);
        }

        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        DefineHidden(proto, "constructor", JsValue.Object(ctor));
        DefineHidden(proto, "message", JsValue.String(""));
        DefineHidden(proto, "name", JsValue.String("SuppressedError"));

        realm.GlobalObject.DefineOwnProperty("SuppressedError",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>A SuppressedError from DisposeResources: <paramref name="error"/>
    /// was thrown while <paramref name="suppressed"/> was already pending.</summary>
    internal static JsValue Create(JsRealm realm, JsValue error, JsValue suppressed)
    {
        var instance = new JsObject(realm.SuppressedErrorPrototype) { IsErrorExotic = true };
        DefineHidden(instance, "error", error);
        DefineHidden(instance, "suppressed", suppressed);
        return JsValue.Object(instance);
    }

    private static void DefineHidden(JsObject target, string name, JsValue value)
        => target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: false, configurable: true));
}
