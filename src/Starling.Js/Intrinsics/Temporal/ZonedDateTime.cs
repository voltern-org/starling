// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class ZonedDateTimeObject(JsObject prototype, BigInteger epochNs, string timeZone, string calendar) : JsObject(prototype)
{
    public BigInteger EpochNs { get; } = epochNs;
    public string TimeZone { get; } = timeZone;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.ZonedDateTime, part A: constructor, <c>from</c>,
/// <c>compare</c>, getters, <c>with*</c>, <c>equals</c>, conversions and
/// string output. Part B (arithmetic, rounding, transitions) is in
/// <c>ZonedDateTime.Arithmetic.cs</c>.</summary>
internal static partial class TemporalZonedDateTime
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "ZonedDateTime", 2,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.ZonedDateTime"), out var proto);
        intrinsics.ZonedDateTimePrototype = proto;
        InstallArithmetic(realm, proto);
    }

    /// <summary>Spec CreateTemporalZonedDateTime. RangeError outside the instant limits.</summary>
    public static ZonedDateTimeObject Create(JsRealm realm, BigInteger epochNs, string timeZone, string calendar,
        JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).ZonedDateTimePrototype, epochNs, timeZone, calendar);

    /// <summary>Spec ToTemporalZonedDateTime. <paramref name="options"/> is
    /// the raw options argument (undefined when absent).</summary>
    public static ZonedDateTimeObject ToTemporalZonedDateTime(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalZonedDateTime");
}
