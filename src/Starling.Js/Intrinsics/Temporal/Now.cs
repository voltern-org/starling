// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Temporal.Now.</summary>
internal static class TemporalNow
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var now = realm.NewOrdinaryObject();
        now.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Temporal.Now"), writable: false, enumerable: false, configurable: true));
        ns.DefineOwnProperty("Now",
            PropertyDescriptor.Data(JsValue.Object(now), writable: true, enumerable: false, configurable: true));

        IntrinsicHelpers.DefineMethod(realm, now, "timeZoneId", 0, (_, _) => JsValue.String(SystemTimeZone().Identifier));
        IntrinsicHelpers.DefineMethod(realm, now, "instant", 0, (_, _) =>
            JsValue.Object(TemporalInstant.Create(realm, SystemUtcEpochNanoseconds(), intrinsics.InstantPrototype)));
        IntrinsicHelpers.DefineMethod(realm, now, "plainDateTimeISO", 0, (_, args) =>
            JsValue.Object(TemporalPlainDateTime.Create(realm, SystemDateTime(realm, TemporalBuiltins.Arg(args, 0)),
                TemporalCalendar.Iso8601, intrinsics.PlainDateTimePrototype)));
        IntrinsicHelpers.DefineMethod(realm, now, "zonedDateTimeISO", 0, (_, args) =>
        {
            var timeZone = SystemOrGivenTimeZone(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(TemporalZonedDateTime.Create(realm, SystemUtcEpochNanoseconds(), timeZone,
                TemporalCalendar.Iso8601, intrinsics.ZonedDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, now, "plainDateISO", 0, (_, args) =>
            JsValue.Object(TemporalPlainDate.Create(realm, SystemDateTime(realm, TemporalBuiltins.Arg(args, 0)).Date,
                TemporalCalendar.Iso8601, intrinsics.PlainDatePrototype)));
        IntrinsicHelpers.DefineMethod(realm, now, "plainTimeISO", 0, (_, args) =>
            JsValue.Object(TemporalPlainTime.Create(realm, SystemDateTime(realm, TemporalBuiltins.Arg(args, 0)).Time,
                intrinsics.PlainTimePrototype)));
    }

    /// <summary>Spec SystemUTCEpochNanoseconds, at the 100 ns resolution of the system clock.</summary>
    private static BigInteger SystemUtcEpochNanoseconds()
    {
        var ticks = TimeProvider.System.GetUtcNow().UtcTicks - DateTime.UnixEpoch.Ticks;
        return new BigInteger(ticks) * 100;
    }

    /// <summary>Spec SystemTimeZoneIdentifier: the host zone under its primary
    /// IANA identifier, or UTC when the host zone has no IANA name.</summary>
    private static TimeZoneId SystemTimeZone()
    {
        var id = TimeZoneInfo.Local.Id;
        if (!id.Contains('/', StringComparison.Ordinal) && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            id = iana;
        }

        if (IntlTimeZoneData.TryGetIdentifier(id, out var identifier))
        {
            id = IntlTimeZoneData.GetPrimaryIdentifier(identifier);
        }

        return TemporalParse.TryParseTimeZoneIdentifier(id, out var parsed) && TimeZoneId.FromParsed(parsed) is { } zone
            ? zone
            : TimeZoneId.Utc;
    }

    private static TimeZoneId SystemOrGivenTimeZone(JsRealm realm, JsValue temporalTimeZoneLike) =>
        temporalTimeZoneLike.IsUndefined
            ? SystemTimeZone()
            : TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, temporalTimeZoneLike);

    /// <summary>Spec SystemDateTime.</summary>
    private static IsoDateTime SystemDateTime(JsRealm realm, JsValue temporalTimeZoneLike)
    {
        var timeZone = SystemOrGivenTimeZone(realm, temporalTimeZoneLike);
        return TemporalTimeZone.GetIsoDateTimeFor(timeZone, SystemUtcEpochNanoseconds());
    }
}
