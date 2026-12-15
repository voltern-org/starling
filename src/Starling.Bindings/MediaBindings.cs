// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class MediaBindings
{
    private static partial JsValue HTMLMediaElementCanPlayType(JsRealm realm, Element self, JsObject wrapper, string @type)
        => JsValue.String(MediaFormats.CanPlayType(@type));

    // HTML §4.8.11.8 play(): settles once playback starts, or rejects when it cannot.
    private static partial JsValue HTMLMediaElementPlay(JsRealm realm, Element self, JsObject wrapper)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        HtmlMediaElements.Play(self, error =>
        {
            if (promise.State != PromiseState.Pending)
            {
                return;
            }

            if (error is null)
            {
                PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
            }
            else
            {
                PromiseCtor.Reject(realm, promise, DomExceptionBinding.Make(realm, error, PlayRejection(error)));
            }
        });
        return JsValue.Object(promise);
    }

    private static string PlayRejection(string error) => error switch
    {
        "AbortError" => "The play() request was interrupted.",
        "NotSupportedError" => "The element has no supported source.",
        _ => "Playback is not allowed.",
    };
}
