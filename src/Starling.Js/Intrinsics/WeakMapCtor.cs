using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>§24.3 The WeakMap constructor + prototype. Keys must be objects
/// or symbols that are not registered with <c>Symbol.for</c>; no iteration /
/// no <c>size</c>.</summary>
public static class WeakMapCtor
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.WeakMapPrototype;

        var ctor = new JsNativeFunction(realm, "WeakMap", length: 0,
            (newTarget, args) =>
            {
                if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
                {
                    throw new JsThrow(realm.NewTypeError("Constructor WeakMap requires 'new'"));
                }

                var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto, r => r.WeakMapPrototype);
                return JsValue.Object(Construct(realm, instProto, args));
            },
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));

        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("WeakMap"), writable: false, enumerable: false, configurable: true));

        IntrinsicHelpers.DefineMethod(realm, proto, "get", 1, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            return WeakKey.TryCreate(realm, Arg(args, 0), out var key) && m.TryGetValue(key, out var value)
                ? value
                : JsValue.Undefined;
        });

        IntrinsicHelpers.DefineMethod(realm, proto, "set", 2, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            m.Set(WeakKey.Require(realm, Arg(args, 0), "WeakMap key"), Arg(args, 1));
            return thisV;
        });

        IntrinsicHelpers.DefineMethod(realm, proto, "has", 1, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            return JsValue.Boolean(WeakKey.TryCreate(realm, Arg(args, 0), out var key) && m.Has(key));
        });

        IntrinsicHelpers.DefineMethod(realm, proto, "delete", 1, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            return JsValue.Boolean(WeakKey.TryCreate(realm, Arg(args, 0), out var key) && m.Delete(key));
        });

        // Upsert proposal: WeakMap.prototype.getOrInsert(key, value).
        IntrinsicHelpers.DefineMethod(realm, proto, "getOrInsert", 2, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            var key = WeakKey.Require(realm, Arg(args, 0), "WeakMap key");
            if (m.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var value = Arg(args, 1);
            m.Set(key, value);
            return value;
        });

        // Upsert proposal: WeakMap.prototype.getOrInsertComputed(key, callbackfn).
        IntrinsicHelpers.DefineMethod(realm, proto, "getOrInsertComputed", 2, (thisV, args) =>
        {
            var m = ThisWeakMap(realm, thisV);
            var key = WeakKey.Require(realm, Arg(args, 0), "WeakMap key");
            var callback = Arg(args, 1);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("WeakMap.prototype.getOrInsertComputed: callback must be a function"));
            }

            if (m.TryGetValue(key, out var existing))
            {
                return existing;
            }

            // The callback may insert the key itself; the computed value wins.
            var value = AbstractOperations.Call(realm.ActiveVm, callback, JsValue.Undefined, new[] { key.Value });
            m.Set(key, value);
            return value;
        });

        realm.WeakMapConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("WeakMap",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static JsWeakMap Construct(JsRealm realm, JsObject instProto, JsValue[] args)
    {
        var m = new JsWeakMap(realm);
        if (!ReferenceEquals(instProto, realm.WeakMapPrototype))
        {
            m.SetPrototypeOf(instProto);
        }

        if (args.Length == 0 || args[0].IsNullish)
        {
            return m;
        }

        var adder = AbstractOperations.Get(realm.ActiveVm, m, "set");
        if (!AbstractOperations.IsCallable(adder))
        {
            throw new JsThrow(realm.NewTypeError("WeakMap constructor set method is not callable"));
        }

        var iterable = args[0];
        var record = AbstractOperations.GetIterator(realm, realm.ActiveVm, iterable);
        while (true)
        {
            var next = AbstractOperations.IteratorStep(realm, realm.ActiveVm, ref record);
            if (next is null)
            {
                break;
            }

            JsValue entry;
            try
            {
                entry = AbstractOperations.IteratorValue(realm.ActiveVm, next.Value);
            }
            catch
            {
                AbstractOperations.IteratorClose(realm.ActiveVm, record, isThrowing: true);
                throw;
            }
            if (!entry.IsObject)
            {
                AbstractOperations.IteratorClose(realm.ActiveVm, record, isThrowing: true);
                throw new JsThrow(realm.NewTypeError("WeakMap iterable entry is not an object"));
            }
            try
            {
                var key = AbstractOperations.Get(realm.ActiveVm, entry.AsObject, "0");
                var value = AbstractOperations.Get(realm.ActiveVm, entry.AsObject, "1");
                AbstractOperations.Call(realm.ActiveVm, adder, JsValue.Object(m), new[] { key, value });
            }
            catch
            {
                AbstractOperations.IteratorClose(realm.ActiveVm, record, isThrowing: true);
                throw;
            }
        }
        return m;
    }

    private static JsValue Arg(JsValue[] args, int index) => args.Length > index ? args[index] : JsValue.Undefined;

    private static JsWeakMap ThisWeakMap(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is JsWeakMap m)
        {
            return m;
        }

        throw new JsThrow(realm.NewTypeError("WeakMap.prototype method called on incompatible receiver"));
    }
}
