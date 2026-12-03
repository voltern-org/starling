// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// ECMA-262 §27.7.5.3 Await for native code. A native built-in cannot suspend,
/// so it passes the rest of its algorithm as continuations. The value goes
/// through PromiseResolve(%Promise%, value) and PerformPromiseThen with no
/// observable <c>then</c> lookup, so the job count matches a JS <c>await</c>.
/// </summary>
internal static class NativeAwait
{
    /// <summary>Runs <paramref name="onFulfilled"/> or <paramref name="onRejected"/>
    /// in a later job. An abrupt PromiseResolve (a throwing <c>constructor</c>
    /// getter) calls <paramref name="onRejected"/> at once, as the spec's
    /// <c>? Await</c> returns that throw completion synchronously. The
    /// continuations must not throw.</summary>
    internal static void Await(JsRealm realm, JsValue value, Action<JsValue> onFulfilled, Action<JsValue> onRejected)
    {
        JsPromise promise;
        try
        {
            promise = (JsPromise)PromiseCtor.PromiseResolve(realm, JsValue.Object(realm.PromiseConstructor!), value).AsObject;
        }
        catch (JsThrow ex)
        {
            onRejected(ex.Value);
            return;
        }

        var fulfilled = new JsNativeFunction(realm, "", 1, (_, args) =>
        {
            onFulfilled(args.Length > 0 ? args[0] : JsValue.Undefined);
            return JsValue.Undefined;
        }, isConstructor: false);
        var rejected = new JsNativeFunction(realm, "", 1, (_, args) =>
        {
            onRejected(args.Length > 0 ? args[0] : JsValue.Undefined);
            return JsValue.Undefined;
        }, isConstructor: false);
        PromiseCtor.PerformPromiseThen(realm, promise, JsValue.Object(fulfilled), JsValue.Object(rejected),
            PromiseCtor.NewPromiseCapability(realm));
    }
}
