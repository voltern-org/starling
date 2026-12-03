// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsRealm
{
    /// <summary>The concrete typed-array constructors of this realm, indexed by
    /// <see cref="JsTypedArrayKind"/>. Filled when the buffer cluster installs;
    /// TypedArraySpeciesCreate and TypedArrayCreateSameType read them.</summary>
    internal JsObject?[] TypedArrayConstructors { get; } = new JsObject?[Enum.GetValues<JsTypedArrayKind>().Length];
}
