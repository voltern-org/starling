using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>Installs the <c>Temporal</c> global. The implementation is in
/// <c>Intrinsics/Temporal/</c>: one file per layer and per type.</summary>
public static class TemporalObj
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        realm.GlobalObject.DefineOwnProperty("Temporal",
            PropertyDescriptor.Data(JsValue.Object(TemporalIntrinsics.For(realm).Namespace),
                writable: true, enumerable: false, configurable: true));
    }
}
