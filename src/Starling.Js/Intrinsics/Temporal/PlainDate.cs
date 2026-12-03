// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class PlainDateObject(JsObject prototype, IsoDate date, string calendar) : JsObject(prototype)
{
    public IsoDate Date { get; } = date;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainDate (Temporal §3).</summary>
internal static class TemporalPlainDate
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "PlainDate", 3, (newTarget, args) =>
        {
            var year = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 0));
            var month = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 1));
            var day = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 2));
            var calendar = CalendarArgument(realm, TemporalBuiltins.Arg(args, 3));
            if (!TemporalMath.IsValidIsoDate(year, month, day))
            {
                throw TemporalBuiltins.RangeError(realm, "date is not a valid ISO date");
            }

            var prototype = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.PlainDatePrototype,
                r => TemporalIntrinsics.For(r).PlainDatePrototype);
            return JsValue.Object(Create(realm, new IsoDate((int)year, (int)month, (int)day), calendar, prototype));
        }, out var proto);
        intrinsics.PlainDatePrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(ToTemporalDate(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalDate(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            var two = ToTemporalDate(realm, TemporalBuiltins.Arg(args, 1), JsValue.Undefined);
            return JsValue.Number(TemporalMath.CompareIsoDate(one.Date, two.Date));
        });

        InstallGetters(realm, proto);

        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainYearMonth", 0, (t, _) =>
        {
            var date = This(realm, t, "toPlainYearMonth");
            var fields = TemporalCalendar.IsoDateToFields(date.Calendar, date.Date, TemporalFieldNames.Date);
            var isoDate = TemporalCalendar.CalendarYearMonthFromFields(realm, date.Calendar, fields, Overflow.Constrain);
            return JsValue.Object(TemporalPlainYearMonth.Create(realm, isoDate, date.Calendar,
                TemporalIntrinsics.For(realm).PlainYearMonthPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainMonthDay", 0, (t, _) =>
        {
            var date = This(realm, t, "toPlainMonthDay");
            var fields = TemporalCalendar.IsoDateToFields(date.Calendar, date.Date, TemporalFieldNames.Date);
            var isoDate = TemporalCalendar.CalendarMonthDayFromFields(realm, date.Calendar, fields, Overflow.Constrain);
            return JsValue.Object(TemporalPlainMonthDay.Create(realm, isoDate, date.Calendar,
                TemporalIntrinsics.For(realm).PlainMonthDayPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "add"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1), subtract: false));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1, (t, args) =>
            AddDuration(realm, This(realm, t, "subtract"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1), subtract: true));
        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (t, args) =>
        {
            var date = This(realm, t, "with");
            var like = TemporalBuiltins.Arg(args, 0);
            if (!like.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "with() requires an object");
            }

            TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
            var fields = TemporalCalendar.IsoDateToFields(date.Calendar, date.Date, TemporalFieldNames.Date);
            var partial = TemporalOptions.PrepareCalendarFields(realm, date.Calendar, like.AsObject,
                TemporalFieldNames.Date, TemporalFieldNames.None, TemporalFieldNames.None, partial: true);
            fields = TemporalCalendar.CalendarMergeFields(date.Calendar, fields, partial);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1)));
            var isoDate = TemporalCalendar.CalendarDateFromFields(realm, date.Calendar, fields, overflow);
            return JsValue.Object(Create(realm, isoDate, date.Calendar, Prototype(realm)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "withCalendar", 1, (t, args) =>
        {
            var date = This(realm, t, "withCalendar");
            var calendar = TemporalCalendar.ToTemporalCalendarIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(Create(realm, date.Date, calendar, Prototype(realm)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "until", 1, (t, args) =>
            Difference(realm, since: false, This(realm, t, "until"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "since", 1, (t, args) =>
            Difference(realm, since: true, This(realm, t, "since"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1)));
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (t, args) =>
        {
            var date = This(realm, t, "equals");
            var other = ToTemporalDate(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            return JsValue.Boolean(date.Date == other.Date && date.Calendar == other.Calendar);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDateTime", 0, (t, args) =>
        {
            var date = This(realm, t, "toPlainDateTime");
            var timeLike = TemporalBuiltins.Arg(args, 0);
            var time = timeLike.IsUndefined ? IsoTime.Midnight : TemporalPlainTime.ToTemporalTime(realm, timeLike, JsValue.Undefined);
            return JsValue.Object(CreateDateTime(realm, new IsoDateTime(date.Date, time), date.Calendar));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toZonedDateTime", 1, (t, args) =>
            JsValue.Object(ToZonedDateTime(realm, This(realm, t, "toZonedDateTime"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (t, args) =>
        {
            var date = This(realm, t, "toString");
            var show = TemporalOptions.GetTemporalShowCalendarNameOption(realm, TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 0)));
            return JsValue.String(ToIsoString(date, show));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (t, _) =>
            JsValue.String(ToIsoString(This(realm, t, "toLocaleString"), ShowCalendarName.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (t, _) =>
            JsValue.String(ToIsoString(This(realm, t, "toJSON"), ShowCalendarName.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "use compare() or equals() to compare Temporal.PlainDate"));
    }

    private static void InstallGetters(JsRealm realm, JsObject proto)
    {
        TemporalBuiltins.DefineGetter(realm, proto, "calendarId", t => JsValue.String(This(realm, t, "calendarId").Calendar));
        TemporalBuiltins.DefineGetter(realm, proto, "era", t => Field(realm, t, "era") is { Era: { } era } ? JsValue.String(era) : JsValue.Undefined);
        TemporalBuiltins.DefineGetter(realm, proto, "eraYear", t => Optional(Field(realm, t, "eraYear").EraYear));
        TemporalBuiltins.DefineGetter(realm, proto, "year", t => JsValue.Number(Field(realm, t, "year").Year));
        TemporalBuiltins.DefineGetter(realm, proto, "month", t => JsValue.Number(Field(realm, t, "month").Month));
        TemporalBuiltins.DefineGetter(realm, proto, "monthCode", t => JsValue.String(Field(realm, t, "monthCode").MonthCode));
        TemporalBuiltins.DefineGetter(realm, proto, "day", t => JsValue.Number(Field(realm, t, "day").Day));
        TemporalBuiltins.DefineGetter(realm, proto, "dayOfWeek", t => JsValue.Number(Field(realm, t, "dayOfWeek").DayOfWeek));
        TemporalBuiltins.DefineGetter(realm, proto, "dayOfYear", t => JsValue.Number(Field(realm, t, "dayOfYear").DayOfYear));
        TemporalBuiltins.DefineGetter(realm, proto, "weekOfYear", t => Optional(Field(realm, t, "weekOfYear").WeekOfYear));
        TemporalBuiltins.DefineGetter(realm, proto, "yearOfWeek", t => Optional(Field(realm, t, "yearOfWeek").YearOfWeek));
        TemporalBuiltins.DefineGetter(realm, proto, "daysInWeek", t => JsValue.Number(Field(realm, t, "daysInWeek").DaysInWeek));
        TemporalBuiltins.DefineGetter(realm, proto, "daysInMonth", t => JsValue.Number(Field(realm, t, "daysInMonth").DaysInMonth));
        TemporalBuiltins.DefineGetter(realm, proto, "daysInYear", t => JsValue.Number(Field(realm, t, "daysInYear").DaysInYear));
        TemporalBuiltins.DefineGetter(realm, proto, "monthsInYear", t => JsValue.Number(Field(realm, t, "monthsInYear").MonthsInYear));
        TemporalBuiltins.DefineGetter(realm, proto, "inLeapYear", t => JsValue.Boolean(Field(realm, t, "inLeapYear").InLeapYear));
    }

    private static JsValue Optional(int? value) => value is int v ? JsValue.Number(v) : JsValue.Undefined;

    private static CalendarDateRecord Field(JsRealm realm, JsValue thisV, string name)
    {
        var date = This(realm, thisV, name);
        return TemporalCalendar.CalendarIsoToDate(date.Calendar, date.Date);
    }

    private static PlainDateObject This(JsRealm realm, JsValue thisV, string method)
        => TemporalBuiltins.Require<PlainDateObject>(realm, thisV, "Temporal.PlainDate.prototype." + method);

    private static string CalendarArgument(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return TemporalCalendar.Iso8601;
        }

        if (!value.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "calendar must be a string");
        }

        return TemporalCalendar.TryCanonicalizeCalendar(value.AsString, out var canonical)
            ? canonical
            : throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {value.AsString}");
    }

    /// <summary>Spec CreateTemporalDate. RangeError outside the limits.</summary>
    public static PlainDateObject Create(JsRealm realm, IsoDate date, string calendar, JsObject prototype)
        => TemporalMath.IsoDateWithinLimits(date)
            ? new(prototype, date, calendar)
            : throw TemporalBuiltins.RangeError(realm, "date is outside the representable range");

    private static JsObject Prototype(JsRealm realm) => TemporalIntrinsics.For(realm).PlainDatePrototype;

    private static PlainDateTimeObject CreateDateTime(JsRealm realm, IsoDateTime dateTime, string calendar)
        => TemporalMath.IsoDateTimeWithinLimits(dateTime)
            ? TemporalPlainDateTime.Create(realm, dateTime, calendar, TemporalIntrinsics.For(realm).PlainDateTimePrototype)
            : throw TemporalBuiltins.RangeError(realm, "date-time is outside the representable range");

    /// <summary>Spec ToTemporalDate. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainDateObject ToTemporalDate(JsRealm realm, JsValue item, JsValue options)
    {
        if (item.IsObject)
        {
            var obj = item.AsObject;
            (IsoDate Date, string Calendar)? slot = obj switch
            {
                PlainDateObject pd => (pd.Date, pd.Calendar),
                PlainDateTimeObject pdt => (pdt.DateTime.Date, pdt.Calendar),
                ZonedDateTimeObject zdt => (TemporalTimeZone.GetIsoDateTimeFor(zdt.TimeZone, zdt.EpochNs).Date, zdt.Calendar),
                _ => null,
            };
            if (slot is { } s)
            {
                TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
                return Create(realm, s.Date, s.Calendar, Prototype(realm));
            }

            var calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, obj);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, obj,
                TemporalFieldNames.Date, TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
            return Create(realm, TemporalCalendar.CalendarDateFromFields(realm, calendar, fields, overflow), calendar, Prototype(realm));
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "a PlainDate must be a Temporal object, a property bag or a string");
        }

        var text = item.AsString;
        if (!TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.DateTime, out var parsed) || parsed.UtcOffset is ParsedUtcOffset.UtcDesignator || parsed.Year is not int year)
        {
            throw TemporalBuiltins.RangeError(realm, $"'{text}' is not a valid date string");
        }

        var parsedCalendar = TemporalCalendar.Iso8601;
        if (parsed.Calendar is { } annotation && !TemporalCalendar.TryCanonicalizeCalendar(annotation, out parsedCalendar))
        {
            throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {annotation}");
        }

        TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
        return Create(realm, new IsoDate(year, parsed.Month, parsed.Day), parsedCalendar, Prototype(realm));
    }

    private static string ToIsoString(PlainDateObject date, ShowCalendarName show)
        => TemporalFormat.FormatIsoDate(date.Date) + TemporalFormat.FormatCalendarAnnotation(date.Calendar, show);

    /// <summary>Spec AddDurationToDate.</summary>
    private static JsValue AddDuration(JsRealm realm, PlainDateObject date, JsValue durationLike, JsValue optionsArg, bool subtract)
    {
        var duration = TemporalDuration.ToTemporalDuration(realm, durationLike);
        var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, optionsArg));

        // ToDateDurationRecordWithoutTime: whole 24-hour days of the time part join the days.
        var timeNs = TemporalMath.ToInternalDuration(duration).TimeNs;
        var days = duration.Days + (double)BigInteger.Divide(timeNs, TemporalMath.NsPerDay);
        var sign = subtract ? -1 : 1;
        var dateDuration = new DateDuration(sign * duration.Years, sign * duration.Months, sign * duration.Weeks, sign * days);
        var result = TemporalCalendar.CalendarDateAdd(realm, date.Calendar, date.Date, dateDuration, overflow);
        return JsValue.Object(Create(realm, result, date.Calendar, Prototype(realm)));
    }

    /// <summary>Spec DifferenceTemporalPlainDate.</summary>
    private static JsValue Difference(JsRealm realm, bool since, PlainDateObject date, JsValue otherLike, JsValue optionsArg)
    {
        var other = ToTemporalDate(realm, otherLike, JsValue.Undefined);
        if (date.Calendar != other.Calendar)
        {
            throw TemporalBuiltins.RangeError(realm, "cannot compute a difference between dates of different calendars");
        }

        var options = TemporalOptions.GetOptionsObject(realm, optionsArg);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, options, TemporalUnitGroup.Date, [],
            TemporalUnit.Day, TemporalUnit.Day);
        if (date.Date == other.Date)
        {
            return JsValue.Object(TemporalDuration.Create(realm, default, TemporalIntrinsics.For(realm).DurationPrototype));
        }

        var dateDifference = TemporalCalendar.CalendarDateUntil(date.Calendar, date.Date, other.Date, settings.LargestUnit);
        var duration = new InternalDuration(dateDifference, BigInteger.Zero);
        if (settings.SmallestUnit != TemporalUnit.Day || settings.RoundingIncrement != 1)
        {
            var start = new IsoDateTime(date.Date, IsoTime.Midnight);
            var originEpochNs = TemporalMath.GetUtcEpochNanoseconds(start);
            var destEpochNs = TemporalMath.GetUtcEpochNanoseconds(new IsoDateTime(other.Date, IsoTime.Midnight));
            duration = TemporalDifference.RoundRelativeDuration(realm, duration, originEpochNs, destEpochNs, start, null,
                date.Calendar, settings.LargestUnit, settings.RoundingIncrement, settings.SmallestUnit, settings.RoundingMode);
        }

        if (!TemporalMath.TryDurationFromInternal(duration, TemporalUnit.Day, out var result))
        {
            throw TemporalBuiltins.RangeError(realm, "duration is outside the representable range");
        }

        if (since)
        {
            result = new DurationRecord
            {
                Years = 0 - result.Years,
                Months = 0 - result.Months,
                Weeks = 0 - result.Weeks,
                Days = 0 - result.Days,
                Hours = 0,
                Minutes = 0,
                Seconds = 0,
                Milliseconds = 0,
                Microseconds = 0,
                Nanoseconds = 0,
            };
        }

        return JsValue.Object(TemporalDuration.Create(realm, result, TemporalIntrinsics.For(realm).DurationPrototype));
    }

    /// <summary>Spec Temporal.PlainDate.prototype.toZonedDateTime.</summary>
    private static ZonedDateTimeObject ToZonedDateTime(JsRealm realm, PlainDateObject date, JsValue item)
    {
        TimeZoneId timeZone;
        var temporalTime = JsValue.Undefined;
        if (item.IsObject)
        {
            var timeZoneLike = AbstractOperations.Get(realm.ActiveVm, item.AsObject, "timeZone");
            if (timeZoneLike.IsUndefined)
            {
                timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, item);
            }
            else
            {
                timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, timeZoneLike);
                temporalTime = AbstractOperations.Get(realm.ActiveVm, item.AsObject, "plainTime");
            }
        }
        else
        {
            timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, item);
        }

        BigInteger epochNs;
        if (temporalTime.IsUndefined)
        {
            epochNs = TemporalTimeZone.GetStartOfDay(realm, timeZone, date.Date);
        }
        else
        {
            var time = TemporalPlainTime.ToTemporalTime(realm, temporalTime, JsValue.Undefined);
            var dateTime = new IsoDateTime(date.Date, time);
            if (!TemporalMath.IsoDateTimeWithinLimits(dateTime))
            {
                throw TemporalBuiltins.RangeError(realm, "date-time is outside the representable range");
            }

            epochNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, timeZone, dateTime, Disambiguation.Compatible);
        }

        return TemporalZonedDateTime.Create(realm, epochNs, timeZone, date.Calendar,
            TemporalIntrinsics.For(realm).ZonedDateTimePrototype);
    }
}
