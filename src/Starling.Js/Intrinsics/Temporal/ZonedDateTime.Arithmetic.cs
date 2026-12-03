// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Temporal.ZonedDateTime, part B: <c>add</c>, <c>subtract</c>,
/// <c>until</c>, <c>since</c>, <c>round</c>, <c>startOfDay</c>,
/// <c>hoursInDay</c> and <c>getTimeZoneTransition</c>.</summary>
internal static partial class TemporalZonedDateTime
{
    /// <summary>Defines the part B members on the prototype.</summary>
    private static void InstallArithmetic(JsRealm realm, JsObject prototype)
    {
        TemporalBuiltins.DefineGetter(realm, prototype, "hoursInDay",
            t => JsValue.Number(HoursInDay(realm, Receiver(realm, t, "hoursInDay"))));
        IntrinsicHelpers.DefineMethod(realm, prototype, "add", 1, (t, args) =>
            JsValue.Object(AddDuration(realm, Receiver(realm, t, "add"), TemporalBuiltins.Arg(args, 0),
                TemporalBuiltins.Arg(args, 1), subtract: false)));
        IntrinsicHelpers.DefineMethod(realm, prototype, "subtract", 1, (t, args) =>
            JsValue.Object(AddDuration(realm, Receiver(realm, t, "subtract"), TemporalBuiltins.Arg(args, 0),
                TemporalBuiltins.Arg(args, 1), subtract: true)));
        IntrinsicHelpers.DefineMethod(realm, prototype, "until", 1, (t, args) =>
            JsValue.Object(Difference(realm, since: false, Receiver(realm, t, "until"), TemporalBuiltins.Arg(args, 0),
                TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, prototype, "since", 1, (t, args) =>
            JsValue.Object(Difference(realm, since: true, Receiver(realm, t, "since"), TemporalBuiltins.Arg(args, 0),
                TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, prototype, "round", 1, (t, args) =>
            JsValue.Object(Round(realm, Receiver(realm, t, "round"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, prototype, "startOfDay", 0, (t, _) =>
        {
            var zdt = Receiver(realm, t, "startOfDay");
            var date = TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs).Date;
            return JsValue.Object(WithEpochNs(realm, zdt, TemporalTimeZone.GetStartOfDay(realm, zdt.TimeZone, date)));
        });
        IntrinsicHelpers.DefineMethod(realm, prototype, "getTimeZoneTransition", 1, (t, args) =>
            GetTimeZoneTransition(realm, Receiver(realm, t, "getTimeZoneTransition"), TemporalBuiltins.Arg(args, 0)));
    }

    private static ZonedDateTimeObject Receiver(JsRealm realm, JsValue thisV, string method)
        => TemporalBuiltins.Require<ZonedDateTimeObject>(realm, thisV, "Temporal.ZonedDateTime.prototype." + method);

    /// <summary>A ZonedDateTime with the time zone and calendar of <paramref name="zdt"/>.</summary>
    private static ZonedDateTimeObject WithEpochNs(JsRealm realm, ZonedDateTimeObject zdt, BigInteger epochNs)
        => Create(realm, epochNs, zdt.TimeZone, zdt.Calendar, TemporalIntrinsics.For(realm).ZonedDateTimePrototype);

    /// <summary>Spec AddZonedDateTime: calendar units are added to the wall
    /// date, then the time part is added as exact time.</summary>
    public static BigInteger AddZonedDateTime(JsRealm realm, BigInteger epochNs, TimeZoneId timeZone, string calendar,
        InternalDuration duration, Overflow overflow)
    {
        if (TemporalMath.DateDurationSign(duration.Date) == 0)
        {
            return AddInstant(realm, epochNs, duration.TimeNs);
        }

        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(timeZone, epochNs);
        var addedDate = TemporalCalendar.CalendarDateAdd(realm, calendar, dateTime.Date, duration.Date, overflow);
        var intermediate = new IsoDateTime(addedDate, dateTime.Time);
        if (!TemporalMath.IsoDateTimeWithinLimits(intermediate))
        {
            throw TemporalBuiltins.RangeError(realm, "date-time is outside the representable range");
        }

        var intermediateNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, intermediate, Disambiguation.Compatible);
        return AddInstant(realm, intermediateNs, duration.TimeNs);
    }

    /// <summary>Spec DifferenceZonedDateTime. <paramref name="largestUnit"/>
    /// is a date unit, and both instants are in <paramref name="timeZone"/>.</summary>
    public static InternalDuration DifferenceZonedDateTime(JsRealm realm, BigInteger ns1, BigInteger ns2, TimeZoneId timeZone,
        string calendar, TemporalUnit largestUnit)
    {
        if (ns1 == ns2)
        {
            return new InternalDuration(default, BigInteger.Zero);
        }

        var start = TemporalTimeZone.GetIsoDateTimeFor(timeZone, ns1);
        var end = TemporalTimeZone.GetIsoDateTimeFor(timeZone, ns2);
        if (start.Date == end.Date)
        {
            return new InternalDuration(default, ns2 - ns1);
        }

        var sign = ns2 < ns1 ? -1 : 1;
        var maxDayCorrection = sign == 1 ? 2 : 1;
        var dayCorrection = 0;
        if (Math.Sign(TemporalMath.DifferenceTime(start.Time, end.Time)) == -sign)
        {
            dayCorrection++;
        }

        // A day correction of two covers a wall time that a transition
        // skipped on the end date; the spec asserts that the loop succeeds.
        IsoDate intermediateDate;
        BigInteger timeNs;
        while (true)
        {
            intermediateDate = TemporalMath.BalanceIsoDate(end.Date.Year, end.Date.Month, end.Date.Day - ((double)dayCorrection * sign));
            var intermediateNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone,
                new IsoDateTime(intermediateDate, start.Time), Disambiguation.Compatible);
            timeNs = ns2 - intermediateNs;
            dayCorrection++;
            if (sign != -timeNs.Sign || dayCorrection > maxDayCorrection)
            {
                break;
            }
        }

        var dateLargestUnit = TemporalMath.LargerOfTwoTemporalUnits(largestUnit, TemporalUnit.Day);
        var dateDifference = TemporalCalendar.CalendarDateUntil(calendar, start.Date, intermediateDate, dateLargestUnit);
        return new InternalDuration(dateDifference, timeNs);
    }

    /// <summary>Spec DifferenceZonedDateTimeWithRounding.</summary>
    public static InternalDuration DifferenceZonedDateTimeWithRounding(JsRealm realm, BigInteger ns1, BigInteger ns2,
        TimeZoneId timeZone, string calendar, TemporalUnit largestUnit, long increment, TemporalUnit smallestUnit,
        RoundingMode mode)
    {
        if (!TemporalMath.IsDateUnit(largestUnit))
        {
            return DifferenceInstant(realm, ns1, ns2, increment, smallestUnit, mode);
        }

        var difference = DifferenceZonedDateTime(realm, ns1, ns2, timeZone, calendar, largestUnit);
        if (smallestUnit == TemporalUnit.Nanosecond && increment == 1)
        {
            return difference;
        }

        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(timeZone, ns1);
        return TemporalDifference.RoundRelativeDuration(realm, difference, ns1, ns2, dateTime, timeZone, calendar, largestUnit,
            increment, smallestUnit, mode);
    }

    /// <summary>Spec DifferenceZonedDateTimeWithTotal: the difference as a
    /// Number of <paramref name="unit"/>.</summary>
    public static double DifferenceZonedDateTimeWithTotal(JsRealm realm, BigInteger ns1, BigInteger ns2, TimeZoneId timeZone,
        string calendar, TemporalUnit unit)
    {
        if (!TemporalMath.IsDateUnit(unit))
        {
            return TemporalMath.TotalTimeDuration(ns2 - ns1, unit);
        }

        var difference = DifferenceZonedDateTime(realm, ns1, ns2, timeZone, calendar, unit);
        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(timeZone, ns1);
        return TemporalDifference.TotalRelativeDuration(realm, difference, ns1, ns2, dateTime, timeZone, calendar, unit);
    }

    /// <summary>Spec DifferenceInstant.</summary>
    private static InternalDuration DifferenceInstant(JsRealm realm, BigInteger ns1, BigInteger ns2, long increment,
        TemporalUnit smallestUnit, RoundingMode mode)
        => TemporalMath.TryRoundTimeDuration(ns2 - ns1, increment, smallestUnit, mode, out var timeNs)
            ? new InternalDuration(default, timeNs)
            : throw TemporalBuiltins.RangeError(realm, "duration is outside the representable range");

    /// <summary>Spec AddInstant: RangeError outside the instant limits.</summary>
    private static BigInteger AddInstant(JsRealm realm, BigInteger epochNs, BigInteger timeNs)
    {
        var result = epochNs + timeNs;
        return TemporalMath.IsValidEpochNanoseconds(result)
            ? result
            : throw TemporalBuiltins.RangeError(realm, "instant is outside the representable range");
    }

    /// <summary>Spec AddDurationToZonedDateTime.</summary>
    private static ZonedDateTimeObject AddDuration(JsRealm realm, ZonedDateTimeObject zdt, JsValue durationLike,
        JsValue optionsArg, bool subtract)
    {
        var duration = TemporalMath.ToInternalDuration(TemporalDuration.ToTemporalDuration(realm, durationLike));
        if (subtract)
        {
            var d = duration.Date;
            duration = new InternalDuration(new DateDuration(0 - d.Years, 0 - d.Months, 0 - d.Weeks, 0 - d.Days), -duration.TimeNs);
        }

        var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, optionsArg));
        var epochNs = AddZonedDateTime(realm, zdt.EpochNs, zdt.TimeZone, zdt.Calendar, duration, overflow);
        return WithEpochNs(realm, zdt, epochNs);
    }

    /// <summary>Spec DifferenceTemporalZonedDateTime.</summary>
    private static DurationObject Difference(JsRealm realm, bool since, ZonedDateTimeObject zdt, JsValue otherLike,
        JsValue optionsArg)
    {
        var other = ToTemporalZonedDateTime(realm, otherLike, JsValue.Undefined);
        if (zdt.Calendar != other.Calendar)
        {
            throw TemporalBuiltins.RangeError(realm, "cannot compute a difference between dates of different calendars");
        }

        var options = TemporalOptions.GetOptionsObject(realm, optionsArg);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, options, TemporalUnitGroup.DateTime, [],
            TemporalUnit.Nanosecond, TemporalUnit.Hour);
        InternalDuration duration;
        TemporalUnit resultLargestUnit;
        if (!TemporalMath.IsDateUnit(settings.LargestUnit))
        {
            duration = DifferenceInstant(realm, zdt.EpochNs, other.EpochNs, settings.RoundingIncrement, settings.SmallestUnit,
                settings.RoundingMode);
            resultLargestUnit = settings.LargestUnit;
        }
        else
        {
            if (!TemporalTimeZone.TimeZoneEquals(zdt.TimeZone, other.TimeZone))
            {
                throw TemporalBuiltins.RangeError(realm,
                    "a difference in calendar units needs both ZonedDateTimes in the same time zone");
            }

            if (zdt.EpochNs == other.EpochNs)
            {
                return TemporalDuration.Create(realm, default, TemporalIntrinsics.For(realm).DurationPrototype);
            }

            duration = DifferenceZonedDateTimeWithRounding(realm, zdt.EpochNs, other.EpochNs, zdt.TimeZone, zdt.Calendar,
                settings.LargestUnit, settings.RoundingIncrement, settings.SmallestUnit, settings.RoundingMode);
            resultLargestUnit = TemporalUnit.Hour;
        }

        if (!TemporalMath.TryDurationFromInternal(duration, resultLargestUnit, out var result))
        {
            throw TemporalBuiltins.RangeError(realm, "duration is outside the representable range");
        }

        return TemporalDuration.Create(realm, since ? Negate(result) : result, TemporalIntrinsics.For(realm).DurationPrototype);
    }

    /// <summary>Spec CreateNegatedTemporalDuration, on the record.</summary>
    private static DurationRecord Negate(in DurationRecord d) => new()
    {
        Years = 0 - d.Years,
        Months = 0 - d.Months,
        Weeks = 0 - d.Weeks,
        Days = 0 - d.Days,
        Hours = 0 - d.Hours,
        Minutes = 0 - d.Minutes,
        Seconds = 0 - d.Seconds,
        Milliseconds = 0 - d.Milliseconds,
        Microseconds = 0 - d.Microseconds,
        Nanoseconds = 0 - d.Nanoseconds,
    };

    /// <summary>Spec Temporal.ZonedDateTime.prototype.round.</summary>
    private static ZonedDateTimeObject Round(JsRealm realm, ZonedDateTimeObject zdt, JsValue roundTo)
    {
        var options = TemporalOptions.GetRoundToOptions(realm, roundTo);
        var increment = TemporalOptions.GetRoundingIncrementOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.HalfExpand);
        var smallest = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: true);
        TemporalOptions.ValidateTemporalUnitValue(realm, smallest, TemporalUnitGroup.Time, [TemporalUnit.Day]);
        var smallestUnit = smallest!.Value;
        if (smallestUnit == TemporalUnit.Day)
        {
            TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, 1, inclusive: true);
        }
        else
        {
            TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment,
                TemporalMath.MaximumRoundingIncrement(smallestUnit)!.Value, inclusive: false);
        }

        if (smallestUnit == TemporalUnit.Nanosecond && increment == 1)
        {
            return WithEpochNs(realm, zdt, zdt.EpochNs);
        }

        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs);
        BigInteger epochNs;
        if (smallestUnit == TemporalUnit.Day)
        {
            var startNs = TemporalTimeZone.GetStartOfDay(realm, zdt.TimeZone, dateTime.Date);
            var nextDate = TemporalMath.BalanceIsoDate(dateTime.Date.Year, dateTime.Date.Month, dateTime.Date.Day + 1);
            var endNs = TemporalTimeZone.GetStartOfDay(realm, zdt.TimeZone, nextDate);
            var roundedDayNs = TemporalMath.RoundNumberToIncrement(zdt.EpochNs - startNs, endNs - startNs, mode);
            epochNs = startNs + roundedDayNs;
        }
        else
        {
            var (days, time) = TemporalMath.RoundTime(dateTime.Time, increment, smallestUnit, mode);
            var date = TemporalMath.BalanceIsoDate(dateTime.Date.Year, dateTime.Date.Month, dateTime.Date.Day + (double)days);
            var offsetNs = TemporalTimeZone.GetOffsetNanosecondsFor(zdt.TimeZone, zdt.EpochNs);
            epochNs = TemporalTimeZone.InterpretIsoDateTimeOffset(realm, date, time, OffsetBehaviour.Option, offsetNs,
                zdt.TimeZone, Disambiguation.Compatible, OffsetOption.Prefer, matchExactly: true);
        }

        return WithEpochNs(realm, zdt, epochNs);
    }

    /// <summary>Spec get Temporal.ZonedDateTime.prototype.hoursInDay.</summary>
    private static double HoursInDay(JsRealm realm, ZonedDateTimeObject zdt)
    {
        var today = TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs).Date;
        var tomorrow = TemporalMath.BalanceIsoDate(today.Year, today.Month, today.Day + 1);
        var todayNs = TemporalTimeZone.GetStartOfDay(realm, zdt.TimeZone, today);
        var tomorrowNs = TemporalTimeZone.GetStartOfDay(realm, zdt.TimeZone, tomorrow);
        return TemporalMath.TotalTimeDuration(tomorrowNs - todayNs, TemporalUnit.Hour);
    }

    /// <summary>Spec Temporal.ZonedDateTime.prototype.getTimeZoneTransition.</summary>
    private static JsValue GetTimeZoneTransition(JsRealm realm, ZonedDateTimeObject zdt, JsValue directionParam)
    {
        if (directionParam.IsUndefined)
        {
            throw TemporalBuiltins.TypeError(realm, "getTimeZoneTransition requires a direction");
        }

        JsObject? options;
        if (directionParam.IsString)
        {
            options = new JsObject(null);
            options.DefineOwnProperty("direction",
                PropertyDescriptor.Data(directionParam, writable: true, enumerable: true, configurable: true));
        }
        else
        {
            options = TemporalOptions.GetOptionsObject(realm, directionParam);
        }

        var next = TemporalOptions.GetDirectionOption(realm, options);
        var transition = next
            ? TemporalTimeZone.GetNextTransition(zdt.TimeZone, zdt.EpochNs)
            : TemporalTimeZone.GetPreviousTransition(zdt.TimeZone, zdt.EpochNs);
        return transition is { } epochNs
            ? JsValue.Object(WithEpochNs(realm, zdt, epochNs))
            : JsValue.Null;
    }
}
