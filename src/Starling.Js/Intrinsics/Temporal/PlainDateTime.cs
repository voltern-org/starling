// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainDateTimeObject(JsObject prototype, IsoDateTime dateTime, string calendar) : JsObject(prototype)
{
    public IsoDateTime DateTime { get; } = dateTime;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainDateTime (Temporal §5).</summary>
internal static class TemporalPlainDateTime
{
    private const string Name = "Temporal.PlainDateTime";

    private const TemporalFieldNames DateFields = TemporalFieldNames.Year | TemporalFieldNames.Month
        | TemporalFieldNames.MonthCode | TemporalFieldNames.Day;

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "PlainDateTime", 3, (newTarget, args) =>
        {
            Span<double> f = stackalloc double[9];
            for (var i = 0; i < f.Length; i++)
            {
                var a = TemporalBuiltins.Arg(args, i);
                f[i] = i >= 3 && a.IsUndefined ? 0 : TemporalOptions.ToIntegerWithTruncation(realm, a);
            }

            var calendarArg = TemporalBuiltins.Arg(args, 9);
            var calendar = TemporalCalendar.Iso8601;
            if (!calendarArg.IsUndefined)
            {
                if (!calendarArg.IsString)
                {
                    throw TemporalBuiltins.TypeError(realm, "calendar must be a string");
                }

                if (!TemporalCalendar.TryCanonicalizeCalendar(calendarArg.AsString, out calendar))
                {
                    throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {calendarArg.AsString}");
                }
            }

            if (!TemporalMath.IsValidIsoDate(f[0], f[1], f[2]))
            {
                throw TemporalBuiltins.RangeError(realm, "date is not valid");
            }

            if (!TemporalMath.IsValidTime(f[3], f[4], f[5], f[6], f[7], f[8]))
            {
                throw TemporalBuiltins.RangeError(realm, "time is not valid");
            }

            var dateTime = new IsoDateTime(new IsoDate((int)f[0], (int)f[1], (int)f[2]), new IsoTime
            {
                Hour = (int)f[3],
                Minute = (int)f[4],
                Second = (int)f[5],
                Millisecond = (int)f[6],
                Microsecond = (int)f[7],
                Nanosecond = (int)f[8],
            });
            if (!TemporalMath.IsoDateTimeWithinLimits(dateTime))
            {
                throw TemporalBuiltins.RangeError(realm, "date-time is outside the supported range");
            }

            var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.PlainDateTimePrototype,
                r => TemporalIntrinsics.For(r).PlainDateTimePrototype);
            return JsValue.Object(Create(realm, dateTime, calendar, instProto));
        }, out var proto);
        intrinsics.PlainDateTimePrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(ToTemporalDateTime(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalDateTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            var two = ToTemporalDateTime(realm, TemporalBuiltins.Arg(args, 1), JsValue.Undefined);
            return JsValue.Number(TemporalMath.CompareIsoDateTime(one.DateTime, two.DateTime));
        });

        InstallGetters(realm, proto);

        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (t, args) =>
        {
            var dt = This(realm, t, "with");
            var like = TemporalBuiltins.Arg(args, 0);
            if (!like.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "with() requires an object");
            }

            TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
            var fields = TemporalCalendar.IsoDateToFields(dt.Calendar, dt.DateTime.Date, DateFields) with
            {
                Hour = dt.DateTime.Time.Hour,
                Minute = dt.DateTime.Time.Minute,
                Second = dt.DateTime.Time.Second,
                Millisecond = dt.DateTime.Time.Millisecond,
                Microsecond = dt.DateTime.Time.Microsecond,
                Nanosecond = dt.DateTime.Time.Nanosecond,
            };
            var partial = TemporalOptions.PrepareCalendarFields(realm, dt.Calendar, like.AsObject, DateFields,
                TemporalFieldNames.Time, TemporalFieldNames.None, partial: true);
            fields = TemporalCalendar.CalendarMergeFields(dt.Calendar, fields, partial);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1)));
            return JsValue.Object(Create(realm, InterpretFields(realm, dt.Calendar, fields, overflow), dt.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "withPlainTime", 0, (t, args) =>
        {
            var dt = This(realm, t, "withPlainTime");
            var timeLike = TemporalBuiltins.Arg(args, 0);
            var time = timeLike.IsUndefined ? IsoTime.Midnight : TemporalPlainTime.ToTemporalTime(realm, timeLike, JsValue.Undefined);
            return JsValue.Object(Create(realm, dt.DateTime with { Time = time }, dt.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "withCalendar", 1, (t, args) =>
        {
            var dt = This(realm, t, "withCalendar");
            var calendar = TemporalCalendar.ToTemporalCalendarIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(Create(realm, dt.DateTime, calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "add"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1), subtract: false));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "subtract"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1), subtract: true));
        IntrinsicHelpers.DefineMethod(realm, proto, "until", 1, (t, args) =>
            Difference(realm, since: false, This(realm, t, "until"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "since", 1, (t, args) =>
            Difference(realm, since: true, This(realm, t, "since"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "round", 1, (t, args) =>
        {
            var dt = This(realm, t, "round");
            var roundTo = TemporalOptions.GetRoundToOptions(realm, TemporalBuiltins.Arg(args, 0));
            var increment = TemporalOptions.GetRoundingIncrementOption(realm, roundTo);
            var mode = TemporalOptions.GetRoundingModeOption(realm, roundTo, RoundingMode.HalfExpand);
            var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, roundTo, "smallestUnit", required: true)!.Value;
            TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.Time, [TemporalUnit.Day]);
            if (unit == TemporalUnit.Day)
            {
                TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, 1, inclusive: true);
            }
            else
            {
                TemporalOptions.ValidateTemporalRoundingIncrement(realm, increment, TemporalMath.MaximumRoundingIncrement(unit)!.Value, inclusive: false);
            }

            if (unit == TemporalUnit.Nanosecond && increment == 1)
            {
                return JsValue.Object(Create(realm, dt.DateTime, dt.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
            }

            return JsValue.Object(Create(realm, RoundIsoDateTime(dt.DateTime, increment, unit, mode), dt.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (t, args) =>
        {
            var dt = This(realm, t, "equals");
            var other = ToTemporalDateTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            return JsValue.Boolean(dt.DateTime == other.DateTime && dt.Calendar == other.Calendar);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (t, args) =>
        {
            var dt = This(realm, t, "toString");
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 0));
            var showCalendar = TemporalOptions.GetTemporalShowCalendarNameOption(realm, options);
            var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, options);
            var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.Trunc);
            var unit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
            TemporalOptions.ValidateTemporalUnitValue(realm, unit, TemporalUnitGroup.Time, []);
            if (unit == TemporalUnit.Hour)
            {
                throw TemporalBuiltins.RangeError(realm, "smallestUnit must not be hour");
            }

            var precision = TemporalOptions.ToSecondsStringPrecisionRecord(unit, digits);
            var rounded = RoundIsoDateTime(dt.DateTime, precision.Increment, precision.Unit, mode);
            if (!TemporalMath.IsoDateTimeWithinLimits(rounded))
            {
                throw TemporalBuiltins.RangeError(realm, "rounded date-time is outside the supported range");
            }

            return JsValue.String(ToIsoString(rounded, dt.Calendar, precision.Precision, showCalendar));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (t, _) =>
        {
            var dt = This(realm, t, "toLocaleString");
            return JsValue.String(ToIsoString(dt.DateTime, dt.Calendar, TimePrecision.Auto, ShowCalendarName.Auto));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (t, _) =>
        {
            var dt = This(realm, t, "toJSON");
            return JsValue.String(ToIsoString(dt.DateTime, dt.Calendar, TimePrecision.Auto, ShowCalendarName.Auto));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "use compare() or equals() to compare Temporal.PlainDateTime"));
        IntrinsicHelpers.DefineMethod(realm, proto, "toZonedDateTime", 1, (t, args) =>
        {
            var dt = This(realm, t, "toZonedDateTime");
            var timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1));
            var disambiguation = TemporalOptions.GetTemporalDisambiguationOption(realm, options);
            var epochNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, dt.DateTime, disambiguation);
            return JsValue.Object(TemporalZonedDateTime.Create(realm, epochNs, timeZone, dt.Calendar,
                TemporalIntrinsics.For(realm).ZonedDateTimePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDate", 0, (t, _) =>
        {
            var dt = This(realm, t, "toPlainDate");
            return JsValue.Object(TemporalPlainDate.Create(realm, dt.DateTime.Date, dt.Calendar,
                TemporalIntrinsics.For(realm).PlainDatePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainTime", 0, (t, _) =>
            JsValue.Object(TemporalPlainTime.Create(realm, This(realm, t, "toPlainTime").DateTime.Time)));
    }

    private static void InstallGetters(JsRealm realm, JsObject proto)
    {
        TemporalBuiltins.DefineGetter(realm, proto, "calendarId", t => JsValue.String(This(realm, t, "calendarId").Calendar));
        DateGetter("era", d => d.Era is { } era ? JsValue.String(era) : JsValue.Undefined);
        DateGetter("eraYear", d => d.EraYear is { } y ? JsValue.Number(y) : JsValue.Undefined);
        DateGetter("year", d => JsValue.Number(d.Year));
        DateGetter("month", d => JsValue.Number(d.Month));
        DateGetter("monthCode", d => JsValue.String(d.MonthCode));
        DateGetter("day", d => JsValue.Number(d.Day));
        TimeGetter("hour", t => t.Hour);
        TimeGetter("minute", t => t.Minute);
        TimeGetter("second", t => t.Second);
        TimeGetter("millisecond", t => t.Millisecond);
        TimeGetter("microsecond", t => t.Microsecond);
        TimeGetter("nanosecond", t => t.Nanosecond);
        DateGetter("dayOfWeek", d => JsValue.Number(d.DayOfWeek));
        DateGetter("dayOfYear", d => JsValue.Number(d.DayOfYear));
        DateGetter("weekOfYear", d => d.WeekOfYear is { } w ? JsValue.Number(w) : JsValue.Undefined);
        DateGetter("yearOfWeek", d => d.YearOfWeek is { } y ? JsValue.Number(y) : JsValue.Undefined);
        DateGetter("daysInWeek", d => JsValue.Number(d.DaysInWeek));
        DateGetter("daysInMonth", d => JsValue.Number(d.DaysInMonth));
        DateGetter("daysInYear", d => JsValue.Number(d.DaysInYear));
        DateGetter("monthsInYear", d => JsValue.Number(d.MonthsInYear));
        DateGetter("inLeapYear", d => JsValue.Boolean(d.InLeapYear));

        void DateGetter(string name, Func<CalendarDateRecord, JsValue> read) =>
            TemporalBuiltins.DefineGetter(realm, proto, name, t =>
            {
                var dt = This(realm, t, name);
                return read(TemporalCalendar.CalendarIsoToDate(dt.Calendar, dt.DateTime.Date));
            });

        void TimeGetter(string name, Func<IsoTime, int> read) =>
            TemporalBuiltins.DefineGetter(realm, proto, name, t => JsValue.Number(read(This(realm, t, name).DateTime.Time)));
    }

    /// <summary>Spec CreateTemporalDateTime. RangeError outside the limits.</summary>
    public static PlainDateTimeObject Create(JsRealm realm, IsoDateTime dateTime, string calendar, JsObject prototype) =>
        TemporalMath.IsoDateTimeWithinLimits(dateTime)
            ? new(prototype, dateTime, calendar)
            : throw TemporalBuiltins.RangeError(realm, "date-time is outside the supported range");

    /// <summary>Spec ToTemporalDateTime. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainDateTimeObject ToTemporalDateTime(JsRealm realm, JsValue item, JsValue options)
    {
        if (item.IsObject)
        {
            var obj = item.AsObject;
            (IsoDateTime DateTime, string Calendar)? slot = obj switch
            {
                PlainDateTimeObject pdt => (pdt.DateTime, pdt.Calendar),
                ZonedDateTimeObject zdt => (TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs), zdt.Calendar),
                PlainDateObject pd => (new IsoDateTime(pd.Date, IsoTime.Midnight), pd.Calendar),
                _ => null,
            };
            if (slot is { } s)
            {
                TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
                return Create(realm, s.DateTime, s.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype);
            }

            var calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, obj);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, obj, DateFields, TemporalFieldNames.Time,
                TemporalFieldNames.None, partial: false);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
            return Create(realm, InterpretFields(realm, calendar, fields, overflow), calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype);
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "a PlainDateTime must be a Temporal object, a property bag or a string");
        }

        var text = item.AsString;
        if (!TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.DateTime, out var parsed) || parsed.Year is not { } year)
        {
            throw TemporalBuiltins.RangeError(realm, $"'{text}' is not a valid date-time string");
        }

        var calendarId = TemporalCalendar.Iso8601;
        if (parsed.Calendar is { } annotation && !TemporalCalendar.TryCanonicalizeCalendar(annotation, out calendarId))
        {
            throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {annotation}");
        }

        TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));

        return Create(realm, new IsoDateTime(new IsoDate(year, parsed.Month, parsed.Day), parsed.Time ?? IsoTime.Midnight), calendarId, TemporalIntrinsics.For(realm).PlainDateTimePrototype);
    }

    /// <summary>Spec InterpretTemporalDateTimeFields.</summary>
    private static IsoDateTime InterpretFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
    {
        var date = TemporalCalendar.CalendarDateFromFields(realm, calendar, fields, overflow);
        if (!TemporalMath.TryRegulateTime(fields.Hour!.Value, fields.Minute!.Value, fields.Second!.Value,
            fields.Millisecond!.Value, fields.Microsecond!.Value, fields.Nanosecond!.Value, overflow, out var time))
        {
            throw TemporalBuiltins.RangeError(realm, "time is not valid");
        }

        return new IsoDateTime(date, time);
    }

    /// <summary>Spec RoundISODateTime.</summary>
    private static IsoDateTime RoundIsoDateTime(IsoDateTime dateTime, long increment, TemporalUnit unit, RoundingMode mode)
    {
        var (days, time) = TemporalMath.RoundTime(dateTime.Time, increment, unit, mode);
        var date = TemporalMath.BalanceIsoDate(dateTime.Date.Year, dateTime.Date.Month, dateTime.Date.Day + (double)days);
        return new IsoDateTime(date, time);
    }

    /// <summary>Spec ISODateTimeToString.</summary>
    private static string ToIsoString(IsoDateTime dateTime, string calendar, TimePrecision precision, ShowCalendarName showCalendar) =>
        TemporalFormat.FormatIsoDateTime(dateTime, precision) + TemporalFormat.FormatCalendarAnnotation(calendar, showCalendar);

    /// <summary>Spec AddDurationToDateTime.</summary>
    private static JsValue AddDuration(JsRealm realm, PlainDateTimeObject dt, JsValue durationLike, JsValue optionsArg, bool subtract)
    {
        var duration = TemporalDuration.ToTemporalDuration(realm, durationLike);
        var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, optionsArg));
        var internalDuration = TemporalMath.ToInternalDurationWith24HourDays(duration);
        var sign = subtract ? -1 : 1;
        var (days, time) = TemporalMath.AddTimeDurationToTime(dt.DateTime.Time, sign * internalDuration.TimeNs);
        var date = internalDuration.Date;
        var dateDuration = new DateDuration(sign * date.Years, sign * date.Months, sign * date.Weeks, days);
        var added = TemporalCalendar.CalendarDateAdd(realm, dt.Calendar, dt.DateTime.Date, dateDuration, overflow);
        return JsValue.Object(Create(realm, new IsoDateTime(added, time), dt.Calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype));
    }

    /// <summary>Spec DifferenceTemporalPlainDateTime.</summary>
    private static JsValue Difference(JsRealm realm, bool since, PlainDateTimeObject dt, JsValue otherLike, JsValue optionsArg)
    {
        var other = ToTemporalDateTime(realm, otherLike, JsValue.Undefined);
        if (dt.Calendar != other.Calendar)
        {
            throw TemporalBuiltins.RangeError(realm, "cannot compute the difference between dates of different calendars");
        }

        var options = TemporalOptions.GetOptionsObject(realm, optionsArg);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, options, TemporalUnitGroup.DateTime, [],
            TemporalUnit.Nanosecond, TemporalUnit.Day);
        var zero = new DurationRecord
        {
            Years = 0,
            Months = 0,
            Weeks = 0,
            Days = 0,
            Hours = 0,
            Minutes = 0,
            Seconds = 0,
            Milliseconds = 0,
            Microseconds = 0,
            Nanoseconds = 0,
        };
        if (TemporalMath.CompareIsoDateTime(dt.DateTime, other.DateTime) == 0)
        {
            return JsValue.Object(TemporalDuration.Create(realm, zero, TemporalIntrinsics.For(realm).DurationPrototype));
        }

        var diff = TemporalDifference.DifferencePlainDateTimeWithRounding(realm, dt.DateTime, other.DateTime, dt.Calendar,
            settings.LargestUnit, settings.RoundingIncrement, settings.SmallestUnit, settings.RoundingMode);
        if (since)
        {
            diff = new InternalDuration(
                new DateDuration(0 - diff.Date.Years, 0 - diff.Date.Months, 0 - diff.Date.Weeks, 0 - diff.Date.Days), -diff.TimeNs);
        }

        if (!TemporalMath.TryDurationFromInternal(diff, settings.LargestUnit, out var result))
        {
            throw TemporalBuiltins.RangeError(realm, "duration is out of range");
        }

        return JsValue.Object(TemporalDuration.Create(realm, result, TemporalIntrinsics.For(realm).DurationPrototype));
    }

    private static PlainDateTimeObject This(JsRealm realm, JsValue thisV, string member) =>
        TemporalBuiltins.Require<PlainDateTimeObject>(realm, thisV, $"{Name}.prototype.{member}");
}
