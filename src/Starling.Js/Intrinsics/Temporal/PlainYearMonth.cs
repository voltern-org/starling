// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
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
    private const TemporalFieldNames YearMonthFields = TemporalFieldNames.Year | TemporalFieldNames.Month | TemporalFieldNames.MonthCode;

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        JsObject proto = null!;
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "PlainYearMonth", 2, (newTarget, args) =>
        {
            var referenceDay = TemporalBuiltins.Arg(args, 3);
            var y = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 0));
            var m = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 1));
            var calendar = TemporalCalendar.CanonicalizeCalendarArgument(realm, TemporalBuiltins.Arg(args, 2));
            var d = referenceDay.IsUndefined ? 1 : TemporalOptions.ToIntegerWithTruncation(realm, referenceDay);
            if (!TemporalMath.IsValidIsoDate(y, m, d) || y < -271821 || y > 275760)
            {
                throw TemporalBuiltins.RangeError(realm, "invalid ISO date");
            }

            var date = new IsoDate((int)y, (int)m, (int)d);
            CheckLimits(realm, date);
            return JsValue.Object(Create(realm, date, calendar, IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto,
                r => TemporalIntrinsics.For(r).PlainYearMonthPrototype)));
        }, out proto);
        intrinsics.PlainYearMonthPrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(ToTemporalYearMonth(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalYearMonth(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            var two = ToTemporalYearMonth(realm, TemporalBuiltins.Arg(args, 1), JsValue.Undefined);
            return JsValue.Number(TemporalMath.CompareIsoDate(one.Date, two.Date));
        });

        PlainYearMonthObject This(JsValue thisV, string method) =>
            TemporalBuiltins.Require<PlainYearMonthObject>(realm, thisV, "Temporal.PlainYearMonth.prototype." + method);

        CalendarDateRecord Fields(JsValue thisV, string name)
        {
            var ym = This(thisV, name);
            return TemporalCalendar.CalendarIsoToDate(ym.Calendar, ym.Date);
        }

        TemporalBuiltins.DefineGetter(realm, proto, "calendarId", thisV => JsValue.String(This(thisV, "calendarId").Calendar));
        TemporalBuiltins.DefineGetter(realm, proto, "era", thisV =>
            Fields(thisV, "era").Era is { } era ? JsValue.String(era) : JsValue.Undefined);
        TemporalBuiltins.DefineGetter(realm, proto, "eraYear", thisV =>
            Fields(thisV, "eraYear").EraYear is { } eraYear ? JsValue.Number(eraYear) : JsValue.Undefined);
        TemporalBuiltins.DefineGetter(realm, proto, "year", thisV => JsValue.Number(Fields(thisV, "year").Year));
        TemporalBuiltins.DefineGetter(realm, proto, "month", thisV => JsValue.Number(Fields(thisV, "month").Month));
        TemporalBuiltins.DefineGetter(realm, proto, "monthCode", thisV => JsValue.String(Fields(thisV, "monthCode").MonthCode));
        TemporalBuiltins.DefineGetter(realm, proto, "daysInYear", thisV => JsValue.Number(Fields(thisV, "daysInYear").DaysInYear));
        TemporalBuiltins.DefineGetter(realm, proto, "daysInMonth", thisV => JsValue.Number(Fields(thisV, "daysInMonth").DaysInMonth));
        TemporalBuiltins.DefineGetter(realm, proto, "monthsInYear", thisV => JsValue.Number(Fields(thisV, "monthsInYear").MonthsInYear));
        TemporalBuiltins.DefineGetter(realm, proto, "inLeapYear", thisV => JsValue.Boolean(Fields(thisV, "inLeapYear").InLeapYear));

        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (thisV, args) =>
        {
            var ym = This(thisV, "with");
            var like = TemporalBuiltins.Arg(args, 0);
            if (!like.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "with requires an object");
            }

            TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
            var fields = TemporalCalendar.IsoDateToFields(ym.Calendar, ym.Date, TemporalFieldNames.Year);
            var partial = TemporalOptions.PrepareCalendarFields(realm, ym.Calendar, like.AsObject, YearMonthFields,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: true);
            fields = TemporalCalendar.CalendarMergeFields(ym.Calendar, fields, partial);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1)));
            var date = TemporalCalendar.CalendarYearMonthFromFields(realm, ym.Calendar, fields, overflow);
            return JsValue.Object(Create(realm, date, ym.Calendar, TemporalIntrinsics.For(realm).PlainYearMonthPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (thisV, args) =>
            JsValue.Object(AddDuration(realm, This(thisV, "add"), negate: false, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, proto, "subtract", 1, (thisV, args) =>
            JsValue.Object(AddDuration(realm, This(thisV, "subtract"), negate: true, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, proto, "until", 1, (thisV, args) =>
            JsValue.Object(Difference(realm, since: false, This(thisV, "until"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, proto, "since", 1, (thisV, args) =>
            JsValue.Object(Difference(realm, since: true, This(thisV, "since"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (thisV, args) =>
        {
            var ym = This(thisV, "equals");
            var other = ToTemporalYearMonth(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            return JsValue.Boolean(ym.Date == other.Date && ym.Calendar == other.Calendar);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (thisV, args) =>
        {
            var ym = This(thisV, "toString");
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.String(ToIsoString(ym, TemporalOptions.GetTemporalShowCalendarNameOption(realm, options)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (thisV, args) =>
            JsValue.String(IntlObj.TemporalToLocaleString(realm, This(thisV, "toLocaleString"), args)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (thisV, _) =>
            JsValue.String(ToIsoString(This(thisV, "toJSON"), ShowCalendarName.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "use compare() or equals() to compare Temporal.PlainYearMonth"));
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDate", 1, (thisV, args) =>
        {
            var ym = This(thisV, "toPlainDate");
            var item = TemporalBuiltins.Arg(args, 0);
            if (!item.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "toPlainDate requires an object with a day");
            }

            var fields = TemporalCalendar.IsoDateToFields(ym.Calendar, ym.Date, TemporalFieldNames.Year);
            var input = TemporalOptions.PrepareCalendarFields(realm, ym.Calendar, item.AsObject, TemporalFieldNames.Day,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            var merged = TemporalCalendar.CalendarMergeFields(ym.Calendar, fields, input);
            var date = TemporalCalendar.CalendarDateFromFields(realm, ym.Calendar, merged, Overflow.Constrain);
            return JsValue.Object(TemporalPlainDate.Create(realm, date, ym.Calendar, TemporalIntrinsics.For(realm).PlainDatePrototype));
        });
    }

    /// <summary>Spec CreateTemporalYearMonth. RangeError outside the limits.</summary>
    public static PlainYearMonthObject Create(JsRealm realm, IsoDate date, string calendar, JsObject prototype)
    {
        CheckLimits(realm, date);
        return new(prototype, date, calendar);
    }

    private static void CheckLimits(JsRealm realm, IsoDate date)
    {
        if (!TemporalMath.IsoYearMonthWithinLimits(date.Year, date.Month))
        {
            throw TemporalBuiltins.RangeError(realm, "year and month are outside the supported range");
        }
    }

    /// <summary>Spec ToTemporalYearMonth. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainYearMonthObject ToTemporalYearMonth(JsRealm realm, JsValue item, JsValue options)
    {
        var proto = TemporalIntrinsics.For(realm).PlainYearMonthPrototype;
        if (item.IsObject)
        {
            if (item.AsObject is PlainYearMonthObject ym)
            {
                TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
                return Create(realm, ym.Date, ym.Calendar, proto);
            }

            var calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, item.AsObject);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, item.AsObject, YearMonthFields,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
            return Create(realm, TemporalCalendar.CalendarYearMonthFromFields(realm, calendar, fields, overflow), calendar, proto);
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "a PlainYearMonth needs an object or a string");
        }

        if (!TemporalParse.TryParseIsoDateTime(item.AsString, IsoStringFormats.YearMonth, out var parsed))
        {
            throw TemporalBuiltins.RangeError(realm, $"invalid year-month string: {item.AsString}");
        }

        var id = parsed.Calendar ?? TemporalCalendar.Iso8601;
        if (!TemporalCalendar.TryCanonicalizeCalendar(id, out var canonical))
        {
            throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {id}");
        }

        TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
        var isoDate = new IsoDate(parsed.Year!.Value, parsed.Month, parsed.Day);
        CheckLimits(realm, isoDate);
        var result = TemporalCalendar.IsoDateToFields(canonical, isoDate, TemporalFieldNames.Year);
        return Create(realm, TemporalCalendar.CalendarYearMonthFromFields(realm, canonical, result, Overflow.Constrain), canonical, proto);
    }

    /// <summary>Spec TemporalYearMonthToString.</summary>
    private static string ToIsoString(PlainYearMonthObject ym, ShowCalendarName show)
    {
        var text = TemporalFormat.PadIsoYear(ym.Date.Year) + "-" + ym.Date.Month.ToString("D2", CultureInfo.InvariantCulture);
        if (show is ShowCalendarName.Always or ShowCalendarName.Critical || ym.Calendar != TemporalCalendar.Iso8601)
        {
            text += "-" + ym.Date.Day.ToString("D2", CultureInfo.InvariantCulture);
        }

        return text + TemporalFormat.FormatCalendarAnnotation(ym.Calendar, show);
    }

    /// <summary>Spec AddDurationToYearMonth.</summary>
    private static PlainYearMonthObject AddDuration(JsRealm realm, PlainYearMonthObject ym, bool negate, JsValue durationLike, JsValue options)
    {
        var duration = TemporalDuration.ToTemporalDuration(realm, durationLike);
        var sign = negate ? -1 : 1;
        var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
        if (duration.Weeks != 0 || duration.Days != 0 || duration.Hours != 0 || duration.Minutes != 0 || duration.Seconds != 0
            || duration.Milliseconds != 0 || duration.Microseconds != 0 || duration.Nanoseconds != 0)
        {
            throw TemporalBuiltins.RangeError(realm, "only years and months can be added to a PlainYearMonth");
        }

        var fields = TemporalCalendar.IsoDateToFields(ym.Calendar, ym.Date, TemporalFieldNames.Year);
        fields.Day = 1;
        var date = TemporalCalendar.CalendarDateFromFields(realm, ym.Calendar, fields, Overflow.Constrain);
        var toAdd = new DateDuration(sign * duration.Years, sign * duration.Months, 0, 0);
        var added = TemporalCalendar.CalendarDateAdd(realm, ym.Calendar, date, toAdd, overflow);
        var addedFields = TemporalCalendar.IsoDateToFields(ym.Calendar, added, TemporalFieldNames.Year);
        var result = TemporalCalendar.CalendarYearMonthFromFields(realm, ym.Calendar, addedFields, overflow);
        return Create(realm, result, ym.Calendar, TemporalIntrinsics.For(realm).PlainYearMonthPrototype);
    }

    /// <summary>Spec DifferenceTemporalPlainYearMonth.</summary>
    private static DurationObject Difference(JsRealm realm, bool since, PlainYearMonthObject ym, JsValue otherLike, JsValue options)
    {
        var other = ToTemporalYearMonth(realm, otherLike, JsValue.Undefined);
        var calendar = ym.Calendar;
        if (calendar != other.Calendar)
        {
            throw TemporalBuiltins.RangeError(realm, "cannot compare year-months in different calendars");
        }

        var resolved = TemporalOptions.GetOptionsObject(realm, options);
        var settings = TemporalOptions.GetDifferenceSettings(realm, since, resolved, TemporalUnitGroup.Date,
            [TemporalUnit.Week, TemporalUnit.Day], TemporalUnit.Month, TemporalUnit.Year);
        double years = 0, months = 0;
        if (ym.Date != other.Date)
        {
            var thisDate = FirstOfMonth(realm, calendar, ym.Date);
            var otherDate = FirstOfMonth(realm, calendar, other.Date);
            var diff = TemporalCalendar.CalendarDateUntil(calendar, thisDate, otherDate, settings.LargestUnit);
            years = diff.Years;
            months = diff.Months;
            if (settings.SmallestUnit != TemporalUnit.Month || settings.RoundingIncrement != 1)
            {
                (years, months) = RoundYearsMonths(realm, calendar, thisDate, otherDate, years, months, settings);
            }
        }

        var s = since ? -1 : 1;
        var record = new DurationRecord
        {
            Years = years == 0 ? 0 : s * years,
            Months = months == 0 ? 0 : s * months,
            Weeks = 0,
            Days = 0,
            Hours = 0,
            Minutes = 0,
            Seconds = 0,
            Milliseconds = 0,
            Microseconds = 0,
            Nanoseconds = 0,
        };
        return TemporalDuration.Create(realm, record, TemporalIntrinsics.For(realm).DurationPrototype);
    }

    private static IsoDate FirstOfMonth(JsRealm realm, string calendar, IsoDate date)
    {
        var fields = TemporalCalendar.IsoDateToFields(calendar, date, TemporalFieldNames.Year);
        fields.Day = 1;
        return TemporalCalendar.CalendarDateFromFields(realm, calendar, fields, Overflow.Constrain);
    }

    /// <summary>Spec RoundRelativeDuration for a years-and-months duration
    /// between two dates (NudgeToCalendarUnit, then BubbleRelativeDuration).</summary>
    private static (double Years, double Months) RoundYearsMonths(JsRealm realm, string calendar, IsoDate origin, IsoDate dest,
        double years, double months,
        (TemporalUnit SmallestUnit, TemporalUnit LargestUnit, RoundingMode RoundingMode, long RoundingIncrement) settings)
    {
        // The sign comes from the duration, so a zero duration between different reference days rounds up from 0.
        var sign = years < 0 || (years == 0 && months < 0) ? -1 : 1;
        var increment = settings.RoundingIncrement;
        var unitValue = settings.SmallestUnit == TemporalUnit.Year ? years : months;
        var r1 = Math.Truncate(unitValue / increment) * increment;
        var r2 = r1 + (increment * sign);
        DateDuration At(double r) => settings.SmallestUnit == TemporalUnit.Year
            ? new DateDuration(r, 0, 0, 0)
            : new DateDuration(years, r, 0, 0);

        var start = TemporalCalendar.ToEpochDays(TemporalCalendar.CalendarDateAdd(realm, calendar, origin, At(r1), Overflow.Constrain));
        var end = TemporalCalendar.ToEpochDays(TemporalCalendar.CalendarDateAdd(realm, calendar, origin, At(r2), Overflow.Constrain));
        var destDays = TemporalCalendar.ToEpochDays(dest);

        // The rounded value is r1 + sign × increment × progress, rounded to a multiple of increment.
        var denominator = new System.Numerics.BigInteger(end - start);
        var numerator = (new System.Numerics.BigInteger(r1) * denominator) + (new System.Numerics.BigInteger(sign * increment) * (destDays - start));
        if (denominator.Sign < 0)
        {
            (numerator, denominator) = (-numerator, -denominator);
        }

        var rounded = (double)TemporalMath.RoundRationalToIncrement(numerator, denominator, increment, settings.RoundingMode);
        var expanded = rounded == r2;
        var result = At(rounded);

        if (expanded && settings.SmallestUnit == TemporalUnit.Month && settings.LargestUnit == TemporalUnit.Year)
        {
            // Bubble a full year of months up into years.
            var yearEnd = TemporalCalendar.ToEpochDays(
                TemporalCalendar.CalendarDateAdd(realm, calendar, origin, new DateDuration(years + sign, 0, 0, 0), Overflow.Constrain));
            if (Math.Sign(end - yearEnd) != -sign)
            {
                result = new DateDuration(years + sign, 0, 0, 0);
            }
        }

        return (result.Years, result.Months);
    }
}
