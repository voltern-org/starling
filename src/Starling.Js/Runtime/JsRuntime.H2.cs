// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    partial void InstallLaneH2()
    {
        var g = (JsGlobalObject)Realm.GlobalObject;
        g.ReserveLazyGlobal("SharedArrayBuffer", () => SharedArrayBufferCtor.Install(Realm));
        g.ReserveLazyGlobal("Atomics", () => AtomicsObj.Install(Realm));
    }
}
