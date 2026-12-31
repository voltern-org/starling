// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class HtmlDomBindings
{
    private static partial JsValue HTMLImageElementDecode(JsRealm realm, Element self, JsObject wrapper)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        // HTML decode(). The initial active-document and broken-request
        // checks run in a microtask. Parallel decoding settles in a task,
        // including when the resource was already decoded.
        WindowEventLoop.QueueMicrotask(realm, () =>
        {
            if (self.OwnerDocument is not { } document || !Js.Hosting.DocumentPermissionsPolicies.IsFullyActive(document)
                || HtmlImageElements.IsBroken(self))
            {
                Settle(false);
                return;
            }
            if (HtmlImageElements.CurrentSrc(self).Length == 0)
            {
                WindowEventLoop.Post(realm, () => Settle(false));
                return;
            }
            HtmlImageElements.WhenDecoded(self, decoded => WindowEventLoop.Post(realm, () =>
                Settle(decoded && ReferenceEquals(self.OwnerDocument, document)
                    && Js.Hosting.DocumentPermissionsPolicies.IsFullyActive(document))));
        });
        return JsValue.Object(promise);

        void Settle(bool decoded)
        {
            if (promise.State != PromiseState.Pending)
            {
                return;
            }

            if (decoded)
            {
                PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
            }
            else
            {
                PromiseCtor.Reject(realm, promise, DomExceptionBinding.Make(realm, "EncodingError", "The image cannot be decoded."));
            }
        }
    }
}
