// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainTimeObject(JsObject prototype, IsoTime time) : JsObject(prototype)
{
    public IsoTime Time { get; } = time;
}

/// <summary>Temporal.PlainTime (Temporal §4).</summary>
internal static class TemporalPlainTime
{
    private const string Name = "Temporal.PlainTime";

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "PlainTime", 0, (newTarget, args) =>
        {
            Span<double> f = stackalloc double[6];
            for (var i = 0; i < f.Length; i++)
            {
                var a = TemporalBuiltins.Arg(args, i);
                f[i] = a.IsUndefined ? 0 : TemporalOptions.ToIntegerWithTruncation(realm, a);
            }

            if (!TemporalMath.IsValidTime(f[0], f[1], f[2], f[3], f[4], f[5]))
            {
                throw TemporalBuiltins.RangeError(realm, "time is out of range");
            }

            var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.PlainTimePrototype,
                r => TemporalIntrinsics.For(r).PlainTimePrototype);
            var time = new IsoTime
            {
                Hour = (int)f[0],
                Minute = (int)f[1],
                Second = (int)f[2],
                Millisecond = (int)f[3],
                Microsecond = (int)f[4],
                Nanosecond = (int)f[5],
            };
            return JsValue.Object(Create(realm, time, instProto));
        }, out var proto);
        intrinsics.PlainTimePrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(Create(realm, ToTemporalTime(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)))));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            var two = ToTemporalTime(realm, TemporalBuiltins.Arg(args, 1), JsValue.Undefined);
            return JsValue.Number(TemporalMath.CompareIsoTime(one, two));
        });

        TemporalBuiltins.DefineGetter(realm, proto, "hour", t => JsValue.Number(This(realm, t, "hour").Hour));
        TemporalBuiltins.DefineGetter(realm, proto, "minute", t => JsValue.Number(This(realm, t, "minute").Minute));
        TemporalBuiltins.DefineGetter(realm, proto, "second", t => JsValue.Number(This(realm, t, "second").Second));
        TemporalBuiltins.DefineGetter(realm, proto, "millisecond", t => JsValue.Number(This(realm, t, "millisecond").Millisecond));
        TemporalBuiltins.DefineGetter(realm, proto, "microsecond", t => JsValue.Number(This(realm, t, "microsecond").Microsecond));
        TemporalBuiltins.DefineGetter(realm, proto, "nanosecond", t => JsValue.Number(This(realm, t, "nanosecond").Nanosecond));

        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "add"), TemporalBuiltins.Arg(args, 0), subtract: false));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "subtract"), TemporalBuiltins.Arg(args, 0), subtract: true));
        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (t, args) =>
        {
            var time = This(realm, t, "with");
            var like = TemporalBuiltins.Arg(args, 0);
            if (!like.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "with() requires an object");
            }

            TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
            var partial = TemporalOptions.ToTemporalTimeRecord(realm, like.AsObject, partial: true);
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1));
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, options);
            return JsValue.Object(Create(realm, Regulate(realm,
                partial.Hour ?? time.Hour, partial.Minute ?? time.Minute, partial.Second ?? time.Second,
                partial.Millisecond ?? time.Millisecond, partial.Microsecond ?? time.Microsecond,
                partial.Nanosecond ?? time.Nanosecond, overflow)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "until", 1, (t, args) =>
            Difference(realm, since: false, This(realm, t, "until"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "since", 1, (t, args) =>
            Difference(realm, since: true, This(realm, t, "since"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "round", 1, (t, args) =>
        {
            var time = This(realm, t, "round");
            var roundTo = TemporalOptions.GetRoundToOptions(realm, TemporalBuiltins.Arg(args, 0));
            var increment = TemporalOptions.GetRoundingIncrementOption(realm, roundTo);
            var mode = TemporalOptions.GetRoundingModeOption(realm, roundTo, RoundingMode.HalfExpand);
            var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, roundTo, "smallestUnit", required: true)!.Value;
            TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.Time, []);
            TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, TemporalMath.MaximumRoundingIncrement(unit)!.Value, inclusive: false);
            return JsValue.Object(Create(realm, TemporalMath.RoundTime(time, increment, unit, mode).Time));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (t, args) =>
        {
            var time = This(realm, t, "equals");
            return JsValue.Boolean(time == ToTemporalTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (t, args) =>
        {
            var time = This(realm, t, "toString");
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 0));
            var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, options);
            var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.Trunc);
            var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
            TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.Time, []);
            if (unit == TemporalUnit.Hour)
            {
                throw TemporalBuiltins.RangeError(realm, "smallestUnit must not be hour");
            }

            var precision = TemporalOptions.ToSecondsStringPrecisionRecord(unit, digits);
            var rounded = TemporalMath.RoundTime(time, precision.Increment, precision.Unit, mode).Time;
            return JsValue.String(TemporalFormat.FormatTimeString(rounded, precision.Precision));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (t, args) =>
        {
            _ = This(realm, t, "toLocaleString");
            return JsValue.String(IntlObj.TemporalToLocaleString(realm, t.AsObject, args));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (t, _) =>
            JsValue.String(TemporalFormat.FormatTimeString(This(realm, t, "toJSON"), TimePrecision.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "use compare() or equals() to compare Temporal.PlainTime"));
    }

    /// <summary>Spec CreateTemporalTime.</summary>
    public static PlainTimeObject Create(JsRealm realm, IsoTime time, JsObject? prototype = null)
        => new(prototype ?? TemporalIntrinsics.For(realm).PlainTimePrototype, time);

    /// <summary>Spec ToTemporalTime. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static IsoTime ToTemporalTime(JsRealm realm, JsValue item, JsValue options)
    {
        if (item.IsObject)
        {
            IsoTime? slot = item.AsObject switch
            {
                PlainTimeObject pt => pt.Time,
                PlainDateTimeObject pdt => pdt.DateTime.Time,
                ZonedDateTimeObject zdt => TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs).Time,
                _ => null,
            };
            if (slot is { } time)
            {
                TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
                return time;
            }

            var fields = TemporalOptions.ToTemporalTimeRecord(realm, item.AsObject, partial: false);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
            return Regulate(realm, fields.Hour!.Value, fields.Minute!.Value, fields.Second!.Value,
                fields.Millisecond!.Value, fields.Microsecond!.Value, fields.Nanosecond!.Value, overflow);
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "a PlainTime must be a Temporal object, a property bag or a string");
        }

        var parsed = ParseTimeString(realm, item.AsString);
        TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
        return parsed;
    }

    /// <summary>Spec ParseTemporalTimeString.</summary>
    private static IsoTime ParseTimeString(JsRealm realm, string s)
    {
        if (!TemporalParse.TryParseIsoDateTime(s, IsoStringFormats.Time, out var r) || r.Time is not { } time)
        {
            throw TemporalBuiltins.RangeError(realm, $"'{s}' is not a valid time string");
        }

        return time;
    }

    private static IsoTime Regulate(JsRealm realm, double h, double min, double s, double ms, double us, double ns, Overflow overflow) =>
        TemporalMath.TryRegulateTime(h, min, s, ms, us, ns, overflow, out var time)
            ? time
            : throw TemporalBuiltins.RangeError(realm, "time is out of range");

    /// <summary>Spec AddDurationToTime. Only the time part of the duration
    /// counts; days wrap around midnight.</summary>
    private static JsValue AddDuration(JsRealm realm, IsoTime time, JsValue durationLike, bool subtract)
    {
        var duration = TemporalDuration.ToTemporalDuration(realm, durationLike);
        var timeNs = TemporalMath.ToInternalDuration(duration).TimeNs;
        var result = TemporalMath.AddTimeDurationToTime(time, subtract ? -timeNs : timeNs).Time;
        return JsValue.Object(Create(realm, result));
    }

    /// <summary>Spec DifferenceTemporalPlainTime.</summary>
    private static JsValue Difference(JsRealm realm, bool since, IsoTime time, JsValue otherLike, JsValue optionsArg)
    {
        var other = ToTemporalTime(realm, otherLike, JsValue.Undefined);
        var options = TemporalOptions.GetOptionsObject(realm, optionsArg);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, options, TemporalUnitGroup.Time, [],
            TemporalUnit.Nanosecond, TemporalUnit.Hour);
        BigInteger timeNs = TemporalMath.DifferenceTime(time, other);
        TemporalMath.TryRoundTimeDuration(timeNs, settings.RoundingIncrement, settings.SmallestUnit, settings.RoundingMode, out timeNs);

        // since() negates the until() result; negating the time duration first gives the same fields.
        TemporalMath.TryDurationFromInternal(new InternalDuration(default, since ? -timeNs : timeNs), settings.LargestUnit, out var result);
        return JsValue.Object(TemporalDuration.Create(realm, result, TemporalIntrinsics.For(realm).DurationPrototype));
    }

    private static IsoTime This(JsRealm realm, JsValue thisV, string member) =>
        thisV.IsObject && thisV.AsObject is PlainTimeObject plainTime
            ? plainTime.Time
            : throw TemporalBuiltins.TypeError(realm, $"{Name}.prototype.{member} called on incompatible receiver");
}
