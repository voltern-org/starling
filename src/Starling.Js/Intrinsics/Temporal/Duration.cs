// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class DurationObject(JsObject prototype, DurationRecord value) : JsObject(prototype)
{
    public DurationRecord Value { get; } = value;
}

/// <summary>Temporal.Duration.</summary>
internal static class TemporalDuration
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "Duration", 0,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.Duration"), out var proto);
        intrinsics.DurationPrototype = proto;
    }

    /// <summary>Spec CreateTemporalDuration. RangeError for an invalid duration.</summary>
    public static DurationObject Create(JsRealm realm, DurationRecord value, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).DurationPrototype, value);

    /// <summary>Spec ToTemporalDuration: a Duration, a duration string or a
    /// property bag.</summary>
    public static DurationRecord ToTemporalDuration(JsRealm realm, JsValue item)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalDuration");
}
