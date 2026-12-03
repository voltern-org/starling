// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>Temporal objects in Intl.DateTimeFormat and the ECMA-402
/// <c>toLocaleString</c> methods of the Temporal types (Temporal proposal
/// §15: CreateDateTimeFormat formats per type, GetDateTimeFormat,
/// AdjustDateTimeStyleFormat and HandleDateTimeValue).</summary>
public static partial class IntlObj
{
    /// <summary>The format of each Temporal type; null where the formatter
    /// has no field that the type carries.</summary>
    private sealed class DtfTemporalFormats
    {
        public required DtfComponents? PlainDate { get; init; }

        public required DtfComponents? PlainYearMonth { get; init; }

        public required DtfComponents? PlainMonthDay { get; init; }

        public required DtfComponents? PlainTime { get; init; }

        public required DtfComponents PlainDateTime { get; init; }

        public required DtfComponents Instant { get; init; }
    }

    [Flags]
    private enum DtfFieldSet
    {
        None = 0,
        Weekday = 1,
        Era = 2,
        Year = 4,
        Month = 8,
        Day = 16,
        DayPeriod = 32,
        Hour = 64,
        Minute = 128,
        Second = 256,
        Fsd = 512,
        TimeZoneName = 1024,
        Date = Weekday | Year | Month | Day,
        Time = DayPeriod | Hour | Minute | Second | Fsd,
    }

    private static DtfTemporalFormats DtfTemporalFormatsFor(
        DtfComponents options, string? dateStyle, string? timeStyle, bool zoned, bool twoDigitHour)
    {
        if (dateStyle is not null || timeStyle is not null)
        {
            var best = DtfHourWidth(DtfStyleComponents(dateStyle, timeStyle), twoDigitHour);
            return new DtfTemporalFormats
            {
                PlainDate = dateStyle is null ? null : DtfKeep(best, DtfFieldSet.Date | DtfFieldSet.Era),
                PlainYearMonth = dateStyle is null ? null : DtfKeep(best, DtfFieldSet.Era | DtfFieldSet.Year | DtfFieldSet.Month),
                PlainMonthDay = dateStyle is null ? null : DtfKeep(best, DtfFieldSet.Month | DtfFieldSet.Day),
                PlainTime = timeStyle is null ? null : DtfKeep(best, DtfFieldSet.Time),
                PlainDateTime = DtfKeep(best, DtfFieldSet.Date | DtfFieldSet.Era | DtfFieldSet.Time),
                Instant = best,
            };
        }

        const DtfFieldSet yearMonth = DtfFieldSet.Year | DtfFieldSet.Month;
        const DtfFieldSet monthDay = DtfFieldSet.Month | DtfFieldSet.Day;
        const DtfFieldSet dateDefaults = DtfFieldSet.Year | DtfFieldSet.Month | DtfFieldSet.Day;
        const DtfFieldSet timeDefaults = DtfFieldSet.Hour | DtfFieldSet.Minute | DtfFieldSet.Second;
        const DtfFieldSet any = DtfFieldSet.Date | DtfFieldSet.Time;
        DtfComponents? Format(DtfFieldSet required, DtfFieldSet defaults, bool inheritAll, bool zonedDefaults)
            => GetDateTimeFormat(options, required, defaults, inheritAll, zonedDefaults) is { } c ? DtfHourWidth(c, twoDigitHour) : null;

        return new DtfTemporalFormats
        {
            PlainDate = Format(DtfFieldSet.Date, dateDefaults, inheritAll: false, zonedDefaults: false),
            PlainYearMonth = Format(yearMonth, yearMonth, inheritAll: false, zonedDefaults: false),
            PlainMonthDay = Format(monthDay, monthDay, inheritAll: false, zonedDefaults: false),
            PlainTime = Format(DtfFieldSet.Time, timeDefaults, inheritAll: false, zonedDefaults: false),
            PlainDateTime = Format(any, dateDefaults | timeDefaults, inheritAll: false, zonedDefaults: false)!.Value,
            Instant = Format(any, dateDefaults | timeDefaults, inheritAll: true, zoned)!.Value,
        };
    }

    /// <summary>GetDateTimeFormat; null when the options name fields but
    /// none that <paramref name="required"/> allows.</summary>
    private static DtfComponents? GetDateTimeFormat(
        DtfComponents options, DtfFieldSet required, DtfFieldSet defaults, bool inheritAll, bool zoned)
    {
        var present = DtfPresent(options);
        DtfComponents result;
        if (inheritAll)
        {
            result = options;
        }
        else
        {
            var inherited = (required & DtfFieldSet.Year) != 0 ? DtfFieldSet.Era : DtfFieldSet.None;
            result = DtfKeep(options, (required | inherited) & present);
        }

        var anyPresent = (present & (DtfFieldSet.Date | DtfFieldSet.Time)) != 0;
        if ((present & required) == 0)
        {
            if (anyPresent && !inheritAll)
            {
                return null;
            }

            result = result with
            {
                Year = (defaults & DtfFieldSet.Year) != 0 ? "numeric" : result.Year,
                Month = (defaults & DtfFieldSet.Month) != 0 ? "numeric" : result.Month,
                Day = (defaults & DtfFieldSet.Day) != 0 ? "numeric" : result.Day,
                Hour = (defaults & DtfFieldSet.Hour) != 0 ? "numeric" : result.Hour,
                Minute = (defaults & DtfFieldSet.Minute) != 0 ? "numeric" : result.Minute,
                Second = (defaults & DtfFieldSet.Second) != 0 ? "numeric" : result.Second,
                TimeZoneName = zoned ? result.TimeZoneName ?? "short" : result.TimeZoneName,
            };
        }

        return DtfBestFitTimeDigits(result);
    }

    private static DtfFieldSet DtfPresent(DtfComponents c)
    {
        var f = DtfFieldSet.None;
        f |= c.Weekday is null ? 0 : DtfFieldSet.Weekday;
        f |= c.Era is null ? 0 : DtfFieldSet.Era;
        f |= c.Year is null ? 0 : DtfFieldSet.Year;
        f |= c.Month is null ? 0 : DtfFieldSet.Month;
        f |= c.Day is null ? 0 : DtfFieldSet.Day;
        f |= c.DayPeriod is null ? 0 : DtfFieldSet.DayPeriod;
        f |= c.Hour is null ? 0 : DtfFieldSet.Hour;
        f |= c.Minute is null ? 0 : DtfFieldSet.Minute;
        f |= c.Second is null ? 0 : DtfFieldSet.Second;
        f |= c.Fsd == 0 ? 0 : DtfFieldSet.Fsd;
        f |= c.TimeZoneName is null ? 0 : DtfFieldSet.TimeZoneName;
        return f;
    }

    private static DtfComponents DtfKeep(DtfComponents c, DtfFieldSet keep) => new(
        (keep & DtfFieldSet.Weekday) != 0 ? c.Weekday : null,
        (keep & DtfFieldSet.Era) != 0 ? c.Era : null,
        (keep & DtfFieldSet.Year) != 0 ? c.Year : null,
        (keep & DtfFieldSet.Month) != 0 ? c.Month : null,
        (keep & DtfFieldSet.Day) != 0 ? c.Day : null,
        (keep & DtfFieldSet.DayPeriod) != 0 ? c.DayPeriod : null,
        (keep & DtfFieldSet.Hour) != 0 ? c.Hour : null,
        (keep & DtfFieldSet.Minute) != 0 ? c.Minute : null,
        (keep & DtfFieldSet.Second) != 0 ? c.Second : null,
        (keep & DtfFieldSet.Fsd) != 0 ? c.Fsd : 0,
        (keep & DtfFieldSet.TimeZoneName) != 0 ? c.TimeZoneName : null);

    /// <summary>The en best-fit rule of CreateDateTimeFormatState: minutes and
    /// seconds are two digits after another time field.</summary>
    private static DtfComponents DtfBestFitTimeDigits(DtfComponents c)
    {
        if (c.Hour is not null)
        {
            return c with
            {
                Minute = c.Minute is null ? null : "2-digit",
                Second = c.Second is null ? null : "2-digit",
            };
        }

        return c.Minute is not null && c.Second is not null ? c with { Minute = "2-digit", Second = "2-digit" } : c;
    }

    private static DtfComponents DtfHourWidth(DtfComponents c, bool twoDigitHour)
        => twoDigitHour && c.Hour is not null ? c with { Hour = "2-digit" } : c;

    private static bool IsTemporalObject(JsValue value)
        => value.IsObject && value.AsObject is PlainDateObject or PlainTimeObject or PlainDateTimeObject
            or ZonedDateTimeObject or PlainYearMonthObject or PlainMonthDayObject or InstantObject;

    /// <summary>ToDateTimeFormattable without the TimeClip of numbers.</summary>
    private static JsValue DtfToFormattable(JsRealm realm, JsValue value)
        => IsTemporalObject(value) ? value : JsValue.Number(DtfCoerceTime(realm, value));

    /// <summary>The format function and formatToParts: PartitionDateTimePattern
    /// of a date argument.</summary>
    private static List<DtPart> DtfFormatValue(JsRealm realm, DateTimeFormatState st, JsValue date)
    {
        if (date.IsUndefined)
        {
            return PartitionDateTimeParts(st, st.Format, DtfClipDateArg(realm, date), isPlain: false);
        }

        var (c, ms, isPlain) = DtfHandleValue(realm, st, DtfToFormattable(realm, date));
        return PartitionDateTimeParts(st, c, ms, isPlain);
    }

    private static (List<DtPart> X, List<DtPart> Y, DtfComponents Format) DtfRangeValues(
        JsRealm realm, DateTimeFormatState st, JsValue start, JsValue end)
    {
        var x = DtfToFormattable(realm, start);
        var y = DtfToFormattable(realm, end);
        if ((IsTemporalObject(x) || IsTemporalObject(y))
            && (!IsTemporalObject(x) || !IsTemporalObject(y) || x.AsObject.GetType() != y.AsObject.GetType()))
        {
            throw new JsThrow(realm.NewTypeError("Intl.DateTimeFormat range formatting requires two values of the same type"));
        }

        var (cx, msx, plain) = DtfHandleValue(realm, st, x);
        var (_, msy, _) = DtfHandleValue(realm, st, y);
        return (PartitionDateTimeParts(st, cx, msx, plain), PartitionDateTimeParts(st, cx, msy, plain), cx);
    }

    /// <summary>HandleDateTimeValue: the format, epoch milliseconds and
    /// wall-clock flag for a Number or a Temporal object.</summary>
    private static (DtfComponents Format, double Ms, bool IsPlain) DtfHandleValue(JsRealm realm, DateTimeFormatState st, JsValue x)
    {
        var formats = st.TemporalFormats;
        if (!x.IsObject)
        {
            return (st.Format, DtfTimeClip(realm, x.AsNumber), false);
        }

        switch (x.AsObject)
        {
            case PlainDateObject date:
                DtfRequireCalendar(realm, st, date.Calendar, allowIso: true);
                return (DtfRequireFormat(realm, formats.PlainDate), DtfPlainMs(date.Date, 12, 0, 0, 0), true);
            case PlainYearMonthObject yearMonth:
                DtfRequireCalendar(realm, st, yearMonth.Calendar, allowIso: false);
                return (DtfRequireFormat(realm, formats.PlainYearMonth), DtfPlainMs(yearMonth.Date, 12, 0, 0, 0), true);
            case PlainMonthDayObject monthDay:
                DtfRequireCalendar(realm, st, monthDay.Calendar, allowIso: false);
                return (DtfRequireFormat(realm, formats.PlainMonthDay), DtfPlainMs(monthDay.Date, 12, 0, 0, 0), true);
            case PlainTimeObject time:
                {
                    var t = time.Time;
                    var ms = DtfPlainMs(new IsoDate(1970, 1, 1), t.Hour, t.Minute, t.Second, t.Millisecond);
                    return (DtfRequireFormat(realm, formats.PlainTime), ms, true);
                }

            case PlainDateTimeObject dateTime:
                {
                    DtfRequireCalendar(realm, st, dateTime.Calendar, allowIso: true);
                    var t = dateTime.DateTime.Time;
                    return (formats.PlainDateTime, DtfPlainMs(dateTime.DateTime.Date, t.Hour, t.Minute, t.Second, t.Millisecond), true);
                }

            case InstantObject instant:
                return (formats.Instant, DtfEpochMs(instant.EpochNs), false);
            default:
                throw new JsThrow(realm.NewTypeError("Intl.DateTimeFormat cannot format a Temporal.ZonedDateTime; use its toLocaleString"));
        }
    }

    private static DtfComponents DtfRequireFormat(JsRealm realm, DtfComponents? format)
        => format ?? throw new JsThrow(realm.NewTypeError("The Intl.DateTimeFormat options have no field of this Temporal type"));

    private static void DtfRequireCalendar(JsRealm realm, DateTimeFormatState st, string calendar, bool allowIso)
    {
        if (calendar != st.Calendar && !(allowIso && calendar == "iso8601"))
        {
            throw new JsThrow(realm.NewRangeError($"Calendar \"{calendar}\" does not match the Intl.DateTimeFormat calendar \"{st.Calendar}\""));
        }
    }

    private static double DtfPlainMs(IsoDate date, int hour, int minute, int second, int millisecond)
        => DtfDaysFromCivil(date.Year, date.Month, date.Day) * 86_400_000d
            + hour * 3_600_000d + minute * 60_000d + second * 1_000d + millisecond;

    private static double DtfEpochMs(BigInteger epochNs)
    {
        var ms = BigInteger.DivRem(epochNs, 1_000_000, out var rem);
        return (double)(rem.Sign < 0 ? ms - 1 : ms);
    }

    /// <summary>The ECMA-402 <c>toLocaleString</c> of a Temporal object whose
    /// type the caller has checked.</summary>
    internal static string TemporalToLocaleString(JsRealm realm, JsObject temporal, JsValue[] args)
    {
        var locales = args.Length > 0 ? args[0] : JsValue.Undefined;
        var options = args.Length > 1 ? args[1] : JsValue.Undefined;
        switch (temporal)
        {
            case DurationObject duration:
                {
                    var state = CreateDurationFormatState(realm, locales, options);
                    var d = duration.Value;
                    double[] record =
                    [
                        d.Years, d.Months, d.Weeks, d.Days, d.Hours, d.Minutes, d.Seconds,
                        d.Milliseconds, d.Microseconds, d.Nanoseconds,
                    ];
                    var sb = new System.Text.StringBuilder();
                    foreach (var part in PartitionDurationFormatPattern(realm, state, record))
                    {
                        sb.Append(part.Value);
                    }

                    return sb.ToString();
                }

            case ZonedDateTimeObject zoned:
                {
                    var st = CreateDateTimeFormatState(realm, locales, options, "any", "all", zoned.TimeZone.Identifier);
                    if (zoned.Calendar != "iso8601" && zoned.Calendar != st.Calendar)
                    {
                        throw new JsThrow(realm.NewRangeError($"Calendar \"{zoned.Calendar}\" does not match the locale calendar \"{st.Calendar}\""));
                    }

                    return DtfJoinParts(PartitionDateTimeParts(st, st.TemporalFormats.Instant, DtfEpochMs(zoned.EpochNs), isPlain: false));
                }

            default:
                {
                    var (required, defaults) = temporal switch
                    {
                        PlainDateObject or PlainYearMonthObject or PlainMonthDayObject => ("date", "date"),
                        PlainTimeObject => ("time", "time"),
                        _ => ("any", "all"),
                    };
                    var st = CreateDateTimeFormatState(realm, locales, options, required, defaults, null);
                    var (c, ms, isPlain) = DtfHandleValue(realm, st, JsValue.Object(temporal));
                    return DtfJoinParts(PartitionDateTimeParts(st, c, ms, isPlain));
                }
        }
    }
}
