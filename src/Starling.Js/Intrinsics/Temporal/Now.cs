// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Temporal.Now.</summary>
internal static class TemporalNow
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var now = realm.NewOrdinaryObject();
        now.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Temporal.Now"), writable: false, enumerable: false, configurable: true));
        ns.DefineOwnProperty("Now",
            PropertyDescriptor.Data(JsValue.Object(now), writable: true, enumerable: false, configurable: true));
    }
}
