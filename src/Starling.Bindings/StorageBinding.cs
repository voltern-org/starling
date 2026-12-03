using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static class StorageBinding
{
    /// <summary>Install <c>localStorage</c> and <c>sessionStorage</c> on the
    /// realm. Idempotent.</summary>
    public static void Install(JsRuntime runtime, StorageArea localStore, StorageArea sessionStore)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var realm = runtime.Realm;
        if (realm.GlobalObject.HasOwn("localStorage"))
        {
            return;
        }

        var storageProto = BuildStorageProto(realm);

        var local = new JsStorage(storageProto, localStore);
        var session = new JsStorage(storageProto, sessionStore);

        realm.GlobalObject.DefineOwnProperty("localStorage",
            PropertyDescriptor.Data(JsValue.Object(local), writable: true, enumerable: true, configurable: true));
        realm.GlobalObject.DefineOwnProperty("sessionStorage",
            PropertyDescriptor.Data(JsValue.Object(session), writable: true, enumerable: true, configurable: true));
    }

    internal static bool IsInterfaceName(string name) => name is
        "length" or "key" or "getItem" or "setItem" or "removeItem" or "clear" or "constructor";

    private static JsObject BuildStorageProto(JsRealm realm)
    {
        var proto = new JsObject(realm.ObjectPrototype);

        EventTargetBinding.DefineAccessor(realm, proto, "length",
            (thisV, _) => thisV.IsObject && thisV.AsObject is JsStorage s ? JsValue.Number(s.Store.Count) : JsValue.Number(0));

        EventTargetBinding.DefineMethod(realm, proto, "key", (thisV, args) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsStorage s && args.Length > 0)
            {
                var idx = (int)JsValue.ToNumber(args[0]);
                var key = s.Store.KeyAt(idx);
                return key is null ? JsValue.Null : JsValue.String(key);
            }
            return JsValue.Null;
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, proto, "getItem", (thisV, args) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsStorage s && args.Length > 0)
            {
                var k = JsValue.ToStringValue(args[0]);
                return s.Store.TryGet(k, out var v) ? JsValue.String(v) : JsValue.Null;
            }
            return JsValue.Null;
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, proto, "setItem", (thisV, args) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsStorage s && args.Length >= 1)
            {
                var k = JsValue.ToStringValue(args[0]);
                var v = args.Length >= 2 ? JsValue.ToStringValue(args[1]) : "undefined";
                s.Store.Set(k, v);
            }
            return JsValue.Undefined;
        }, length: 2);

        EventTargetBinding.DefineMethod(realm, proto, "removeItem", (thisV, args) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsStorage s && args.Length > 0)
            {
                var k = JsValue.ToStringValue(args[0]);
                s.Store.Remove(k);
            }
            return JsValue.Undefined;
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, proto, "clear", (thisV, _) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsStorage s)
            {
                s.Store.Clear();
            }

            return JsValue.Undefined;
        }, length: 0);

        return proto;
    }

}

/// <summary>JS-side <c>Storage</c> exotic object. String property access is
/// routed through the underlying <see cref="StorageArea"/> except for the
/// reserved interface names (<c>length</c>, <c>getItem</c>, …) which fall
/// through to the prototype.</summary>
internal sealed class JsStorage : JsObject
{
    public StorageArea Store { get; }

    public JsStorage(JsObject proto, StorageArea store) : base(proto)
    {
        Store = store;
    }

    public override JsValue Get(string name)
    {
        if (StorageBinding.IsInterfaceName(name))
        {
            return base.Get(name);
        }

        return Store.TryGet(name, out var v) ? JsValue.String(v) : base.Get(name);
    }

    public override void Set(string name, JsValue value)
    {
        if (StorageBinding.IsInterfaceName(name))
        {
            base.Set(name, value);
            return;
        }
        Store.Set(name, JsValue.ToStringValue(value));
    }

    // AbstractOperations.Set falls through to DefineOwnProperty when no own
    // property exists yet, so first-write bracket access lands here. Route
    // data writes to the named-setter store; accessor descriptors and
    // interface names go to the prototype/own slot path.
    public override bool DefineOwnProperty(string name, PropertyDescriptor desc)
    {
        if (StorageBinding.IsInterfaceName(name) || desc.IsAccessor)
        {
            return base.DefineOwnProperty(name, desc);
        }

        Store.Set(name, JsValue.ToStringValue(desc.Value));
        return true;
    }

    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        if (!StorageBinding.IsInterfaceName(name) && Store.TryGet(name, out var v))
        {
            return PropertyDescriptor.Data(JsValue.String(v), writable: true, enumerable: true, configurable: true);
        }

        return base.GetOwnPropertyDescriptor(name);
    }

    public override bool Has(string name)
    {
        if (Store.TryGet(name, out _))
        {
            return true;
        }

        return base.Has(name);
    }

    public override bool HasOwn(string name)
    {
        if (Store.TryGet(name, out _))
        {
            return true;
        }

        return base.HasOwn(name);
    }

    public override bool Delete(string name)
    {
        if (Store.Remove(name))
        {
            return true;
        }

        return base.Delete(name);
    }

    public override IEnumerable<string> EnumerableKeys() => Store.Keys;

    public override IEnumerable<string> Keys => Store.Keys.Concat(base.Keys);
}
