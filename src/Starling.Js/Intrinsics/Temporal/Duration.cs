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

    /// <summary>Spec GetTemporalRelativeToOption result: a plain date or a
    /// zoned date-time. Null stands for an undefined <c>relativeTo</c>.</summary>
    private abstract record RelativeTo
    {
        private RelativeTo()
        {
        }

        public sealed record Plain(IsoDate Date, string Calendar) : RelativeTo;

        public sealed record Zoned(BigInteger EpochNs, TimeZoneId TimeZone, string Calendar) : RelativeTo;
    }

    /// <summary>Spec GetTemporalRelativeToOption.</summary>
    private static RelativeTo? GetRelativeTo(JsRealm realm, JsObject? options)
    {
        var value = options is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, options, "relativeTo");
        if (value.IsUndefined)
        {
            return null;
        }

        var offsetBehaviour = OffsetBehaviour.Option;
        var matchExactly = true;
        TimeZoneId? timeZone;
        string? offsetString;
        string calendar;
        IsoDate isoDate;
        IsoTime? time;
        if (value.IsObject)
        {
            switch (value.AsObject)
            {
                case ZonedDateTimeObject zoned:
                    return new RelativeTo.Zoned(zoned.EpochNs, zoned.TimeZone, zoned.Calendar);
                case PlainDateObject date:
                    return new RelativeTo.Plain(date.Date, date.Calendar);
                case PlainDateTimeObject dateTime:
                    return new RelativeTo.Plain(dateTime.DateTime.Date, dateTime.Calendar);
            }

            var bag = value.AsObject;
            calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, bag);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, bag, TemporalFieldNames.Date,
                TemporalFieldNames.Time | TemporalFieldNames.Offset | TemporalFieldNames.TimeZone, TemporalFieldNames.None, partial: false);
            isoDate = TemporalCalendar.CalendarDateFromFields(realm, calendar, fields, Overflow.Constrain);
            TemporalMath.TryRegulateTime(fields.Hour ?? 0, fields.Minute ?? 0, fields.Second ?? 0, fields.Millisecond ?? 0,
                fields.Microsecond ?? 0, fields.Nanosecond ?? 0, Overflow.Constrain, out var bagTime);
            time = bagTime;
            timeZone = fields.TimeZone;
            offsetString = fields.Offset;
            if (offsetString is null)
            {
                offsetBehaviour = OffsetBehaviour.Wall;
            }
        }
        else
        {
            if (!value.IsString)
            {
                throw TemporalBuiltins.TypeError(realm, "relativeTo must be a Temporal object, a property bag or a string");
            }

            if (!TemporalParse.TryParseIsoDateTime(value.AsString, IsoStringFormats.ZonedDateTime | IsoStringFormats.DateTime, out var parsed))
            {
                throw TemporalBuiltins.RangeError(realm, $"'{value.AsString}' is not a valid relativeTo string");
            }

            offsetString = (parsed.UtcOffset as ParsedUtcOffset.Numeric)?.Text;
            timeZone = parsed.TimeZoneAnnotation is { } annotation
                ? TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, JsValue.String(annotation))
                : null;
            if (timeZone is not null)
            {
                if (parsed.UtcOffset is ParsedUtcOffset.UtcDesignator)
                {
                    offsetBehaviour = OffsetBehaviour.Exact;
                }
                else if (offsetString is null)
                {
                    offsetBehaviour = OffsetBehaviour.Wall;
                }

                matchExactly = offsetString is not null && HasSubMinutePart(offsetString);
            }

            if (!TemporalCalendar.TryCanonicalizeCalendar(parsed.Calendar ?? TemporalCalendar.Iso8601, out calendar))
            {
                throw TemporalBuiltins.RangeError(realm, $"{parsed.Calendar} is not a supported calendar");
            }

            isoDate = new IsoDate(parsed.Year!.Value, parsed.Month, parsed.Day);
            time = parsed.Time;
        }

        if (timeZone is null)
        {
            return TemporalMath.IsoDateWithinLimits(isoDate)
                ? new RelativeTo.Plain(isoDate, calendar)
                : throw TemporalBuiltins.RangeError(realm, "relativeTo is outside the supported range");
        }

        long offsetNs = 0;
        if (offsetBehaviour == OffsetBehaviour.Option && !TemporalParse.TryParseDateTimeUtcOffset(offsetString!, out offsetNs))
        {
            throw TemporalBuiltins.RangeError(realm, $"{offsetString} is not a valid UTC offset");
        }

        var epochNs = TemporalTimeZone.InterpretIsoDateTimeOffset(realm, isoDate, time, offsetBehaviour, offsetNs, timeZone,
            Disambiguation.Compatible, OffsetOption.Reject, matchExactly);
        return new RelativeTo.Zoned(epochNs, timeZone, calendar);
    }

    /// <summary>True when a UTC offset string has a seconds part, which the
    /// spec reads as more than one MinuteSecond parse node.</summary>
    private static bool HasSubMinutePart(string offsetString)
    {
        var digits = 0;
        foreach (var c in offsetString)
        {
            if (c is '.' or ',')
            {
                break;
            }

            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
        }

        return digits > 4;
    }

    /// <summary>Spec DateDurationDays.</summary>
    private static double DateDurationDays(JsRealm realm, DateDuration date, RelativeTo.Plain relativeTo)
    {
        var yearsMonthsWeeks = date with { Days = 0 };
        if (TemporalMath.DateDurationSign(yearsMonthsWeeks) == 0)
        {
            return date.Days;
        }

        var later = TemporalCalendar.CalendarDateAdd(realm, relativeTo.Calendar, relativeTo.Date, yearsMonthsWeeks, Overflow.Constrain);
        var start = relativeTo.Date;
        return date.Days + (TemporalMath.IsoDateToEpochDays(later.Year, later.Month, later.Day)
            - TemporalMath.IsoDateToEpochDays(start.Year, start.Month, start.Day));
    }

    /// <summary>The ISO date-time and the end ISO date-time of
    /// <paramref name="duration"/> from midnight of <paramref name="relativeTo"/>,
    /// as Temporal.Duration.prototype.round and total compute them.</summary>
    private static (IsoDateTime Start, IsoDateTime End) RelativeSpan(JsRealm realm, in DurationRecord duration, RelativeTo.Plain relativeTo)
    {
        var internalDuration = TemporalMath.ToInternalDurationWith24HourDays(duration);
        var (days, time) = TemporalMath.AddTimeDurationToTime(IsoTime.Midnight, internalDuration.TimeNs);
        var dateDuration = internalDuration.Date with { Days = internalDuration.Date.Days + days };
        var targetDate = TemporalCalendar.CalendarDateAdd(realm, relativeTo.Calendar, relativeTo.Date, dateDuration, Overflow.Constrain);
        return (new IsoDateTime(relativeTo.Date, IsoTime.Midnight), new IsoDateTime(targetDate, time));
    }

    /// <summary>Spec DifferencePlainDateTimeWithTotal.</summary>
    private static double DifferencePlainDateTimeWithTotal(JsRealm realm, IsoDateTime one, IsoDateTime two, string calendar, TemporalUnit unit)
    {
        if (TemporalMath.CompareIsoDateTime(one, two) == 0)
        {
            return 0;
        }

        if (!TemporalMath.IsoDateTimeWithinLimits(one) || !TemporalMath.IsoDateTimeWithinLimits(two))
        {
            throw TemporalBuiltins.RangeError(realm, "date-time is outside the supported range");
        }

        var diff = TemporalDifference.DifferenceIsoDateTime(one, two, calendar, unit);
        if (unit == TemporalUnit.Nanosecond)
        {
            return TemporalMath.ToDouble(diff.TimeNs);
        }

        return TemporalDifference.TotalRelativeDuration(realm, diff, TemporalMath.GetUtcEpochNanoseconds(one),
            TemporalMath.GetUtcEpochNanoseconds(two), one, null, calendar, unit);
    }

    private static int Compare(JsRealm realm, JsValue[] args)
    {
        var one = ToTemporalDuration(realm, TemporalBuiltins.Arg(args, 0));
        var two = ToTemporalDuration(realm, TemporalBuiltins.Arg(args, 1));
        var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 2));
        var relativeTo = GetRelativeTo(realm, options);
        if (one == two)
        {
            return 0;
        }

        var largestUnit1 = TemporalMath.DefaultTemporalLargestUnit(one);
        var largestUnit2 = TemporalMath.DefaultTemporalLargestUnit(two);
        var duration1 = TemporalMath.ToInternalDuration(one);
        var duration2 = TemporalMath.ToInternalDuration(two);
        if (relativeTo is RelativeTo.Zoned zoned && (TemporalMath.IsDateUnit(largestUnit1) || TemporalMath.IsDateUnit(largestUnit2)))
        {
            var after1 = TemporalZonedDateTime.AddZonedDateTime(realm, zoned.EpochNs, zoned.TimeZone, zoned.Calendar, duration1,
                Overflow.Constrain);
            var after2 = TemporalZonedDateTime.AddZonedDateTime(realm, zoned.EpochNs, zoned.TimeZone, zoned.Calendar, duration2,
                Overflow.Constrain);
            return after1.CompareTo(after2) switch
            {
                < 0 => -1,
                > 0 => 1,
                _ => 0,
            };
        }

        double days1 = one.Days;
        double days2 = two.Days;
        if (TemporalMath.IsCalendarUnit(largestUnit1) || TemporalMath.IsCalendarUnit(largestUnit2))
        {
            if (relativeTo is not RelativeTo.Plain plain)
            {
                throw TemporalBuiltins.RangeError(realm, "comparing durations with years, months or weeks requires relativeTo");
            }

            days1 = DateDurationDays(realm, duration1.Date, plain);
            days2 = DateDurationDays(realm, duration2.Date, plain);
        }

        var a = duration1.TimeNs + (new BigInteger(days1) * TemporalMath.NsPerDay);
        var b = duration2.TimeNs + (new BigInteger(days2) * TemporalMath.NsPerDay);
        if (BigInteger.Abs(a) >= TemporalMath.MaxTimeDuration || BigInteger.Abs(b) >= TemporalMath.MaxTimeDuration)
        {
            throw TemporalBuiltins.RangeError(realm, "the duration is too long to compare");
        }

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

    /// <summary>Spec Temporal.Duration.prototype.round.</summary>
    private static DurationRecord Round(JsRealm realm, in DurationRecord duration, JsValue roundTo)
    {
        var options = TemporalOptions.GetRoundToOptions(realm, roundTo);
        var largest = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "largestUnit", required: false);
        var relativeTo = GetRelativeTo(realm, options);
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

        if (relativeTo is RelativeTo.Zoned zoned)
        {
            var targetEpochNs = TemporalZonedDateTime.AddZonedDateTime(realm, zoned.EpochNs, zoned.TimeZone, zoned.Calendar,
                TemporalMath.ToInternalDuration(duration), Overflow.Constrain);
            var zonedDifference = TemporalZonedDateTime.DifferenceZonedDateTimeWithRounding(realm, zoned.EpochNs, targetEpochNs,
                zoned.TimeZone, zoned.Calendar, largestUnit, increment, smallestUnit, mode);
            return FromInternal(realm, zonedDifference, TemporalMath.IsDateUnit(largestUnit) ? TemporalUnit.Hour : largestUnit);
        }

        if (relativeTo is RelativeTo.Plain plain)
        {
            var (start, end) = RelativeSpan(realm, duration, plain);
            var difference = TemporalDifference.DifferencePlainDateTimeWithRounding(realm, start, end, plain.Calendar, largestUnit,
                increment, smallestUnit, mode);
            return FromInternal(realm, difference, largestUnit);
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

    /// <summary>Spec Temporal.Duration.prototype.total.</summary>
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

        var relativeTo = GetRelativeTo(realm, options);
        var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "unit", required: true);
        TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.DateTime, []);
        if (relativeTo is RelativeTo.Zoned zoned)
        {
            var targetEpochNs = TemporalZonedDateTime.AddZonedDateTime(realm, zoned.EpochNs, zoned.TimeZone, zoned.Calendar,
                TemporalMath.ToInternalDuration(duration), Overflow.Constrain);
            return TemporalZonedDateTime.DifferenceZonedDateTimeWithTotal(realm, zoned.EpochNs, targetEpochNs, zoned.TimeZone,
                zoned.Calendar, unit!.Value);
        }

        if (relativeTo is RelativeTo.Plain plain)
        {
            var (start, end) = RelativeSpan(realm, duration, plain);
            return DifferencePlainDateTimeWithTotal(realm, start, end, plain.Calendar, unit!.Value);
        }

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
