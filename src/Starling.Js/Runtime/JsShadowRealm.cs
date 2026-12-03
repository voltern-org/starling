// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>A ShadowRealm instance. <see cref="Runtime"/> owns the realm that
/// <c>evaluate</c> and <c>importValue</c> run in.</summary>
internal sealed class JsShadowRealm : JsObject
{
    public JsShadowRealm(JsObject prototype, JsRuntime runtime)
        : base(prototype)
    {
        Runtime = runtime;
    }

    public JsRuntime Runtime { get; }
}
