// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class DurationObject(JsObject prototype, DurationRecord value) : JsObject(prototype)
{
    public DurationRecord Value { get; } = value;
}

/// <summary>Temporal.Duration.</summary>
internal static class TemporalDuration
{
    // Spec ToTemporalPartialDurationRecord reads the fields in this order.
    private static readonly string[] s_bagOrder =
        ["days", "hours", "microseconds", "milliseconds", "minutes", "months", "nanoseconds", "seconds", "weeks", "years"];

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "Duration", 0, (newTarget, args) =>
        {
            var fields = new double[10];
            for (var i = 0; i < fields.Length; i++)
            {
                var v = TemporalBuiltins.Arg(args, i);
                fields[i] = v.IsUndefined ? 0 : TemporalOptions.ToIntegerIfIntegral(realm, v);
            }

            var record = FromArray(fields);
            RequireValid(realm, record);
            var proto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.DurationPrototype,
                r => TemporalIntrinsics.For(r).DurationPrototype);
            return JsValue.Object(new DurationObject(proto, record));
        }, out var proto);
        intrinsics.DurationPrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(Create(realm, ToTemporalDuration(realm, TemporalBuiltins.Arg(args, 0)), intrinsics.DurationPrototype)));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
            JsValue.Number(Compare(realm, args)));

        DefineField(realm, proto, "years", d => d.Years);
        DefineField(realm, proto, "months", d => d.Months);
        DefineField(realm, proto, "weeks", d => d.Weeks);
        DefineField(realm, proto, "days", d => d.Days);
        DefineField(realm, proto, "hours", d => d.Hours);
        DefineField(realm, proto, "minutes", d => d.Minutes);
        DefineField(realm, proto, "seconds", d => d.Seconds);
        DefineField(realm, proto, "milliseconds", d => d.Milliseconds);
        DefineField(realm, proto, "microseconds", d => d.Microseconds);
        DefineField(realm, proto, "nanoseconds", d => d.Nanoseconds);
        DefineField(realm, proto, "sign", d => TemporalMath.DurationSign(d));
        TemporalBuiltins.DefineGetter(realm, proto, "blank", thisV =>
            JsValue.Boolean(TemporalMath.DurationSign(This(realm, thisV, "blank")) == 0));

        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (thisV, args) =>
        {
            var d = This(realm, thisV, "with");
            var partial = ToPartialDuration(realm, TemporalBuiltins.Arg(args, 0));
            var merged = FromArray([
                partial[9] ?? d.Years, partial[5] ?? d.Months, partial[8] ?? d.Weeks, partial[0] ?? d.Days,
                partial[1] ?? d.Hours, partial[4] ?? d.Minutes, partial[7] ?? d.Seconds,
                partial[3] ?? d.Milliseconds, partial[2] ?? d.Microseconds, partial[6] ?? d.Nanoseconds,
            ]);
            return JsValue.Object(Create(realm, merged, intrinsics.DurationPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "negated", 0, (thisV, _) =>
            JsValue.Object(Create(realm, Negate(This(realm, thisV, "negated")), intrinsics.DurationPrototype)));
        IntrinsicHelpers.DefineMethod(realm, proto, "abs", 0, (thisV, _) =>
        {
            var d = This(realm, thisV, "abs");
            return JsValue.Object(Create(realm, TemporalMath.DurationSign(d) < 0 ? Negate(d) : d, intrinsics.DurationPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (thisV, args) =>
            JsValue.Object(Create(realm, AddDurations(realm, This(realm, thisV, "add"), TemporalBuiltins.Arg(args, 0), negate: false),
                intrinsics.DurationPrototype)));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1, (thisV, args) =>
            JsValue.Object(Create(realm, AddDurations(realm, This(realm, thisV, "subtract"), TemporalBuiltins.Arg(args, 0), negate: true),
                intrinsics.DurationPrototype)));
        IntrinsicHelpers.DefineMethod(realm, proto, "round", 1, (thisV, args) =>
            JsValue.Object(Create(realm, Round(realm, This(realm, thisV, "round"), TemporalBuiltins.Arg(args, 0)),
                intrinsics.DurationPrototype)));
        IntrinsicHelpers.DefineMethod(realm, proto, "total", 1, (thisV, args) =>
            JsValue.Number(Total(realm, This(realm, thisV, "total"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (thisV, args) =>
            JsValue.String(ToStringWithOptions(realm, This(realm, thisV, "toString"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (thisV, _) =>
            JsValue.String(DurationToString(This(realm, thisV, "toJSON"), TimePrecision.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (thisV, _) =>
            JsValue.String(DurationToString(This(realm, thisV, "toLocaleString"), TimePrecision.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "Temporal.Duration cannot be converted to a primitive; use compare"));
    }

    /// <summary>Spec CreateTemporalDuration. RangeError for an invalid duration.</summary>
    public static DurationObject Create(JsRealm realm, DurationRecord value, JsObject prototype)
    {
        RequireValid(realm, value);
        return new DurationObject(prototype, value);
    }

    /// <summary>Spec ToTemporalDuration: a Duration, a duration string or a
    /// property bag. The result is a valid duration.</summary>
    public static DurationRecord ToTemporalDuration(JsRealm realm, JsValue item)
    {
        if (item.IsObject && item.AsObject is DurationObject d)
        {
            return d.Value;
        }

        if (!item.IsObject)
        {
            if (!item.IsString)
            {
                throw TemporalBuiltins.TypeError(realm, "a duration must be a Temporal.Duration, a string or an object");
            }

            if (!TemporalParse.TryParseDuration(item.AsString, out var parsed))
            {
                throw TemporalBuiltins.RangeError(realm, $"'{item.AsString}' is not a valid ISO 8601 duration");
            }

            RequireValid(realm, parsed);
            return parsed;
        }

        var partial = ToPartialDuration(realm, item);
        var record = FromArray([
            partial[9] ?? 0, partial[5] ?? 0, partial[8] ?? 0, partial[0] ?? 0, partial[1] ?? 0,
            partial[4] ?? 0, partial[7] ?? 0, partial[3] ?? 0, partial[2] ?? 0, partial[6] ?? 0,
        ]);
        RequireValid(realm, record);
        return record;
    }

    private static DurationRecord This(JsRealm realm, JsValue thisV, string method)
        => TemporalBuiltins.Require<DurationObject>(realm, thisV, "Temporal.Duration.prototype." + method).Value;

    private static void DefineField(JsRealm realm, JsObject proto, string name, Func<DurationRecord, double> read)
        => TemporalBuiltins.DefineGetter(realm, proto, name, thisV => JsValue.Number(read(This(realm, thisV, name))));

    private static void RequireValid(JsRealm realm, in DurationRecord d)
    {
        if (!TemporalMath.IsValidDuration(d))
        {
            throw TemporalBuiltins.RangeError(realm, "the duration is outside the supported range or mixes signs");
        }
    }

    private static DurationRecord FromArray(ReadOnlySpan<double> f) => new()
    {
        Years = f[0],
        Months = f[1],
        Weeks = f[2],
        Days = f[3],
        Hours = f[4],
        Minutes = f[5],
        Seconds = f[6],
        Milliseconds = f[7],
        Microseconds = f[8],
        Nanoseconds = f[9],
    };

    private static DurationRecord Negate(in DurationRecord d) => FromArray([
        -d.Years + 0.0, -d.Months + 0.0, -d.Weeks + 0.0, -d.Days + 0.0, -d.Hours + 0.0,
        -d.Minutes + 0.0, -d.Seconds + 0.0, -d.Milliseconds + 0.0, -d.Microseconds + 0.0, -d.Nanoseconds + 0.0,
    ]);

    /// <summary>Spec ToTemporalPartialDurationRecord. The result is indexed
    /// in <see cref="s_bagOrder"/> order; null means absent.</summary>
    private static double?[] ToPartialDuration(JsRealm realm, JsValue item)
    {
        if (!item.IsObject)
        {
            throw TemporalBuiltins.TypeError(realm, "a duration-like value must be an object");
        }

        var result = new double?[s_bagOrder.Length];
        var any = false;
        for (var i = 0; i < s_bagOrder.Length; i++)
        {
            var v = AbstractOperations.Get(realm.ActiveVm, item.AsObject, s_bagOrder[i]);
            if (!v.IsUndefined)
            {
                result[i] = TemporalOptions.ToIntegerIfIntegral(realm, v);
                any = true;
            }
        }

        return any ? result : throw TemporalBuiltins.TypeError(realm, "a duration-like object needs at least one duration field");
    }

    /// <summary>Reads <c>relativeTo</c> at the step where spec
    /// GetTemporalRelativeToOption reads it, and throws a TypeError when it is
    /// not undefined.</summary>
    private static void RejectRelativeTo(JsRealm realm, JsObject? options)
    {
        if (options is not null && !AbstractOperations.Get(realm.ActiveVm, options, "relativeTo").IsUndefined)
        {
            throw TemporalBuiltins.NotImplemented(realm, "the relativeTo option");
        }
    }

    private static int Compare(JsRealm realm, JsValue[] args)
    {
        var one = ToTemporalDuration(realm, TemporalBuiltins.Arg(args, 0));
        var two = ToTemporalDuration(realm, TemporalBuiltins.Arg(args, 1));
        var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 2));
        RejectRelativeTo(realm, options);
        if (one == two)
        {
            return 0;
        }

        if (one.Years != 0 || one.Months != 0 || one.Weeks != 0 || two.Years != 0 || two.Months != 0 || two.Weeks != 0)
        {
            throw TemporalBuiltins.RangeError(realm, "comparing durations with years, months or weeks requires relativeTo");
        }

        var a = TemporalMath.ToInternalDurationWith24HourDays(one).TimeNs;
        var b = TemporalMath.ToInternalDurationWith24HourDays(two).TimeNs;
        return a.CompareTo(b) switch
        {
            < 0 => -1,
            > 0 => 1,
            _ => 0,
        };
    }

    /// <summary>Spec AddDurations.</summary>
    private static DurationRecord AddDurations(JsRealm realm, in DurationRecord duration, JsValue otherValue, bool negate)
    {
        var other = ToTemporalDuration(realm, otherValue);
        if (negate)
        {
            other = Negate(other);
        }

        var largestUnit = TemporalMath.LargerOfTwoTemporalUnits(
            TemporalMath.DefaultTemporalLargestUnit(duration), TemporalMath.DefaultTemporalLargestUnit(other));
        if (TemporalMath.IsCalendarUnit(largestUnit))
        {
            throw TemporalBuiltins.RangeError(realm, "adding durations with years, months or weeks requires a relative date");
        }

        var timeNs = TemporalMath.ToInternalDurationWith24HourDays(duration).TimeNs
            + TemporalMath.ToInternalDurationWith24HourDays(other).TimeNs;
        if (BigInteger.Abs(timeNs) >= TemporalMath.MaxTimeDuration)
        {
            throw TemporalBuiltins.RangeError(realm, "the sum of the durations is out of range");
        }

        return FromInternal(realm, new InternalDuration(default, timeNs), largestUnit);
    }

    private static DurationRecord FromInternal(JsRealm realm, in InternalDuration d, TemporalUnit largestUnit)
        => TemporalMath.TryDurationFromInternal(d, largestUnit, out var result)
            ? result
            : throw TemporalBuiltins.RangeError(realm, "the duration is outside the supported range");

    private static BigInteger RoundTimeDuration(JsRealm realm, BigInteger timeNs, long increment, TemporalUnit unit, RoundingMode mode)
        => TemporalMath.TryRoundTimeDuration(timeNs, increment, unit, mode, out var result)
            ? result
            : throw TemporalBuiltins.RangeError(realm, "the rounded duration is out of range");

    /// <summary>Spec Temporal.Duration.prototype.round without relativeTo.</summary>
    private static DurationRecord Round(JsRealm realm, in DurationRecord duration, JsValue roundTo)
    {
        var options = TemporalOptions.GetRoundToOptions(realm, roundTo);
        var largest = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "largestUnit", required: false);
        RejectRelativeTo(realm, options);
        var increment = TemporalOptions.GetRoundingIncrementOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.HalfExpand);
        var smallest = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
        TemporalOptions.ValidateTemporalUnitValue(realm, smallest, TemporalUnitGroup.DateTime, []);
        var smallestUnit = smallest ?? TemporalUnit.Nanosecond;
        var existingLargestUnit = TemporalMath.DefaultTemporalLargestUnit(duration);
        var defaultLargestUnit = TemporalMath.LargerOfTwoTemporalUnits(existingLargestUnit, smallestUnit);
        if (smallest is null && largest is null)
        {
            throw TemporalBuiltins.RangeError(realm, "round requires smallestUnit or largestUnit");
        }

        var largestUnit = largest is null or TemporalUnit.Auto ? defaultLargestUnit : largest.Value;
        if (TemporalMath.LargerOfTwoTemporalUnits(largestUnit, smallestUnit) != largestUnit)
        {
            throw TemporalBuiltins.RangeError(realm, "largestUnit must not be smaller than smallestUnit");
        }

        if (TemporalMath.MaximumRoundingIncrement(smallestUnit) is { } maximum)
        {
            TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, maximum, inclusive: false);
        }

        if (increment > 1 && largestUnit != smallestUnit && TemporalMath.IsDateUnit(smallestUnit))
        {
            throw TemporalBuiltins.RangeError(realm, "roundingIncrement must be 1 when rounding to a date unit with a larger largestUnit");
        }

        if (TemporalMath.IsCalendarUnit(existingLargestUnit) || TemporalMath.IsCalendarUnit(largestUnit)
            || TemporalMath.IsCalendarUnit(smallestUnit))
        {
            throw TemporalBuiltins.RangeError(realm, "rounding a duration to or from years, months or weeks requires relativeTo");
        }

        var timeNs = TemporalMath.ToInternalDurationWith24HourDays(duration).TimeNs;
        InternalDuration rounded;
        if (smallestUnit == TemporalUnit.Day)
        {
            var days = TemporalMath.RoundRationalToIncrement(timeNs, TemporalMath.NsPerDay, increment, mode);
            var date = new DateDuration(0, 0, 0, TemporalMath.ToDouble(days));
            if (BigInteger.Abs(days) * TemporalMath.NsPerDay >= TemporalMath.MaxTimeDuration)
            {
                throw TemporalBuiltins.RangeError(realm, "the rounded duration is out of range");
            }

            rounded = new InternalDuration(date, BigInteger.Zero);
        }
        else
        {
            rounded = new InternalDuration(default, RoundTimeDuration(realm, timeNs, increment, smallestUnit, mode));
        }

        return FromInternal(realm, rounded, largestUnit);
    }

    /// <summary>Spec Temporal.Duration.prototype.total without relativeTo.</summary>
    private static double Total(JsRealm realm, in DurationRecord duration, JsValue totalOf)
    {
        if (totalOf.IsUndefined)
        {
            throw TemporalBuiltins.TypeError(realm, "total requires an argument");
        }

        JsObject? options;
        if (totalOf.IsString)
        {
            options = new JsObject(null);
            options.DefineOwnProperty("unit", PropertyDescriptor.Data(totalOf, writable: true, enumerable: true, configurable: true));
        }
        else
        {
            options = TemporalOptions.GetOptionsObject(realm, totalOf);
        }

        RejectRelativeTo(realm, options);
        var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "unit", required: true);
        TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.DateTime, []);
        var largestUnit = TemporalMath.DefaultTemporalLargestUnit(duration);
        if (TemporalMath.IsCalendarUnit(largestUnit) || TemporalMath.IsCalendarUnit(unit!.Value))
        {
            throw TemporalBuiltins.RangeError(realm, "a total in or from years, months or weeks requires relativeTo");
        }

        return TemporalMath.TotalTimeDuration(TemporalMath.ToInternalDurationWith24HourDays(duration).TimeNs, unit.Value);
    }

    /// <summary>Spec Temporal.Duration.prototype.toString.</summary>
    private static string ToStringWithOptions(JsRealm realm, in DurationRecord duration, JsValue optionsValue)
    {
        var options = TemporalOptions.GetOptionsObject(realm, optionsValue);
        var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.Trunc);
        var smallest = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
        TemporalOptions.ValidateTemporalUnitValue(realm, smallest, TemporalUnitGroup.Time, []);
        if (smallest is TemporalUnit.Hour or TemporalUnit.Minute)
        {
            throw TemporalBuiltins.RangeError(realm, "smallestUnit must be second or smaller");
        }

        var precision = TemporalOptions.ToSecondsStringPrecisionRecord(smallest, digits);
        if (precision.Unit == TemporalUnit.Nanosecond && precision.Increment == 1)
        {
            return DurationToString(duration, precision.Precision);
        }

        var largestUnit = TemporalMath.DefaultTemporalLargestUnit(duration);
        var internalDuration = TemporalMath.ToInternalDuration(duration);
        var timeNs = RoundTimeDuration(realm, internalDuration.TimeNs, precision.Increment, precision.Unit, mode);
        var rounded = FromInternal(realm, internalDuration with { TimeNs = timeNs },
            TemporalMath.LargerOfTwoTemporalUnits(largestUnit, TemporalUnit.Second));
        return DurationToString(rounded, precision.Precision);
    }

    /// <summary>Spec TemporalDurationToString.</summary>
    private static string DurationToString(in DurationRecord d, TimePrecision precision)
    {
        var sb = new System.Text.StringBuilder(TemporalMath.DurationSign(d) < 0 ? "-P" : "P");
        AppendUnit(sb, d.Years, 'Y');
        AppendUnit(sb, d.Months, 'M');
        AppendUnit(sb, d.Weeks, 'W');
        AppendUnit(sb, d.Days, 'D');
        var time = new System.Text.StringBuilder();
        AppendUnit(time, d.Hours, 'H');
        AppendUnit(time, d.Minutes, 'M');
        var zeroMinutesAndHigher = d.Years == 0 && d.Months == 0 && d.Weeks == 0 && d.Days == 0 && d.Hours == 0 && d.Minutes == 0;
        var secondsNs = BigInteger.Abs(TemporalMath.TimeDurationFromComponents(0, 0, d.Seconds, d.Milliseconds, d.Microseconds, d.Nanoseconds));
        if (!secondsNs.IsZero || zeroMinutesAndHigher || precision is not TimePrecision.AutoPrecision)
        {
            var seconds = BigInteger.DivRem(secondsNs, TemporalMath.NsPerSecond, out var subSecond);
            time.Append(seconds.ToString(CultureInfo.InvariantCulture))
                .Append(TemporalFormat.FormatFractionalSeconds((int)subSecond, precision))
                .Append('S');
        }

        if (time.Length > 0)
        {
            sb.Append('T').Append(time);
        }

        return sb.ToString();
    }

    private static void AppendUnit(System.Text.StringBuilder sb, double value, char designator)
    {
        if (value != 0)
        {
            sb.Append(new BigInteger(Math.Abs(value)).ToString(CultureInfo.InvariantCulture)).Append(designator);
        }
    }
}
