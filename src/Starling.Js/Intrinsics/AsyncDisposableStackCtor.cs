// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>Explicit resource management: AsyncDisposableStack and
/// <c>%AsyncIteratorPrototype%[@@asyncDispose]</c>.</summary>
internal static class AsyncDisposableStackCtor
{
    public static void Install(JsRealm realm)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        realm.AsyncDisposableStackPrototype = proto;

        var ctor = new JsNativeFunction(realm, "AsyncDisposableStack", 0, (newTarget, _) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor AsyncDisposableStack requires 'new'"));
            }

            var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto,
                static r => r.AsyncDisposableStackPrototype!);
            return JsValue.Object(new JsDisposableStack(instProto, DisposeHint.Async));
        }, isConstructor: true);
        DisposableStackCtor.WireConstructor(ctor, proto);

        IntrinsicHelpers.DefineMethod(realm, proto, "adopt", 2, (thisV, args) =>
        {
            var stack = DisposableStackCtor.ThisStack(realm, thisV, DisposeHint.Async, "adopt");
            var value = DisposableStackCtor.Arg(args, 0);
            stack.Capability.AddCallback(
                DisposableStackCtor.AdoptCallback(realm, value, DisposableStackCtor.Arg(args, 1)), DisposeHint.Async);
            return value;
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "defer", 1, (thisV, args) =>
        {
            var stack = DisposableStackCtor.ThisStack(realm, thisV, DisposeHint.Async, "defer");
            stack.Capability.AddCallback(
                DisposableStackCtor.RequireCallable(realm, DisposableStackCtor.Arg(args, 0)), DisposeHint.Async);
            return JsValue.Undefined;
        });
        var disposeAsync = IntrinsicHelpers.DefineMethod(realm, proto, "disposeAsync", 0,
            (thisV, _) => JsValue.Object(DisposeAsync(realm, thisV)));
        DisposableStackCtor.DefineDisposedGetter(realm, proto, DisposeHint.Async);
        IntrinsicHelpers.DefineMethod(realm, proto, "move", 0, (thisV, _) =>
        {
            var stack = DisposableStackCtor.ThisStack(realm, thisV, DisposeHint.Async, "move");
            var moved = new JsDisposableStack(realm.AsyncDisposableStackPrototype, DisposeHint.Async)
            {
                Capability = stack.Capability.Move(),
            };
            stack.Disposed = true;
            return JsValue.Object(moved);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "use", 1, (thisV, args) =>
        {
            var stack = DisposableStackCtor.ThisStack(realm, thisV, DisposeHint.Async, "use");
            var value = DisposableStackCtor.Arg(args, 0);
            stack.Capability.AddResource(realm, value, DisposeHint.Async);
            return value;
        });
        proto.DefineOwnProperty(SymbolCtor.AsyncDispose, PropertyDescriptor.BuiltinMethod(JsValue.Object(disposeAsync)));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("AsyncDisposableStack"), writable: false, enumerable: false, configurable: true));

        realm.GlobalObject.DefineOwnProperty("AsyncDisposableStack",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        InstallAsyncIteratorDispose(realm);
    }

    /// <summary>AsyncDisposableStack.prototype.disposeAsync: errors reject the
    /// returned promise instead of throwing.</summary>
    private static JsPromise DisposeAsync(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsDisposableStack { Hint: DisposeHint.Async } stack)
        {
            return Rejected(realm, realm.NewTypeError("AsyncDisposableStack.prototype.disposeAsync called on incompatible receiver"));
        }

        if (stack.Disposed)
        {
            var done = new JsPromise(realm.PromisePrototype);
            PromiseCtor.Resolve(realm, done, JsValue.Undefined);
            return done;
        }

        stack.Disposed = true;
        return stack.Capability.DisposeAsync(realm, error: null);
    }

    /// <summary>%AsyncIteratorPrototype%[@@asyncDispose]: awaits <c>this.return(undefined)</c>
    /// when present and fulfils with undefined.</summary>
    private static void InstallAsyncIteratorDispose(JsRealm realm)
    {
        var fn = new JsNativeFunction(realm, "[Symbol.asyncDispose]", 0, (thisV, _) =>
        {
            var promise = new JsPromise(realm.PromisePrototype);
            JsValue result;
            try
            {
                var vm = realm.ActiveVm;
                var ret = AbstractOperations.Get(vm, AbstractOperations.ToObject(realm, thisV), "return", receiver: thisV);
                if (ret.IsNullish)
                {
                    PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
                    return JsValue.Object(promise);
                }

                result = AbstractOperations.Call(vm, DisposableStackCtor.RequireCallable(realm, ret), thisV, [JsValue.Undefined]);
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(realm, promise, ex.Value);
                return JsValue.Object(promise);
            }

            NativeAwait.Await(realm, result,
                _ => PromiseCtor.Resolve(realm, promise, JsValue.Undefined),
                e => PromiseCtor.Reject(realm, promise, e));
            return JsValue.Object(promise);
        }, isConstructor: false);
        realm.AsyncIteratorPrototype.DefineOwnProperty(SymbolCtor.AsyncDispose,
            PropertyDescriptor.BuiltinMethod(JsValue.Object(fn)));
    }

    private static JsPromise Rejected(JsRealm realm, JsValue reason)
    {
        var p = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Reject(realm, p, reason);
        return p;
    }
}
