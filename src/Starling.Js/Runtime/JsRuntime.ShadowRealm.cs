// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    partial void InstallLaneB2()
    {
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("ShadowRealm", () => ShadowRealmCtor.Install(Realm));
    }
}
