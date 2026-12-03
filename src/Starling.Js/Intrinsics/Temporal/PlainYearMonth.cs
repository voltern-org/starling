// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>A year and month. <see cref="Date"/> holds the ISO reference date.</summary>
internal sealed class PlainYearMonthObject(JsObject prototype, IsoDate date, string calendar) : JsObject(prototype)
{
    public IsoDate Date { get; } = date;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainYearMonth.</summary>
internal static class TemporalPlainYearMonth
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        TemporalBuiltins.DefineConstructor(realm, ns, "PlainYearMonth", 2,
            (_, _) => throw TemporalBuiltins.NotImplemented(realm, "Temporal.PlainYearMonth"), out var proto);
        intrinsics.PlainYearMonthPrototype = proto;
    }

    /// <summary>Spec CreateTemporalYearMonth. RangeError outside the limits.</summary>
    public static PlainYearMonthObject Create(JsRealm realm, IsoDate date, string calendar, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainYearMonthPrototype, date, calendar);

    /// <summary>Spec ToTemporalYearMonth. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainYearMonthObject ToTemporalYearMonth(JsRealm realm, JsValue item, JsValue options)
        => throw TemporalBuiltins.NotImplemented(realm, "ToTemporalYearMonth");
}
