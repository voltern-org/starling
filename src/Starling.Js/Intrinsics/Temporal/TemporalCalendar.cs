// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>One calendar's date algorithms. Dates cross this boundary as
/// ISO dates; the calendar projects them to its own fields.</summary>
internal interface ITemporalCalendar
{
    /// <summary>Canonical calendar identifier, such as "iso8601".</summary>
    string Id { get; }

    /// <summary>Spec CalendarISOToDate.</summary>
    CalendarDateRecord IsoToDate(IsoDate date);

    /// <summary>Spec CalendarDateToISO. Returns false for Reject on an invalid date.</summary>
    bool TryDateToIso(TemporalFields fields, Overflow overflow, out IsoDate result);

    /// <summary>Spec CalendarMonthDayToISOReferenceDate.</summary>
    bool TryMonthDayToIsoReferenceDate(TemporalFields fields, Overflow overflow, out IsoDate result);

    /// <summary>Spec CalendarDateAdd. Returns false for Reject or out-of-range results.</summary>
    bool TryDateAdd(IsoDate date, DateDuration duration, Overflow overflow, out IsoDate result);

    /// <summary>Spec CalendarDateUntil.</summary>
    DateDuration DateUntil(IsoDate one, IsoDate two, TemporalUnit largestUnit);
}

/// <summary>Calendar operations by identifier. Built-in calendars: iso8601.</summary>
internal static class TemporalCalendar
{
    public const string Iso8601 = "iso8601";

    /// <summary>Spec CanonicalizeCalendar: ASCII-lowercase, then aliases.
    /// False for an unsupported calendar.</summary>
    public static bool TryCanonicalizeCalendar(string id, out string canonical) => throw new NotImplementedException();

    /// <summary>The implementation of a canonical calendar id.</summary>
    public static ITemporalCalendar Get(string calendar) => throw new NotImplementedException();

    /// <summary>Spec ToTemporalCalendarIdentifier: a Temporal object's
    /// calendar, or a string parsed by ParseTemporalCalendarString.</summary>
    public static string ToTemporalCalendarIdentifier(JsRealm realm, JsValue temporalCalendarLike)
        => throw new NotImplementedException();

    /// <summary>Spec GetTemporalCalendarIdentifierWithISODefault.</summary>
    public static string GetTemporalCalendarIdentifierWithIsoDefault(JsRealm realm, JsObject item)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarFieldKeysPresent / CalendarExtraFields: the extra
    /// calendar fields (era, eraYear) that <paramref name="calendar"/> reads.</summary>
    public static TemporalFieldNames CalendarExtraFields(string calendar, TemporalFieldNames fieldNames)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarMergeFields.</summary>
    public static TemporalFields CalendarMergeFields(string calendar, TemporalFields fields, TemporalFields additionalFields)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarDateFromFields.</summary>
    public static IsoDate CalendarDateFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarYearMonthFromFields.</summary>
    public static IsoDate CalendarYearMonthFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarMonthDayFromFields.</summary>
    public static IsoDate CalendarMonthDayFromFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarDateAdd.</summary>
    public static IsoDate CalendarDateAdd(JsRealm realm, string calendar, IsoDate date, DateDuration duration, Overflow overflow)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarDateUntil.</summary>
    public static DateDuration CalendarDateUntil(string calendar, IsoDate one, IsoDate two, TemporalUnit largestUnit)
        => throw new NotImplementedException();

    /// <summary>Spec CalendarISOToDate.</summary>
    public static CalendarDateRecord CalendarIsoToDate(string calendar, IsoDate date) => throw new NotImplementedException();

    /// <summary>Spec ISODateToFields: fields of the given kind ("date",
    /// "year-month", "month-day").</summary>
    public static TemporalFields IsoDateToFields(string calendar, IsoDate date, TemporalFieldNames kind)
        => throw new NotImplementedException();
}
