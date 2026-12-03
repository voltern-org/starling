// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Calendar operations by identifier. Built-in calendars: iso8601,
/// gregory, buddhist, roc, japanese, coptic, ethiopic, ethioaa, indian,
/// persian, islamic-civil and islamic-tbla.</summary>
internal static class TemporalCalendar
{
    public const string Iso8601 = "iso8601";

    /// <summary>Spec CanonicalizeCalendar: ASCII-lowercase, then aliases.
    /// False for an unsupported calendar.</summary>
    public static bool TryCanonicalizeCalendar(string id, out string canonical)
    {
        canonical = CalendarSystem.Canonicalize(id)!;
        return canonical is not null;
    }

    /// <summary>The calendar argument of a Temporal constructor: undefined is
    /// iso8601, a non-string is a TypeError, an unknown id a RangeError.</summary>
    public static string CanonicalizeCalendarArgument(JsRealm realm, JsValue calendar)
    {
        if (calendar.IsUndefined)
        {
            return Iso8601;
        }

        if (!calendar.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "calendar must be a string");
        }

        return TryCanonicalizeCalendar(calendar.AsString, out var canonical)
            ? canonical
            : throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {calendar.AsString}");
    }

    /// <summary>The implementation of a canonical calendar id.</summary>
    public static CalendarSystem Get(string calendar) => CalendarSystem.ForId(calendar);

    /// <summary>Spec ToTemporalCalendarIdentifier: a Temporal object's
    /// calendar, or a string parsed by ParseTemporalCalendarString.</summary>
    public static string ToTemporalCalendarIdentifier(JsRealm realm, JsValue temporalCalendarLike)
    {
        if (temporalCalendarLike.IsObject && SlotCalendar(temporalCalendarLike.AsObject) is { } slot)
        {
            return slot;
        }

        if (!temporalCalendarLike.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "calendar must be a string or a Temporal object");
        }

        var text = temporalCalendarLike.AsString;
        if (!TemporalParse.TryParseTemporalCalendarString(text, out var id))
        {
            throw TemporalBuiltins.RangeError(realm, $"invalid calendar: {text}");
        }

        return TryCanonicalizeCalendar(id, out var canonical)
            ? canonical
            : throw TemporalBuiltins.RangeError(realm, $"unsupported calendar: {id}");
    }

    /// <summary>Spec GetTemporalCalendarIdentifierWithISODefault.</summary>
    public static string GetTemporalCalendarIdentifierWithIsoDefault(JsRealm realm, JsObject item)
    {
        if (SlotCalendar(item) is { } slot)
        {
            return slot;
        }

        var calendarLike = AbstractOperations.Get(realm.ActiveVm, item, "calendar");
        return calendarLike.IsUndefined ? Iso8601 : ToTemporalCalendarIdentifier(realm, calendarLike);
    }

    private static string? SlotCalendar(JsObject o) => o switch
    {
        PlainDateObject d => d.Calendar,
        PlainDateTimeObject dt => dt.Calendar,
        PlainMonthDayObject md => md.Calendar,
        PlainYearMonthObject ym => ym.Calendar,
        ZonedDateTimeObject z => z.Calendar,
        _ => null,
    };

    /// <summary>Spec CalendarExtraFields: the extra calendar fields (era,
    /// eraYear) that <paramref name="calendar"/> reads when
    /// <paramref name="fieldNames"/> includes year.</summary>
    public static TemporalFieldNames CalendarExtraFields(string calendar, TemporalFieldNames fieldNames) =>
        CalendarSystem.ForId(calendar).HasEras && fieldNames.HasFlag(TemporalFieldNames.Year)
            ? TemporalFieldNames.Era | TemporalFieldNames.EraYear
            : TemporalFieldNames.None;

    /// <summary>Spec CalendarMergeFields.</summary>
    public static TemporalFields CalendarMergeFields(string calendar, TemporalFields fields, TemporalFields additionalFields)
    {
        var merged = CalendarSystem.ForId(calendar).MergeFields(ToCalendarFields(fields), ToCalendarFields(additionalFields));
        var result = fields with
        {
            Hour = additionalFields.Hour ?? fields.Hour,
            Minute = additionalFields.Minute ?? fields.Minute,
            Second = additionalFields.Second ?? fields.Second,
            Millisecond = additionalFields.Millisecond ?? fields.Millisecond,
            Microsecond = additionalFields.Microsecond ?? fields.Microsecond,
            Nanosecond = additionalFields.Nanosecond ?? fields.Nanosecond,
            Offset = additionalFields.Offset ?? fields.Offset,
            TimeZone = additionalFields.TimeZone ?? fields.TimeZone,
        };
        CopyDateFields(merged, result);
        return result;
    }

    /// <summary>Spec CalendarDateFromFields.</summary>
    public static IsoDate CalendarDateFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
    {
        var cal = CalendarSystem.ForId(calendar);
        var f = ToCalendarFields(fields);
        var days = Run(realm, () =>
        {
            cal.ResolveFields(f, CalendarFieldsType.Date);
            return cal.DateToEpochDays(f, overflow == Overflow.Reject);
        });
        return CalendarSystem.DateWithinLimits(days)
            ? ToIsoDate(days)
            : throw TemporalBuiltins.RangeError(realm, "date is outside the supported range");
    }

    /// <summary>Spec CalendarYearMonthFromFields.</summary>
    public static IsoDate CalendarYearMonthFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
    {
        var cal = CalendarSystem.ForId(calendar);
        var f = ToCalendarFields(fields);
        f.Day = 1;
        var days = Run(realm, () =>
        {
            cal.ResolveFields(f, CalendarFieldsType.YearMonth);
            return cal.DateToEpochDays(f, overflow == Overflow.Reject);
        });
        var iso = TemporalMath.EpochDaysToIsoDate(Math.Clamp(days, -1_000_000_000L, 1_000_000_000L));
        return TemporalMath.IsoYearMonthWithinLimits(iso.Year, iso.Month)
            ? iso
            : throw TemporalBuiltins.RangeError(realm, "year and month are outside the supported range");
    }

    /// <summary>Spec CalendarMonthDayFromFields.</summary>
    public static IsoDate CalendarMonthDayFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
    {
        var cal = CalendarSystem.ForId(calendar);
        var f = ToCalendarFields(fields);
        var days = Run(realm, () =>
        {
            cal.ResolveFields(f, CalendarFieldsType.MonthDay);
            return cal.MonthDayToReferenceEpochDays(f, overflow == Overflow.Reject);
        });
        return ToIsoDate(days);
    }

    /// <summary>Spec CalendarDateAdd.</summary>
    public static IsoDate CalendarDateAdd(JsRealm realm, string calendar, IsoDate date, DateDuration duration, Overflow overflow)
    {
        var cal = CalendarSystem.ForId(calendar);
        var days = Run(realm, () => cal.DateAddChecked(date, duration, overflow));
        return ToIsoDate(days);
    }

    /// <summary>Spec CalendarDateUntil.</summary>
    public static DateDuration CalendarDateUntil(string calendar, IsoDate one, IsoDate two, TemporalUnit largestUnit) =>
        CalendarSystem.ForId(calendar).DateUntil(one, two, largestUnit);

    /// <summary>Spec CalendarISOToDate.</summary>
    public static CalendarDateRecord CalendarIsoToDate(string calendar, IsoDate date) =>
        CalendarSystem.ForId(calendar).IsoToDate(date);

    /// <summary>Spec ISODateToFields: the month code, plus the year when
    /// <paramref name="kind"/> has <see cref="TemporalFieldNames.Year"/> and
    /// the day when it has <see cref="TemporalFieldNames.Day"/>.</summary>
    public static TemporalFields IsoDateToFields(string calendar, IsoDate date, TemporalFieldNames kind)
    {
        var record = CalendarIsoToDate(calendar, date);
        return new TemporalFields
        {
            MonthCode = record.MonthCode,
            Year = kind.HasFlag(TemporalFieldNames.Year) ? record.Year : null,
            Day = kind.HasFlag(TemporalFieldNames.Day) ? record.Day : null,
        };
    }

    // ---- conversions between the shared records and the calendar layer ----

    internal static IsoDate ToIsoDate(long epochDays) => TemporalMath.EpochDaysToIsoDate(epochDays);

    internal static long ToEpochDays(IsoDate date) => TemporalMath.IsoDateToEpochDays(date.Year, date.Month, date.Day);

    // Field values are integral doubles; values past ±2^53 are beyond every limit.
    // Every integral double from 2**56 up is a leap year, and so is 1e18, so the
    // clamp keeps the leap status that an ISO month-day reads from its year.
    private static long? ToLong(double? value) => value is { } v ? (long)Math.Clamp(v, -1e18, 1e18) : null;

    internal static CalendarFields ToCalendarFields(TemporalFields fields)
    {
        MonthCode? code = null;
        if (fields.MonthCode is { } s)
        {
            // PrepareCalendarFields has already checked the syntax.
            MonthCode.TryParse(s, out var parsed);
            code = parsed;
        }

        return new CalendarFields
        {
            Era = fields.Era,
            EraYear = ToLong(fields.EraYear),
            Year = ToLong(fields.Year),
            Month = ToLong(fields.Month),
            MonthCode = code,
            Day = ToLong(fields.Day),
        };
    }

    private static void CopyDateFields(CalendarFields from, TemporalFields to)
    {
        to.Era = from.Era;
        to.EraYear = from.EraYear;
        to.Year = from.Year;
        to.Month = from.Month;
        to.MonthCode = from.MonthCode?.ToString();
        to.Day = from.Day;
    }

    private static T Run<T>(JsRealm realm, Func<T> op)
    {
        try
        {
            return op();
        }
        catch (CalendarException e)
        {
            throw e.IsRangeError ? TemporalBuiltins.RangeError(realm, e.Message) : TemporalBuiltins.TypeError(realm, e.Message);
        }
        catch (OverflowException)
        {
            throw TemporalBuiltins.RangeError(realm, "date is outside the supported range");
        }
    }
}

/// <summary>Calendar operations over the shared ISO records.</summary>
internal abstract partial class CalendarSystem
{
    /// <summary>Spec CalendarISOToDate.</summary>
    public CalendarDateRecord IsoToDate(IsoDate date)
    {
        var epochDays = TemporalCalendar.ToEpochDays(date);
        var ymd = FromEpochDays(epochDays);
        var (era, eraYear) = EraOf(ymd);
        var (week, weekYear) = WeekOfYear(ymd, epochDays);
        return new CalendarDateRecord
        {
            Era = era,
            EraYear = eraYear,
            Year = ymd.Year,
            Month = ymd.Month,
            MonthCode = MonthCodeOf(ymd.Year, ymd.Month).ToString(),
            Day = ymd.Day,
            DayOfWeek = TemporalMath.IsoDayOfWeek(date),
            DayOfYear = (int)(epochDays - ToEpochDays(ymd.Year, 1, 1)) + 1,
            WeekOfYear = week,
            YearOfWeek = weekYear,
            DaysInWeek = 7,
            DaysInMonth = DaysInMonth(ymd.Year, ymd.Month),
            DaysInYear = DaysInYear(ymd.Year),
            MonthsInYear = MonthsInYear(ymd.Year),
            InLeapYear = InLeapYear(ymd.Year),
        };
    }

    /// <summary>Spec CalendarDateToISO with field resolution. False when the
    /// fields are invalid, rejected, or outside the date limits.</summary>
    public bool TryDateToIso(TemporalFields fields, Overflow overflow, out IsoDate result)
    {
        try
        {
            var f = TemporalCalendar.ToCalendarFields(fields);
            ResolveFields(f, CalendarFieldsType.Date);
            var days = DateToEpochDays(f, overflow == Overflow.Reject);
            result = TemporalCalendar.ToIsoDate(days);
            return DateWithinLimits(days);
        }
        catch (CalendarException)
        {
            result = default;
            return false;
        }
    }

    /// <summary>Spec CalendarMonthDayToISOReferenceDate with field resolution.</summary>
    public bool TryMonthDayToIsoReferenceDate(TemporalFields fields, Overflow overflow, out IsoDate result)
    {
        try
        {
            var f = TemporalCalendar.ToCalendarFields(fields);
            ResolveFields(f, CalendarFieldsType.MonthDay);
            result = TemporalCalendar.ToIsoDate(MonthDayToReferenceEpochDays(f, overflow == Overflow.Reject));
            return true;
        }
        catch (CalendarException)
        {
            result = default;
            return false;
        }
    }

    /// <summary>Spec CalendarDateAdd. False when rejected or outside the date limits.</summary>
    public bool TryDateAdd(IsoDate date, DateDuration duration, Overflow overflow, out IsoDate result)
    {
        try
        {
            result = TemporalCalendar.ToIsoDate(DateAddChecked(date, duration, overflow));
            return true;
        }
        catch (Exception e) when (e is CalendarException or OverflowException)
        {
            result = default;
            return false;
        }
    }

    /// <summary>CalendarDateAdd with the date limits; throws <see cref="CalendarException"/>.</summary>
    internal long DateAddChecked(IsoDate date, DateDuration duration, Overflow overflow)
    {
        // Durations are valid, so each field is below 2^32 years or months, or 2^53 days.
        if (Math.Abs(duration.Weeks) > 1e15 || Math.Abs(duration.Days) > 1e15)
        {
            throw CalendarException.Range("date is outside the supported range");
        }

        var days = DateAdd(TemporalCalendar.ToEpochDays(date), (long)duration.Years, (long)duration.Months,
            (long)duration.Weeks, (long)duration.Days, overflow == Overflow.Reject);
        return DateWithinLimits(days) ? days : throw CalendarException.Range("date is outside the supported range");
    }

    /// <summary>Spec CalendarDateUntil.</summary>
    public DateDuration DateUntil(IsoDate one, IsoDate two, TemporalUnit largestUnit) =>
        DateUntil(TemporalCalendar.ToEpochDays(one), TemporalCalendar.ToEpochDays(two), largestUnit);
}
