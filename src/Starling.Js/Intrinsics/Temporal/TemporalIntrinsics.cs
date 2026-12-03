// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>The Temporal constructors and prototypes of one realm. Built on
/// first use, independent of whether script has read the <c>Temporal</c>
/// global, so code such as <c>Date.prototype.toTemporalInstant</c> can create
/// Temporal objects.</summary>
internal sealed class TemporalIntrinsics
{
    private static readonly ConditionalWeakTable<JsRealm, TemporalIntrinsics> s_byRealm = new();

    private TemporalIntrinsics(JsObject ns) => Namespace = ns;

    /// <summary>The <c>Temporal</c> namespace object.</summary>
    public JsObject Namespace { get; }

    public JsObject DurationPrototype { get; set; } = null!;
    public JsObject InstantPrototype { get; set; } = null!;
    public JsObject PlainDatePrototype { get; set; } = null!;
    public JsObject PlainDateTimePrototype { get; set; } = null!;
    public JsObject PlainMonthDayPrototype { get; set; } = null!;
    public JsObject PlainTimePrototype { get; set; } = null!;
    public JsObject PlainYearMonthPrototype { get; set; } = null!;
    public JsObject ZonedDateTimePrototype { get; set; } = null!;

    /// <summary>The intrinsics of <paramref name="realm"/>. Do not call this
    /// from an <c>Install</c> method: use the instance it receives.</summary>
    public static TemporalIntrinsics For(JsRealm realm) => s_byRealm.GetValue(realm, Build);

    private static TemporalIntrinsics Build(JsRealm realm)
    {
        var ns = realm.NewOrdinaryObject();
        ns.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Temporal"), writable: false, enumerable: false, configurable: true));
        var intrinsics = new TemporalIntrinsics(ns);
        TemporalDuration.Install(realm, intrinsics, ns);
        TemporalInstant.Install(realm, intrinsics, ns);
        TemporalNow.Install(realm, intrinsics, ns);
        TemporalPlainDate.Install(realm, intrinsics, ns);
        TemporalPlainDateTime.Install(realm, intrinsics, ns);
        TemporalPlainMonthDay.Install(realm, intrinsics, ns);
        TemporalPlainTime.Install(realm, intrinsics, ns);
        TemporalPlainYearMonth.Install(realm, intrinsics, ns);
        TemporalZonedDateTime.Install(realm, intrinsics, ns);
        return intrinsics;
    }
}
