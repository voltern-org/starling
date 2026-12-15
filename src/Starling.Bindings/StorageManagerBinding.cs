// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class StorageManagerBindings
{
    // Storage §4.3 persisted().
    private static partial JsValue StorageManagerPersisted(JsRealm realm, StorageManager self, JsObject wrapper) =>
        Settle(realm, self, () => self.Persisted);

    // Storage §4.3 persist().
    private static partial JsValue StorageManagerPersist(JsRealm realm, StorageManager self, JsObject wrapper) =>
        Settle(realm, self, self.Persist);

    // Storage §4.3 estimate(). Usage counts the Cache API only; the quota is the one the caches enforce.
    private static partial JsValue StorageManagerEstimate(JsRealm realm, StorageManager self, JsObject wrapper)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        if (self.Shelf is not { } shelf)
        {
            PromiseCtor.Reject(realm, promise, realm.NewTypeError("An opaque origin has no storage shelf."));
            return JsValue.Object(promise);
        }

        var estimate = new JsObject(realm.ObjectPrototype);
        estimate.Set("quota", JsValue.Number(shelf.Caches.QuotaBytes));
        estimate.Set("usage", JsValue.Number(shelf.Caches.UsageBytes()));
        PromiseCtor.Resolve(realm, promise, JsValue.Object(estimate));
        return JsValue.Object(promise);
    }

    private static JsValue Settle(JsRealm realm, StorageManager self, Func<bool> run)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        if (self.Origin is null)
        {
            PromiseCtor.Reject(realm, promise, realm.NewTypeError("An opaque origin has no storage shelf."));
        }
        else
        {
            PromiseCtor.Resolve(realm, promise, JsValue.Boolean(run()));
        }

        return JsValue.Object(promise);
    }
}
