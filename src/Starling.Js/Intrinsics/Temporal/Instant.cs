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
    private static readonly BigInteger NsPerMillisecond = 1_000_000;

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "Instant", 1, (newTarget, args) =>
        {
            var epochNs = ToBigInt(realm, TemporalBuiltins.Arg(args, 0));
            RequireValidEpochNs(realm, epochNs);
            var proto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.InstantPrototype,
                static r => TemporalIntrinsics.For(r).InstantPrototype);
            return JsValue.Object(new InstantObject(proto, epochNs));
        }, out var proto);
        intrinsics.InstantPrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1,
            (_, args) => JsValue.Object(Create(realm, ToTemporalInstant(realm, TemporalBuiltins.Arg(args, 0)), proto)));
        IntrinsicHelpers.DefineMethod(realm, ctor, "fromEpochMilliseconds", 1, (_, args) =>
        {
            var ms = AbstractOperations.ToNumber(realm, TemporalBuiltins.Arg(args, 0));
            var epochNs = BigIntOps.NumberToBigInt(realm, ms) * NsPerMillisecond;
            RequireValidEpochNs(realm, epochNs);
            return JsValue.Object(Create(realm, epochNs, proto));
        });
        IntrinsicHelpers.DefineMethod(realm, ctor, "fromEpochNanoseconds", 1, (_, args) =>
        {
            var epochNs = ToBigInt(realm, TemporalBuiltins.Arg(args, 0));
            RequireValidEpochNs(realm, epochNs);
            return JsValue.Object(Create(realm, epochNs, proto));
        });
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalInstant(realm, TemporalBuiltins.Arg(args, 0));
            var two = ToTemporalInstant(realm, TemporalBuiltins.Arg(args, 1));
            return JsValue.Number(one.CompareTo(two));
        });

        TemporalBuiltins.DefineGetter(realm, proto, "epochMilliseconds", thisV =>
        {
            var ns = This(realm, thisV, "epochMilliseconds").EpochNs;
            return JsValue.Number((double)FloorDiv(ns, NsPerMillisecond));
        });
        TemporalBuiltins.DefineGetter(realm, proto, "epochNanoseconds",
            thisV => JsValue.BigInt(This(realm, thisV, "epochNanoseconds").EpochNs));

        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1,
            (thisV, args) => AddDurationToInstant(realm, This(realm, thisV, "add"), TemporalBuiltins.Arg(args, 0), negate: false));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1,
            (thisV, args) => AddDurationToInstant(realm, This(realm, thisV, "subtract"), TemporalBuiltins.Arg(args, 0), negate: true));
        IntrinsicHelpers.DefineMethod(realm, proto, "until", 1,
            (thisV, args) => DifferenceTemporalInstant(realm, since: false, This(realm, thisV, "until"),
                TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "since", 1,
            (thisV, args) => DifferenceTemporalInstant(realm, since: true, This(realm, thisV, "since"),
                TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "round", 1,
            (thisV, args) => Round(realm, This(realm, thisV, "round"), TemporalBuiltins.Arg(args, 0)));
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (thisV, args) =>
        {
            var instant = This(realm, thisV, "equals");
            var other = ToTemporalInstant(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Boolean(instant.EpochNs == other);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0,
            (thisV, args) => JsValue.String(ToStringWithOptions(realm, This(realm, thisV, "toString"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0,
            (thisV, _) => JsValue.String(TemporalInstantToString(This(realm, thisV, "toLocaleString").EpochNs, null, TimePrecision.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0,
            (thisV, _) => JsValue.String(TemporalInstantToString(This(realm, thisV, "toJSON").EpochNs, null, TimePrecision.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0,
            (_, _) => throw TemporalBuiltins.TypeError(realm,
                "Temporal.Instant cannot be compared with < or >; use Temporal.Instant.compare() or equals()"));
        IntrinsicHelpers.DefineMethod(realm, proto, "toZonedDateTimeISO", 1, (thisV, args) =>
        {
            var instant = This(realm, thisV, "toZonedDateTimeISO");
            var timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(TemporalZonedDateTime.Create(realm, instant.EpochNs, timeZone, TemporalCalendar.Iso8601,
                TemporalIntrinsics.For(realm).ZonedDateTimePrototype));
        });
    }

    /// <summary>Spec CreateTemporalInstant. RangeError outside the instant limits.</summary>
    public static InstantObject Create(JsRealm realm, BigInteger epochNs, JsObject prototype)
    {
        RequireValidEpochNs(realm, epochNs);
        return new(prototype, epochNs);
    }

    /// <summary>Spec ToTemporalInstant: epoch nanoseconds of an Instant, a
    /// ZonedDateTime or an instant string.</summary>
    public static BigInteger ToTemporalInstant(JsRealm realm, JsValue item)
    {
        if (item.IsObject)
        {
            switch (item.AsObject)
            {
                case InstantObject instant:
                    return instant.EpochNs;
                case ZonedDateTimeObject zoned:
                    return zoned.EpochNs;
            }

            item = AbstractOperations.ToPrimitive(realm.ActiveVm, item, "string");
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "Temporal.Instant requires an ISO 8601 string or a Temporal object");
        }

        var text = item.AsString;
        if (!TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.Instant, out var parsed))
        {
            throw TemporalBuiltins.RangeError(realm, $"Invalid Temporal.Instant string: {text}");
        }

        long offsetNs = 0;
        if (parsed.UtcOffset is ParsedUtcOffset.Numeric numeric)
        {
            TemporalParse.TryParseDateTimeUtcOffset(numeric.Text, out offsetNs);
        }

        // BalanceISODateTime, CheckISODaysRange and IsValidEpochNanoseconds all
        // throw RangeError; the epoch limit check covers the days check.
        var local = new IsoDateTime(new IsoDate(parsed.Year!.Value, parsed.Month, parsed.Day), parsed.Time!.Value);
        var epochNs = TemporalMath.GetUtcEpochNanoseconds(local) - offsetNs;
        RequireValidEpochNs(realm, epochNs);
        return epochNs;
    }

    /// <summary>Spec RoundTemporalInstant, which rounds as if the value were positive.</summary>
    public static BigInteger RoundTemporalInstant(BigInteger epochNs, long increment, TemporalUnit unit, RoundingMode mode)
    {
        var incrementNs = (BigInteger)increment * TemporalMath.UnitNanoseconds(unit);
        var asIfPositive = mode switch
        {
            RoundingMode.Expand => RoundingMode.Ceil,
            RoundingMode.Trunc => RoundingMode.Floor,
            RoundingMode.HalfExpand => RoundingMode.HalfCeil,
            RoundingMode.HalfTrunc => RoundingMode.HalfFloor,
            _ => mode,
        };
        return TemporalMath.RoundNumberToIncrement(epochNs, incrementNs, asIfPositive);
    }

    /// <summary>Spec TemporalInstantToString. A null <paramref name="timeZone"/> prints <c>Z</c>.</summary>
    public static string TemporalInstantToString(BigInteger epochNs, TimeZoneId? timeZone, TimePrecision precision)
    {
        var outputTimeZone = timeZone ?? TimeZoneId.Utc;
        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(outputTimeZone, epochNs);
        var dateTimeString = TemporalFormat.FormatIsoDateTime(dateTime, precision);
        var timeZoneString = timeZone is null
            ? "Z"
            : TemporalFormat.FormatUtcOffsetRounded(TemporalTimeZone.GetOffsetNanosecondsFor(outputTimeZone, epochNs));
        return dateTimeString + timeZoneString;
    }

    /// <summary>Spec ToBigInt: TypeError for Numbers, undefined, null and Symbols.</summary>
    internal static BigInteger ToBigInt(JsRealm realm, JsValue value)
    {
        var prim = AbstractOperations.ToPrimitive(realm.ActiveVm, value, "number");
        return prim.Kind switch
        {
            JsValueKind.BigInt => prim.AsBigInt,
            JsValueKind.Boolean => prim.AsBool ? BigInteger.One : BigInteger.Zero,
            JsValueKind.String => JsValue.TryStringToBigInt(prim.AsString, out var parsed)
                ? parsed
                : throw new JsThrow(realm.NewSyntaxError($"Cannot convert {prim.AsString} to a BigInt")),
            _ => throw TemporalBuiltins.TypeError(realm, $"Cannot convert {prim.Kind} to a BigInt"),
        };
    }

    internal static void RequireValidEpochNs(JsRealm realm, BigInteger epochNs)
    {
        if (epochNs < TemporalMath.MinEpochNs || epochNs > TemporalMath.MaxEpochNs)
        {
            throw TemporalBuiltins.RangeError(realm, "Epoch nanoseconds are outside the Temporal.Instant range");
        }
    }

    private static InstantObject This(JsRealm realm, JsValue thisV, string method)
        => TemporalBuiltins.Require<InstantObject>(realm, thisV, "Temporal.Instant.prototype." + method);

    private static BigInteger FloorDiv(BigInteger a, BigInteger b)
    {
        var q = BigInteger.DivRem(a, b, out var r);
        return r.Sign < 0 ? q - 1 : q;
    }

    /// <summary>Spec CreateNegatedTemporalDuration. Adding 0 turns -0 into +0.</summary>
    private static DurationRecord Negate(in DurationRecord d) => new()
    {
        Years = -d.Years + 0,
        Months = -d.Months + 0,
        Weeks = -d.Weeks + 0,
        Days = -d.Days + 0,
        Hours = -d.Hours + 0,
        Minutes = -d.Minutes + 0,
        Seconds = -d.Seconds + 0,
        Milliseconds = -d.Milliseconds + 0,
        Microseconds = -d.Microseconds + 0,
        Nanoseconds = -d.Nanoseconds + 0,
    };

    /// <summary>Spec AddDurationToInstant.</summary>
    private static JsValue AddDurationToInstant(JsRealm realm, InstantObject instant, JsValue durationLike, bool negate)
    {
        var duration = TemporalDuration.ToTemporalDuration(realm, durationLike);
        if (negate)
        {
            duration = Negate(duration);
        }

        if (TemporalMath.IsDateUnit(TemporalMath.DefaultTemporalLargestUnit(duration)))
        {
            throw TemporalBuiltins.RangeError(realm, "Temporal.Instant cannot add years, months, weeks or days");
        }

        var timeNs = TemporalMath.ToInternalDurationWith24HourDays(duration).TimeNs;
        return JsValue.Object(Create(realm, instant.EpochNs + timeNs, TemporalIntrinsics.For(realm).InstantPrototype));
    }

    /// <summary>Spec DifferenceTemporalInstant.</summary>
    private static JsValue DifferenceTemporalInstant(JsRealm realm, bool since, InstantObject instant, JsValue otherValue,
        JsValue optionsValue)
    {
        var other = ToTemporalInstant(realm, otherValue);
        var options = TemporalOptions.GetOptionsObject(realm, optionsValue);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, options, TemporalUnitGroup.Time, [],
            TemporalUnit.Nanosecond, TemporalUnit.Second);
        if (!TemporalMath.TryRoundTimeDuration(other - instant.EpochNs, settings.RoundingIncrement, settings.SmallestUnit,
                settings.RoundingMode, out var timeNs)
            || !TemporalMath.TryDurationFromInternal(new InternalDuration(default, timeNs), settings.LargestUnit, out var result))
        {
            throw TemporalBuiltins.RangeError(realm, "Temporal.Instant difference is outside the duration range");
        }

        if (since)
        {
            result = Negate(result);
        }

        return JsValue.Object(TemporalDuration.Create(realm, result, TemporalIntrinsics.For(realm).DurationPrototype));
    }

    /// <summary>Temporal.Instant.prototype.round.</summary>
    private static JsValue Round(JsRealm realm, InstantObject instant, JsValue roundTo)
    {
        var options = TemporalOptions.GetRoundToOptions(realm, roundTo);
        var increment = TemporalOptions.GetRoundingIncrementOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.HalfExpand);
        var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: true);
        TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.Time, []);
        var smallestUnit = unit!.Value;
        var maximum = TemporalMath.NsPerDay / TemporalMath.UnitNanoseconds(smallestUnit);
        TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, maximum, inclusive: true);

        return JsValue.Object(Create(realm, RoundTemporalInstant(instant.EpochNs, increment, smallestUnit, mode),
            TemporalIntrinsics.For(realm).InstantPrototype));
    }

    /// <summary>Temporal.Instant.prototype.toString.</summary>
    private static string ToStringWithOptions(JsRealm realm, InstantObject instant, JsValue optionsValue)
    {
        var options = TemporalOptions.GetOptionsObject(realm, optionsValue);
        var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.Trunc);
        var smallestUnit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
        var timeZoneValue = options is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, options, "timeZone");
        TemporalOptions.ValidateTemporalUnitValue(realm, smallestUnit, TemporalUnitGroup.Time, []);
        if (smallestUnit == TemporalUnit.Hour)
        {
            throw TemporalBuiltins.RangeError(realm, "smallestUnit must not be \"hour\"");
        }

        TimeZoneId? timeZone = null;
        if (!timeZoneValue.IsUndefined)
        {
            timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, timeZoneValue);
        }

        var precision = TemporalOptions.ToSecondsStringPrecisionRecord(smallestUnit, digits);
        var rounded = RoundTemporalInstant(instant.EpochNs, precision.Increment, precision.Unit, mode);
        RequireValidEpochNs(realm, rounded);
        return TemporalInstantToString(rounded, timeZone, precision.Precision);
    }
}
