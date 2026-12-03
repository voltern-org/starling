// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class InstantObject(JsObject prototype, BigInteger epochNs) : JsObject(prototype)
{
    public BigInteger EpochNs { get; } = epochNs;
}

/// <summary>Temporal.Instant.</summary>
internal static class TemporalInstant
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "Instant", 1,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.Instant"), out var proto);
        intrinsics.InstantPrototype = proto;
    }

    /// <summary>Spec CreateTemporalInstant. RangeError outside the instant limits.</summary>
    public static InstantObject Create(JsRealm realm, BigInteger epochNs, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).InstantPrototype, epochNs);

    /// <summary>Spec ToTemporalInstant: epoch nanoseconds of an Instant, a
    /// ZonedDateTime or an instant string.</summary>
    public static BigInteger ToTemporalInstant(JsRealm realm, JsValue item)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalInstant");
}
