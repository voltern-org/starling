using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>§26.2 The FinalizationRegistry constructor + prototype.</summary>
public static class FinalizationRegistryCtor
{
    public static void Install(JsRealm realm, JsRuntime? runtime = null)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.FinalizationRegistryPrototype;

        var ctor = new JsNativeFunction(realm, "FinalizationRegistry", length: 1,
            (newTarget, args) =>
            {
                if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
                {
                    throw new JsThrow(realm.NewTypeError("Constructor FinalizationRegistry requires 'new'"));
                }

                var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto, r => r.FinalizationRegistryPrototype);
                return JsValue.Object(Construct(realm, runtime, instProto, args));
            },
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));

        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("FinalizationRegistry"), writable: false, enumerable: false, configurable: true));

        // §26.2.3.2 register(target, heldValue, unregisterToken?)
        IntrinsicHelpers.DefineMethod(realm, proto, "register", 2, (thisV, args) =>
        {
            var fr = ThisRegistry(realm, thisV);
            var targetV = args.Length > 0 ? args[0] : JsValue.Undefined;
            var target = WeakKey.Require(realm, targetV, "FinalizationRegistry.register: target");
            var held = args.Length > 1 ? args[1] : JsValue.Undefined;
            // Spec: heldValue must not be the same as target.
            if (AbstractOperations.SameValue(targetV, held))
            {
                throw new JsThrow(realm.NewTypeError("FinalizationRegistry.register: heldValue must not be the target"));
            }

            var t = args.Length > 2 ? args[2] : JsValue.Undefined;
            WeakKey? token = WeakKey.TryCreate(realm, t, out var tokenKey) ? tokenKey : null;
            if (token is null && !t.IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("FinalizationRegistry.register: unregisterToken must be an object, a non-registered symbol or undefined"));
            }

            fr.Register(target, held, token);
            return JsValue.Undefined;
        });

        // §26.2.3.3 unregister(unregisterToken)
        IntrinsicHelpers.DefineMethod(realm, proto, "unregister", 1, (thisV, args) =>
        {
            var fr = ThisRegistry(realm, thisV);
            var token = WeakKey.Require(realm, args.Length > 0 ? args[0] : JsValue.Undefined, "FinalizationRegistry.unregister: token");
            return JsValue.Boolean(fr.Unregister(token));
        });

        realm.FinalizationRegistryConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("FinalizationRegistry",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static JsFinalizationRegistry Construct(JsRealm realm, JsRuntime? runtime, JsObject instProto, JsValue[] args)
    {
        // §26.2.1.1: cleanupCallback must be callable.
        if (args.Length == 0 || !AbstractOperations.IsCallable(args[0]))
        {
            throw new JsThrow(realm.NewTypeError("FinalizationRegistry: cleanupCallback must be callable"));
        }

        var fr = new JsFinalizationRegistry(realm, args[0]);
        if (!ReferenceEquals(instProto, realm.FinalizationRegistryPrototype))
        {
            fr.SetPrototypeOf(instProto);
        }

        fr.JsRuntimeHandle = runtime;
        realm.FinalizationRegistries.Add(new WeakReference<JsFinalizationRegistry>(fr));
        return fr;
    }

    private static JsFinalizationRegistry ThisRegistry(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is JsFinalizationRegistry fr)
        {
            return fr;
        }

        throw new JsThrow(realm.NewTypeError("FinalizationRegistry.prototype method called on incompatible receiver"));
    }
}
