// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainDateObject(JsObject prototype, IsoDate date, string calendar) : JsObject(prototype)
{
    public IsoDate Date { get; } = date;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainDate.</summary>
internal static class TemporalPlainDate
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "PlainDate", 3,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.PlainDate"), out var proto);
        intrinsics.PlainDatePrototype = proto;
    }

    /// <summary>Spec CreateTemporalDate. RangeError outside the limits.</summary>
    public static PlainDateObject Create(JsRealm realm, IsoDate date, string calendar, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainDatePrototype, date, calendar);

    /// <summary>Spec ToTemporalDate. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainDateObject ToTemporalDate(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalDate");
}
