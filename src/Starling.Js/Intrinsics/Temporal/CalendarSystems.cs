// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Floored division, as calendar formulas need for dates before their epoch.</summary>
internal static class CalendarMath
{
    public static long FloorDiv(long a, long b) => Math.DivRem(a, b) is var (q, r) && r != 0 && ((r < 0) != (b < 0)) ? q - 1 : q;

    public static long FloorMod(long a, long b) => a - (FloorDiv(a, b) * b);
}

/// <summary>A month code such as <c>M01</c> or <c>M05L</c>, parsed.</summary>
internal readonly record struct MonthCode(int Number, bool IsLeap)
{
    /// <summary>ParseMonthCode syntax: <c>M00L</c>, <c>M0[1-9]L?</c>, <c>M[1-9][0-9]L?</c>.</summary>
    public static bool TryParse(string s, out MonthCode code)
    {
        code = default;
        if (s.Length is not (3 or 4) || s[0] != 'M' || !char.IsAsciiDigit(s[1]) || !char.IsAsciiDigit(s[2]))
        {
            return false;
        }

        var leap = s.Length == 4;
        if (leap && s[3] != 'L')
        {
            return false;
        }

        var n = ((s[1] - '0') * 10) + (s[2] - '0');
        if (n == 0 && !leap)
        {
            return false;
        }

        code = new MonthCode(n, leap);
        return true;
    }

    public override string ToString() =>
        "M" + Number.ToString("D2", CultureInfo.InvariantCulture) + (IsLeap ? "L" : "");
}

/// <summary>A date in a calendar's own reckoning. <see cref="Month"/> is the
/// 1-based ordinal month within <see cref="Year"/>.</summary>
internal readonly record struct CalendarYmd(int Year, int Month, int Day);

/// <summary>One built-in calendar. Every calendar converts through ISO epoch
/// days, so adding a calendar means implementing the conversions and the
/// month table; the generic Temporal operations (field resolution, date add,
/// date until) work on this surface for every calendar.</summary>
internal abstract partial class CalendarSystem
{
    public abstract string Id { get; }

    public abstract CalendarYmd FromEpochDays(long epochDays);

    /// <summary>Epoch days of a valid calendar date.</summary>
    public abstract long ToEpochDays(int year, int month, int day);

    public abstract int MonthsInYear(int year);

    public abstract int DaysInMonth(int year, int month);

    public abstract bool InLeapYear(int year);

    public virtual int DaysInYear(int year)
    {
        var n = 0;
        var months = MonthsInYear(year);
        for (var m = 1; m <= months; m++)
        {
            n += DaysInMonth(year, m);
        }

        return n;
    }

    /// <summary>The largest month code number the calendar uses (12, or 13 for
    /// the Coptic and Ethiopian calendars).</summary>
    public virtual int MaxMonthCodeNumber => 12;

    public virtual MonthCode MonthCodeOf(int year, int month) => new(month, false);

    /// <summary>True when the code names a month of this calendar in some year.</summary>
    public virtual bool IsValidMonthCode(MonthCode code) =>
        !code.IsLeap && code.Number >= 1 && code.Number <= MaxMonthCodeNumber;

    /// <summary>The ordinal month of a valid month code in a year. Returns
    /// false when the code is a leap month that this year does not have;
    /// <paramref name="month"/> then holds the constrained month.</summary>
    public virtual bool TryMonthFromCode(int year, MonthCode code, out int month)
    {
        month = code.Number;
        return true;
    }

    public virtual bool HasEras => false;

    /// <summary>The era and era year of a date, or nulls for calendars without eras.</summary>
    public virtual (string? Era, int? EraYear) EraOf(CalendarYmd date) => (null, null);

    /// <summary>The calendar year for an era and era year, or null when the era
    /// does not belong to this calendar. Aliases such as <c>ad</c> are accepted.</summary>
    public virtual int? YearFromEra(string era, long eraYear) => null;

    /// <summary>Week of year and week-calendar year; nulls for calendars
    /// without a well-defined week calendar.</summary>
    public virtual (int? Week, int? Year) WeekOfYear(CalendarYmd date, long epochDays) => (null, null);

    public long ToEpochDays(CalendarYmd d) => ToEpochDays(d.Year, d.Month, d.Day);

    /// <summary>Balances a year and an ordinal month that may fall outside the year.</summary>
    public virtual (long Year, int Month) BalanceYearMonth(long year, long month)
    {
        // Constant-length years balance arithmetically.
        var months = MonthsInYear((int)Math.Clamp(year, int.MinValue, int.MaxValue));
        var y = year + CalendarMath.FloorDiv(month - 1, months);
        var m = (int)CalendarMath.FloorMod(month - 1, months) + 1;
        return (y, m);
    }

    // ---- Calendar registry -------------------------------------------------

    private static readonly Dictionary<string, CalendarSystem> s_byId = new(StringComparer.Ordinal)
    {
        ["iso8601"] = IsoCalendar.Instance,
        ["gregory"] = new GregorianCalendar("gregory", 0, "ce", "bce", ["ad"], ["bc"]),
        ["buddhist"] = new GregorianCalendar("buddhist", 543, "be", null, [], []),
        ["roc"] = new GregorianCalendar("roc", -1911, "roc", "broc", ["minguo"], ["before-roc", "minguo-qian"]),
        ["japanese"] = new JapaneseCalendar(),
        ["coptic"] = new CopticFamilyCalendar("coptic", CopticFamilyCalendar.CopticEpochRd, 0),
        ["ethiopic"] = new CopticFamilyCalendar("ethiopic", CopticFamilyCalendar.EthiopicEpochRd, 0),
        ["ethioaa"] = new CopticFamilyCalendar("ethioaa", CopticFamilyCalendar.EthiopicEpochRd, 5500),
        ["indian"] = new IndianCalendar(),
        ["persian"] = new PersianCalendar(),
        ["islamic-civil"] = new TabularIslamicCalendar("islamic-civil", TabularIslamicCalendar.CivilEpochRd),
        ["islamic-tbla"] = new TabularIslamicCalendar("islamic-tbla", TabularIslamicCalendar.CivilEpochRd - 1),
        ["hebrew"] = new HebrewCalendar(),
        ["islamic-umalqura"] = new UmmAlQuraCalendar(),
    };

    /// <summary>CanonicalizeCalendar: ASCII-lowercase, map aliases, and check
    /// that the calendar is available. Returns null for an unknown id.</summary>
    public static string? Canonicalize(string id)
    {
        var lower = id.ToLowerInvariant();
        if (lower.Length != id.Length)
        {
            return null;
        }

        for (var i = 0; i < lower.Length; i++)
        {
            // ToLowerInvariant maps non-ASCII letters too; the spec only lowercases ASCII.
            if (lower[i] > 0x7F || (id[i] > 0x7F && id[i] != lower[i]))
            {
                return null;
            }
        }

        lower = lower switch
        {
            "islamicc" => "islamic-civil",
            "ethiopic-amete-alem" => "ethioaa",
            "gregorian" => "gregory",
            _ => lower,
        };
        // Calendars not implemented yet (chinese, dangi, hebrew, islamic-umalqura)
        // are rejected like unknown ones, so no operation meets a missing calendar.
        return s_byId.ContainsKey(lower) ? lower : null;
    }

    /// <summary>The implementation of a canonical id.</summary>
    public static CalendarSystem ForId(string canonicalId) => s_byId[canonicalId];
}

internal sealed class IsoCalendar : CalendarSystem
{
    public static readonly IsoCalendar Instance = new();

    public override string Id => "iso8601";

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var (y, m, d) = TemporalMath.EpochDaysToIsoDate(epochDays);
        return new CalendarYmd(y, m, d);
    }

    public override long ToEpochDays(int year, int month, int day) => TemporalMath.IsoDateToEpochDays(year, month, day);

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) => TemporalMath.IsoDaysInMonth(year, month);

    public override int DaysInYear(int year) => TemporalMath.IsLeapYear(year) ? 366 : 365;

    public override bool InLeapYear(int year) => TemporalMath.IsLeapYear(year);

    public override (int? Week, int? Year) WeekOfYear(CalendarYmd date, long epochDays)
    {
        var (w, y) = TemporalMath.IsoWeekOfYear(new IsoDate(date.Year, date.Month, date.Day));
        return (w, y);
    }
}

/// <summary>Calendars that share ISO months and days and shift the year:
/// gregory, buddhist and roc.</summary>
internal class GregorianCalendar(string id, int yearOffset, string era, string? inverseEra, string[] eraAliases, string[] inverseEraAliases) : CalendarSystem
{
    public override string Id => id;

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var (y, m, d) = TemporalMath.EpochDaysToIsoDate(epochDays);
        return new CalendarYmd(y + yearOffset, m, d);
    }

    public override long ToEpochDays(int year, int month, int day) => TemporalMath.IsoDateToEpochDays((long)year - yearOffset, month, day);

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) => TemporalMath.IsoDaysInMonth((int)((long)year - yearOffset), month);

    public override bool InLeapYear(int year) => TemporalMath.IsLeapYear((int)((long)year - yearOffset));

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) =>
        inverseEra is not null && date.Year < 1 ? (inverseEra, 1 - date.Year) : (era, date.Year);

    public override int? YearFromEra(string eraName, long eraYear)
    {
        if (eraName == era || Array.IndexOf(eraAliases, eraName) >= 0)
        {
            return ClampYear(eraYear);
        }

        if (inverseEra is not null && (eraName == inverseEra || Array.IndexOf(inverseEraAliases, eraName) >= 0))
        {
            return ClampYear(1 - eraYear);
        }

        return null;
    }

    // Years beyond any representable Temporal date; callers reject them by the date limits.
    protected static int ClampYear(long y) => (int)Math.Clamp(y, -1_000_000, 1_000_000);
}

/// <summary>The Japanese calendar: ISO months and days, eras from Meiji 6
/// (1873, when Japan adopted the Gregorian calendar) and ce/bce before it.</summary>
internal sealed class JapaneseCalendar() : GregorianCalendar("japanese", 0, "ce", "bce", ["ad"], ["bc"])
{
    private static readonly (string Name, int Year, int Month, int Day)[] s_eras =
    [
        ("reiwa", 2019, 5, 1),
        ("heisei", 1989, 1, 8),
        ("showa", 1926, 12, 25),
        ("taisho", 1912, 7, 30),
        ("meiji", 1868, 10, 23),
    ];

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date)
    {
        if (date.Year >= 1873)
        {
            foreach (var (name, y, m, d) in s_eras)
            {
                if ((date.Year, date.Month, date.Day).CompareTo((y, m, d)) >= 0)
                {
                    return (name, date.Year - y + 1);
                }
            }
        }

        return base.EraOf(date);
    }

    public override int? YearFromEra(string eraName, long eraYear)
    {
        foreach (var (name, y, _, _) in s_eras)
        {
            if (name == eraName)
            {
                return ClampYear(y + eraYear - 1);
            }
        }

        return base.YearFromEra(eraName, eraYear);
    }
}

/// <summary>Coptic and Ethiopian calendars: twelve 30-day months and a
/// thirteenth month of 5 or 6 days. Formulas from Calendrical Calculations.</summary>
internal sealed class CopticFamilyCalendar(string id, long epochRd, int yearOffset) : CalendarSystem
{
    public const long CopticEpochRd = 103605;
    public const long EthiopicEpochRd = 2796;
    private const long UnixEpochRd = 719163;

    public override string Id => id;

    public override int MaxMonthCodeNumber => 13;

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var rd = epochDays + UnixEpochRd;
        var year = CalendarMath.FloorDiv((4 * (rd - epochRd)) + 1463, 1461);
        var month = (int)((rd - FixedFrom(year, 1, 1)) / 30) + 1;
        var day = (int)(rd + 1 - FixedFrom(year, month, 1));
        return new CalendarYmd((int)(year + yearOffset), month, day);
    }

    public override long ToEpochDays(int year, int month, int day) => FixedFrom((long)year - yearOffset, month, day) - UnixEpochRd;

    private long FixedFrom(long year, int month, int day) =>
        epochRd - 1 + (365 * (year - 1)) + CalendarMath.FloorDiv(year, 4) + (30 * (month - 1)) + day;

    public override int MonthsInYear(int year) => 13;

    public override int DaysInMonth(int year, int month) => month < 13 ? 30 : InLeapYear(year) ? 6 : 5;

    public override bool InLeapYear(int year) => CalendarMath.FloorMod((long)year - yearOffset, 4) == 3;

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => id switch
    {
        "coptic" => ("am", date.Year),
        "ethioaa" => ("aa", date.Year),
        _ => date.Year > 0 ? ("am", date.Year) : ("aa", date.Year + 5500),
    };

    public override int? YearFromEra(string era, long eraYear) => (id, era) switch
    {
        ("coptic", "am") or ("ethioaa", "aa") or ("ethiopic", "am") => (int)Math.Clamp(eraYear, -1_000_000, 1_000_000),
        ("ethiopic", "aa") => (int)Math.Clamp(eraYear - 5500, -1_000_000, 1_000_000),
        _ => null,
    };
}

/// <summary>The Indian national (Saka) calendar as ICU defines it.</summary>
internal sealed class IndianCalendar : CalendarSystem
{
    public override string Id => "indian";

    private static long StartOfYear(long sakaYear)
    {
        var g = sakaYear + 78;
        return TemporalMath.IsoDateToEpochDays(g, 3, TemporalMath.IsLeapYear((int)g) ? 21 : 22);
    }

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var (gy, _, _) = TemporalMath.EpochDaysToIsoDate(epochDays);
        long year = gy - 78;
        if (epochDays < StartOfYear(year))
        {
            year--;
        }

        var dayInYear = (int)(epochDays - StartOfYear(year));
        var y = (int)year;
        var month = 1;
        while (dayInYear >= DaysInMonth(y, month))
        {
            dayInYear -= DaysInMonth(y, month);
            month++;
        }

        return new CalendarYmd(y, month, dayInYear + 1);
    }

    public override long ToEpochDays(int year, int month, int day)
    {
        var days = StartOfYear(year);
        for (var m = 1; m < month; m++)
        {
            days += DaysInMonth(year, m);
        }

        return days + day - 1;
    }

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) => month switch
    {
        1 => InLeapYear(year) ? 31 : 30,
        <= 6 => 31,
        _ => 30,
    };

    public override bool InLeapYear(int year) => TemporalMath.IsLeapYear((int)((long)year + 78));

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => ("shaka", date.Year);

    public override int? YearFromEra(string era, long eraYear) =>
        era == "shaka" ? (int)Math.Clamp(eraYear, -1_000_000, 1_000_000) : null;
}

/// <summary>The Persian (Solar Hijri) calendar: the 33-year arithmetic rule
/// that ICU uses, corrected by the official Nowruz dates for 1206 to 1498 AP.</summary>
internal sealed class PersianCalendar : CalendarSystem
{
    // Epoch days of 1 Farvardin, from the 33-year rule; anchored at 1403 = 2024-03-20.
    private static long RuleStart(long year) => -492268 + (365 * (year - 1)) + CalendarMath.FloorDiv((8 * year) + 21, 33);

    private const int TableFirstYear = 1206;

    // March day of Nowruz for 1206..1499 AP (Iranian calendar authority).
    private static readonly byte[] s_nowruzDay = BuildNowruzTable();

    private static byte[] BuildNowruzTable()
    {
        // 1206..1498 from test262 persian-new-year-dates.js; 1499 from the 33-year rule.
        const string days =
            "222121212121212121212121212121212121212121212121212121212121212121212121212021212120212121202121" +
            "212021212120212121202121212021212120212121202021212121222221212222212122222121222221212222212122" +
            "222121222221212122212121222121212221212122212121222121212221212122212121222121212121212121212121" +
            "212121212121212121212121212121212121212121212121212021212120212121202121212021212120212121202121" +
            "212021212120212121202021212020212120202121202021212020212120202121202021212020212120202021202020" +
            "212020202120202021202020212020202120202021202020212020202020202020212121212121212121212121212121" +
            "2121212121";
        var table = new byte[(days.Length / 2) + 1];
        for (var i = 0; i < days.Length / 2; i++)
        {
            table[i] = (byte)(((days[2 * i] - '0') * 10) + (days[(2 * i) + 1] - '0'));
        }

        var last = TableFirstYear + (days.Length / 2);
        table[^1] = (byte)(RuleStart(last) - TemporalMath.IsoDateToEpochDays(last + 621, 3, 1) + 1);
        return table;
    }

    private static long StartOfYear(long year)
    {
        var i = year - TableFirstYear;
        return i >= 0 && i < s_nowruzDay.Length
            ? TemporalMath.IsoDateToEpochDays(year + 621, 3, s_nowruzDay[i])
            : RuleStart(year);
    }

    public override string Id => "persian";

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var (gy, _, _) = TemporalMath.EpochDaysToIsoDate(epochDays);
        long year = gy - 621;
        if (epochDays < StartOfYear(year))
        {
            year--;
        }

        var dayInYear = (int)(epochDays - StartOfYear(year));
        var month = dayInYear < 186 ? (dayInYear / 31) + 1 : ((dayInYear - 186) / 30) + 7;
        var day = dayInYear < 186 ? (dayInYear % 31) + 1 : ((dayInYear - 186) % 30) + 1;
        return new CalendarYmd((int)year, month, day);
    }

    public override long ToEpochDays(int year, int month, int day) =>
        StartOfYear(year) + (month <= 7 ? 31 * (month - 1) : 186 + (30 * (month - 7))) + day - 1;

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) => month switch
    {
        <= 6 => 31,
        <= 11 => 30,
        _ => InLeapYear(year) ? 30 : 29,
    };

    public override bool InLeapYear(int year) => StartOfYear((long)year + 1) - StartOfYear(year) == 366;

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => ("ap", date.Year);

    public override int? YearFromEra(string era, long eraYear) =>
        era == "ap" ? (int)Math.Clamp(eraYear, -1_000_000, 1_000_000) : null;
}

/// <summary>Tabular Islamic calendars (islamic-civil with the Friday epoch,
/// islamic-tbla with the Thursday epoch). Formulas from Calendrical Calculations.</summary>
internal sealed class TabularIslamicCalendar(string id, long epochRd) : CalendarSystem
{
    public const long CivilEpochRd = 227015;
    private const long UnixEpochRd = 719163;

    public override string Id => id;

    private long FixedFrom(long year, int month, int day) =>
        day + (29 * (month - 1)) + CalendarMath.FloorDiv((6 * month) - 1, 11) + ((year - 1) * 354) +
        CalendarMath.FloorDiv(3 + (11 * year), 30) + epochRd - 1;

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var rd = epochDays + UnixEpochRd;
        var year = CalendarMath.FloorDiv((30 * (rd - epochRd)) + 10646, 10631);
        var priorDays = rd - FixedFrom(year, 1, 1);
        var month = (int)CalendarMath.FloorDiv((11 * priorDays) + 330, 325);
        var day = (int)(rd - FixedFrom(year, month, 1) + 1);
        return new CalendarYmd((int)year, month, day);
    }

    public override long ToEpochDays(int year, int month, int day) => FixedFrom(year, month, day) - UnixEpochRd;

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) =>
        month % 2 == 1 ? 30 : month == 12 && InLeapYear(year) ? 30 : 29;

    public override bool InLeapYear(int year) => CalendarMath.FloorMod(14 + (11L * year), 30) < 11;

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) =>
        date.Year > 0 ? ("ah", date.Year) : ("bh", 1 - date.Year);

    public override int? YearFromEra(string era, long eraYear) => era switch
    {
        "ah" => (int)Math.Clamp(eraYear, -1_000_000, 1_000_000),
        "bh" => (int)Math.Clamp(1 - eraYear, -1_000_000, 1_000_000),
        _ => null,
    };
}
