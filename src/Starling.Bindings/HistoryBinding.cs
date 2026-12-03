using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static class HistoryBinding
{
    /// <summary>Expose the host's entry list and return its same-document traversal operation.</summary>
    public static Func<int, bool> Install(JsRuntime runtime, SessionHistory history)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(history);
        var realm = runtime.Realm;
        var obj = new JsObject(realm.ObjectPrototype);
        SerializedValue? lastState = null;
        var deserialized = JsValue.Null;
        JsValue State()
        {
            if (lastState != history.State)
            {
                deserialized = StructuredClone.Deserialize(realm, history.State);
                lastState = history.State;
            }
            return deserialized;
        }

        bool Traverse(int delta)
        {
            if (!history.TryTraverseSameDocument(delta))
            {
                return false;
            }
            var target = EventTargetBinding.ResolveHost(JsValue.Object(realm.GlobalObject));
            target?.DispatchEvent(new PopStateEvent("popstate") { State = State() });
            return true;
        }

        EventTargetBinding.DefineAccessor(realm, obj, "length",
            (_, _) => JsValue.Number(history.Count));
        EventTargetBinding.DefineAccessor(realm, obj, "state",
            (_, _) => State());
        EventTargetBinding.DefineAccessor(realm, obj, "scrollRestoration",
            (_, _) => JsValue.String(history.ManualScrollRestoration ? "manual" : "auto"),
            (_, args) =>
            {
                var v = args.Length > 0 ? JsValue.ToStringValue(args[0]) : "";
                if (v == "auto" || v == "manual")
                {
                    history.ManualScrollRestoration = v == "manual";
                }

                return JsValue.Undefined;
            });

        EventTargetBinding.DefineMethod(realm, obj, "pushState",
            (_, args) => { Mutate(realm, history, args, replace: false); return JsValue.Undefined; },
            length: 2);
        EventTargetBinding.DefineMethod(realm, obj, "replaceState",
            (_, args) => { Mutate(realm, history, args, replace: true); return JsValue.Undefined; },
            length: 2);

        EventTargetBinding.DefineMethod(realm, obj, "back",
            (_, _) => { Traverse(-1); return JsValue.Undefined; },
            length: 0);
        EventTargetBinding.DefineMethod(realm, obj, "forward",
            (_, _) => { Traverse(1); return JsValue.Undefined; },
            length: 0);
        EventTargetBinding.DefineMethod(realm, obj, "go", (_, args) =>
        {
            var delta = 0;
            if (args.Length > 0 && !args[0].IsUndefined)
            {
                var n = JsValue.ToNumber(args[0]);
                if (!double.IsNaN(n) && !double.IsInfinity(n))
                {
                    delta = (int)n;
                }
            }
            // Per spec, go(0) reloads. v1 has no cross-document reload path,
            // so we no-op for delta == 0 and document the gap.
            if (delta != 0)
            {
                Traverse(delta);
            }

            return JsValue.Undefined;
        }, length: 0);

        realm.GlobalObject.DefineOwnProperty("history",
            PropertyDescriptor.Data(JsValue.Object(obj), writable: true, enumerable: true, configurable: true));
        return Traverse;
    }

    private static void Mutate(JsRealm realm, SessionHistory history, JsValue[] args, bool replace)
    {
        var state = args.Length > 0 ? args[0] : JsValue.Null;
        // args[1] is the unused "title" parameter — ignore per HTML §7.7.2.
        var urlArg = args.Length > 2 ? args[2] : JsValue.Undefined;
        var resolved = history.ResolveUrl(urlArg.IsNullish ? null : JsValue.ToStringValue(urlArg));
        if (!history.TryUpdateState(resolved, StructuredClone.Serialize(realm, state), replace))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "History cannot rewrite this URL.");
        }
    }
}
