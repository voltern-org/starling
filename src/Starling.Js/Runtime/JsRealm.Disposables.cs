// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

public sealed partial class JsRealm
{
    internal JsObject? SuppressedErrorPrototype { get; set; }
    internal JsObject? DisposableStackPrototype { get; set; }
    internal JsObject? AsyncDisposableStackPrototype { get; set; }

    /// <summary>Cached <see cref="DisposeOps"/> functions, indexed by <see cref="DisposeOp"/>.</summary>
    internal JsNativeFunction?[] DisposeOpFunctions { get; } = new JsNativeFunction?[6];
}
