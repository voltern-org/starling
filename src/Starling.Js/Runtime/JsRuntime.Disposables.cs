// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    // Eager: DisposeResources creates SuppressedError objects, and the using
    // desugar reaches DisposeCapability without touching any global.
    partial void InstallLaneD1()
    {
        SuppressedErrorCtor.Install(Realm);
        DisposableStackCtor.Install(Realm);
        AsyncDisposableStackCtor.Install(Realm);
    }
}
