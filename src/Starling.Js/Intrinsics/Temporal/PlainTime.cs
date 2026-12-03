// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainTimeObject(JsObject prototype, IsoTime time) : JsObject(prototype)
{
    public IsoTime Time { get; } = time;
}

/// <summary>Temporal.PlainTime.</summary>
internal static class TemporalPlainTime
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "PlainTime", 0,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.PlainTime"), out var proto);
        intrinsics.PlainTimePrototype = proto;
    }

    /// <summary>Spec CreateTemporalTime.</summary>
    public static PlainTimeObject Create(JsRealm realm, IsoTime time, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainTimePrototype, time);

    /// <summary>Spec ToTemporalTime. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static IsoTime ToTemporalTime(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalTime");
}
