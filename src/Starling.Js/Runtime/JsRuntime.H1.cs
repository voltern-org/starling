// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    partial void InstallLaneH1()
    {
        // Hosts create ArrayBuffers before script touches the lazy buffer
        // cluster, so the byteLength accessor must exist from the start.
        ArrayBufferCtor.InstallByteLength(Realm);
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Float16Array", InstallBufferCluster);
    }
}
