// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>A month and day. <see cref="Date"/> holds the ISO reference date.</summary>
internal sealed class PlainMonthDayObject(JsObject prototype, IsoDate date, string calendar) : JsObject(prototype)
{
    public IsoDate Date { get; } = date;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.PlainMonthDay.</summary>
internal static class TemporalPlainMonthDay
{
    private const TemporalFieldNames MonthDayFields =
        TemporalFieldNames.Year | TemporalFieldNames.Month | TemporalFieldNames.MonthCode | TemporalFieldNames.Day;

    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        JsObject proto = null!;
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "PlainMonthDay", 2, (newTarget, args) =>
        {
            var referenceYear = TemporalBuiltins.Arg(args, 3);
            var m = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 0));
            var d = TemporalOptions.ToIntegerWithTruncation(realm, TemporalBuiltins.Arg(args, 1));
            var calendar = TemporalCalendar.CanonicalizeCalendarArgument(realm, TemporalBuiltins.Arg(args, 2));
            var y = referenceYear.IsUndefined ? 1972 : TemporalOptions.ToIntegerWithTruncation(realm, referenceYear);
            if (!TemporalMath.IsValidIsoDate(y, m, d) || y < -271821 || y > 275760)
            {
                throw TemporalBuiltins.RangeError(realm, "invalid ISO date");
            }

            var date = new IsoDate((int)y, (int)m, (int)d);
            CheckLimits(realm, date);
            return JsValue.Object(Create(realm, date, calendar, IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto,
                r => TemporalIntrinsics.For(r).PlainMonthDayPrototype)));
        }, out proto);
        intrinsics.PlainMonthDayPrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args) =>
            JsValue.Object(ToTemporalMonthDay(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));

        PlainMonthDayObject This(JsValue thisV, string method) =>
            TemporalBuiltins.Require<PlainMonthDayObject>(realm, thisV, "Temporal.PlainMonthDay.prototype." + method);

        TemporalBuiltins.DefineGetter(realm, proto, "calendarId", thisV => JsValue.String(This(thisV, "calendarId").Calendar));
        TemporalBuiltins.DefineGetter(realm, proto, "monthCode", thisV =>
        {
            var md = This(thisV, "monthCode");
            return JsValue.String(TemporalCalendar.CalendarIsoToDate(md.Calendar, md.Date).MonthCode);
        });
        TemporalBuiltins.DefineGetter(realm, proto, "day", thisV =>
        {
            var md = This(thisV, "day");
            return JsValue.Number(TemporalCalendar.CalendarIsoToDate(md.Calendar, md.Date).Day);
        });

        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1, (thisV, args) =>
        {
            var md = This(thisV, "with");
            var like = TemporalBuiltins.Arg(args, 0);
            if (!like.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "with requires an object");
            }

            TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
            var fields = TemporalCalendar.IsoDateToFields(md.Calendar, md.Date, TemporalFieldNames.Day);
            var partial = TemporalOptions.PrepareCalendarFields(realm, md.Calendar, like.AsObject, MonthDayFields,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: true);
            fields = TemporalCalendar.CalendarMergeFields(md.Calendar, fields, partial);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 1)));
            var date = TemporalCalendar.CalendarMonthDayFromFields(realm, md.Calendar, fields, overflow);
            return JsValue.Object(Create(realm, date, md.Calendar, TemporalIntrinsics.For(realm).PlainMonthDayPrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (thisV, args) =>
        {
            var md = This(thisV, "equals");
            var other = ToTemporalMonthDay(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            return JsValue.Boolean(md.Date == other.Date && md.Calendar == other.Calendar);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0, (thisV, args) =>
        {
            var md = This(thisV, "toString");
            var options = TemporalOptions.GetOptionsObject(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.String(ToIsoString(md, TemporalOptions.GetTemporalShowCalendarNameOption(realm, options)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (thisV, args) =>
            JsValue.String(IntlObj.TemporalToLocaleString(realm, This(thisV, "toLocaleString"), args)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (thisV, _) =>
            JsValue.String(ToIsoString(This(thisV, "toJSON"), ShowCalendarName.Auto)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0, (_, _) =>
            throw TemporalBuiltins.TypeError(realm, "use equals() to compare Temporal.PlainMonthDay"));
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDate", 1, (thisV, args) =>
        {
            var md = This(thisV, "toPlainDate");
            var item = TemporalBuiltins.Arg(args, 0);
            if (!item.IsObject)
            {
                throw TemporalBuiltins.TypeError(realm, "toPlainDate requires an object with a year");
            }

            var fields = TemporalCalendar.IsoDateToFields(md.Calendar, md.Date, TemporalFieldNames.Day);
            var input = TemporalOptions.PrepareCalendarFields(realm, md.Calendar, item.AsObject, TemporalFieldNames.Year,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            var merged = TemporalCalendar.CalendarMergeFields(md.Calendar, fields, input);
            var date = TemporalCalendar.CalendarDateFromFields(realm, md.Calendar, merged, Overflow.Constrain);
            return JsValue.Object(TemporalPlainDate.Create(realm, date, md.Calendar, TemporalIntrinsics.For(realm).PlainDatePrototype));
        });
    }

    /// <summary>Spec CreateTemporalMonthDay. RangeError outside the limits.</summary>
    public static PlainMonthDayObject Create(JsRealm realm, IsoDate date, string calendar, JsObject prototype)
    {
        CheckLimits(realm, date);
        return new(prototype, date, calendar);
    }

    private static void CheckLimits(JsRealm realm, IsoDate date)
    {
        if (!TemporalMath.IsoDateWithinLimits(date))
        {
            throw TemporalBuiltins.RangeError(realm, "date is outside the supported range");
        }
    }

    /// <summary>Spec ToTemporalMonthDay. <paramref name="options"/> is the raw
    /// options argument (undefined when absent).</summary>
    public static PlainMonthDayObject ToTemporalMonthDay(JsRealm realm, JsValue item, JsValue options)
    {
        var proto = TemporalIntrinsics.For(realm).PlainMonthDayPrototype;
        if (item.IsObject)
        {
            if (item.AsObject is PlainMonthDayObject md)
            {
                TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
                return Create(realm, md.Date, md.Calendar, proto);
            }

            var calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, item.AsObject);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, item.AsObject, MonthDayFields,
                TemporalFieldNames.None, TemporalFieldNames.None, partial: false);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
            return Create(realm, TemporalCalendar.CalendarMonthDayFromFields(realm, calendar, fields, overflow), calendar, proto);
        }

        if (!item.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "a PlainMonthDay needs an object or a string");
        }

        if (!TemporalParse.TryParseIsoDateTime(item.AsString, IsoStringFormats.MonthDay, out var parsed))
        {
            throw TemporalBuiltins.RangeError(realm, $"invalid month-day string: {item.AsString}");
        }

        var id = parsed.Calendar ?? TemporalCalendar.Iso8601;
        if (!TemporalCalendar.TryCanonicalizeCalendar(id, out var canonical))
        {
            throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {id}");
        }

        TemporalOptions.GetTemporalOverflowOption(realm, TemporalOptions.GetOptionsObject(realm, options));
        if (canonical == TemporalCalendar.Iso8601)
        {
            return Create(realm, new IsoDate(1972, parsed.Month, parsed.Day), canonical, proto);
        }

        var isoDate = new IsoDate(parsed.Year!.Value, parsed.Month, parsed.Day);
        if (!TemporalMath.IsoDateWithinLimits(isoDate))
        {
            throw TemporalBuiltins.RangeError(realm, "date is outside the supported range");
        }

        var result = TemporalCalendar.IsoDateToFields(canonical, isoDate, TemporalFieldNames.Day);
        return Create(realm, TemporalCalendar.CalendarMonthDayFromFields(realm, canonical, result, Overflow.Constrain), canonical, proto);
    }

    /// <summary>Spec TemporalMonthDayToString.</summary>
    private static string ToIsoString(PlainMonthDayObject md, ShowCalendarName show)
    {
        var text = md.Date.Month.ToString("D2", CultureInfo.InvariantCulture) + "-" + md.Date.Day.ToString("D2", CultureInfo.InvariantCulture);
        if (show is ShowCalendarName.Always or ShowCalendarName.Critical || md.Calendar != TemporalCalendar.Iso8601)
        {
            text = TemporalFormat.PadIsoYear(md.Date.Year) + "-" + text;
        }

        return text + TemporalFormat.FormatCalendarAnnotation(md.Calendar, show);
    }
}
