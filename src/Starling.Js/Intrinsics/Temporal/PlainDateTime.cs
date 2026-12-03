// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainDateTimeObject(JsObject prototype, IsoDateTime dateTime, string calendar) : JsObject(prototype)
{
    public IsoDateTime DateTime { get; } = dateTime;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainDateTime.</summary>
internal static class TemporalPlainDateTime
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "PlainDateTime", 3,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.PlainDateTime"), out var proto);
        intrinsics.PlainDateTimePrototype = proto;
    }

    /// <summary>Spec CreateTemporalDateTime. RangeError outside the limits.</summary>
    public static PlainDateTimeObject Create(JsRealm realm, IsoDateTime dateTime, string calendar, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainDateTimePrototype, dateTime, calendar);

    /// <summary>Spec ToTemporalDateTime. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainDateTimeObject ToTemporalDateTime(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalDateTime");
}
