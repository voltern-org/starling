// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>An object with a [[DisposableState]] slot (<see cref="DisposeHint.Sync"/>)
/// or an [[AsyncDisposableState]] slot (<see cref="DisposeHint.Async"/>).</summary>
internal sealed class JsDisposableStack(JsObject? prototype, DisposeHint hint) : JsObject(prototype)
{
    internal DisposeHint Hint { get; } = hint;
    internal bool Disposed { get; set; }
    internal DisposeCapability Capability { get; set; } = new();
}

/// <summary>Explicit resource management: DisposableStack and
/// <c>%IteratorPrototype%[@@dispose]</c>.</summary>
internal static class DisposableStackCtor
{
    public static void Install(JsRealm realm)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        realm.DisposableStackPrototype = proto;

        var ctor = new JsNativeFunction(realm, "DisposableStack", 0, (newTarget, _) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor DisposableStack requires 'new'"));
            }

            var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto,
                static r => r.DisposableStackPrototype!);
            return JsValue.Object(new JsDisposableStack(instProto, DisposeHint.Sync));
        }, isConstructor: true);
        WireConstructor(ctor, proto);

        IntrinsicHelpers.DefineMethod(realm, proto, "adopt", 2, (thisV, args) =>
        {
            var stack = ThisStack(realm, thisV, DisposeHint.Sync, "adopt");
            var value = Arg(args, 0);
            stack.Capability.AddCallback(AdoptCallback(realm, value, Arg(args, 1)), DisposeHint.Sync);
            return value;
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "defer", 1, (thisV, args) =>
        {
            var stack = ThisStack(realm, thisV, DisposeHint.Sync, "defer");
            stack.Capability.AddCallback(RequireCallable(realm, Arg(args, 0)), DisposeHint.Sync);
            return JsValue.Undefined;
        });
        var dispose = IntrinsicHelpers.DefineMethod(realm, proto, "dispose", 0, (thisV, _) =>
        {
            var stack = RequireStack(realm, thisV, DisposeHint.Sync, "dispose");
            if (stack.Disposed)
            {
                return JsValue.Undefined;
            }

            stack.Disposed = true;
            stack.Capability.DisposeSync(realm, error: null);
            return JsValue.Undefined;
        });
        DefineDisposedGetter(realm, proto, DisposeHint.Sync);
        IntrinsicHelpers.DefineMethod(realm, proto, "move", 0, (thisV, _) =>
        {
            var stack = ThisStack(realm, thisV, DisposeHint.Sync, "move");
            var moved = new JsDisposableStack(realm.DisposableStackPrototype, DisposeHint.Sync)
            {
                Capability = stack.Capability.Move(),
            };
            stack.Disposed = true;
            return JsValue.Object(moved);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "use", 1, (thisV, args) =>
        {
            var stack = ThisStack(realm, thisV, DisposeHint.Sync, "use");
            var value = Arg(args, 0);
            stack.Capability.AddResource(realm, value, DisposeHint.Sync);
            return value;
        });
        proto.DefineOwnProperty(SymbolCtor.Dispose, PropertyDescriptor.BuiltinMethod(JsValue.Object(dispose)));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("DisposableStack"), writable: false, enumerable: false, configurable: true));

        realm.GlobalObject.DefineOwnProperty("DisposableStack",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        InstallIteratorDispose(realm);
    }

    /// <summary>%IteratorPrototype%[@@dispose]: calls <c>this.return()</c> when present.</summary>
    private static void InstallIteratorDispose(JsRealm realm)
    {
        var fn = new JsNativeFunction(realm, "[Symbol.dispose]", 0, (thisV, _) =>
        {
            var vm = realm.ActiveVm;
            var ret = AbstractOperations.Get(vm, AbstractOperations.ToObject(realm, thisV), "return", receiver: thisV);
            if (!ret.IsNullish)
            {
                AbstractOperations.Call(vm, RequireCallable(realm, ret), thisV, []);
            }

            return JsValue.Undefined;
        }, isConstructor: false);
        realm.IteratorPrototype.DefineOwnProperty(SymbolCtor.Dispose, PropertyDescriptor.BuiltinMethod(JsValue.Object(fn)));
    }

    internal static void WireConstructor(JsNativeFunction ctor, JsObject proto)
    {
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    internal static void DefineDisposedGetter(JsRealm realm, JsObject proto, DisposeHint hint)
    {
        var getter = new JsNativeFunction(realm, "get disposed", 0,
            (thisV, _) => JsValue.Boolean(RequireStack(realm, thisV, hint, "disposed").Disposed),
            isConstructor: false);
        proto.DefineOwnProperty("disposed", PropertyDescriptor.Accessor(getter, null, enumerable: false, configurable: true));
    }

    /// <summary>The adopt closure: calls <paramref name="onDispose"/> with <paramref name="value"/>.</summary>
    internal static JsValue AdoptCallback(JsRealm realm, JsValue value, JsValue onDispose)
    {
        RequireCallable(realm, onDispose);
        return JsValue.Object(new JsNativeFunction(realm, "", 0,
            (_, _) => AbstractOperations.Call(realm.ActiveVm, onDispose, JsValue.Undefined, [value]),
            isConstructor: false));
    }

    internal static JsValue RequireCallable(JsRealm realm, JsValue fn)
        => AbstractOperations.IsCallable(fn) ? fn : throw new JsThrow(realm.NewTypeError("The dispose callback is not a function"));

    /// <summary>RequireInternalSlot, then a ReferenceError when the stack is disposed.</summary>
    internal static JsDisposableStack ThisStack(JsRealm realm, JsValue thisV, DisposeHint hint, string method)
    {
        var stack = RequireStack(realm, thisV, hint, method);
        return stack.Disposed
            ? throw new JsThrow(realm.NewReferenceError($"{TypeName(hint)}.prototype.{method} called on a disposed stack"))
            : stack;
    }

    internal static JsDisposableStack RequireStack(JsRealm realm, JsValue thisV, DisposeHint hint, string method)
        => thisV.IsObject && thisV.AsObject is JsDisposableStack s && s.Hint == hint
            ? s
            : throw new JsThrow(realm.NewTypeError($"{TypeName(hint)}.prototype.{method} called on incompatible receiver"));

    private static string TypeName(DisposeHint hint) => hint == DisposeHint.Async ? "AsyncDisposableStack" : "DisposableStack";

    internal static JsValue Arg(JsValue[] args, int i) => args.Length > i ? args[i] : JsValue.Undefined;
}
