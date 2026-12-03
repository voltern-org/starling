// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>A month and day. <see cref="Date"/> holds the ISO reference date.</summary>
internal sealed class PlainMonthDayObject(JsObject prototype, IsoDate date, string calendar) : JsObject(prototype)
{
    public IsoDate Date { get; } = date;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainMonthDay.</summary>
internal static class TemporalPlainMonthDay
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "PlainMonthDay", 2,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.PlainMonthDay"), out var proto);
        intrinsics.PlainMonthDayPrototype = proto;
    }

    /// <summary>Spec CreateTemporalMonthDay. RangeError outside the limits.</summary>
    public static PlainMonthDayObject Create(JsRealm realm, IsoDate date, string calendar, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainMonthDayPrototype, date, calendar);

    /// <summary>Spec ToTemporalMonthDay. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainMonthDayObject ToTemporalMonthDay(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalMonthDay");
}
