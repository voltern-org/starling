// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Intrinsics.Temporal;

/// <summary>The Hebrew calendar, by the arithmetic rules (molad and the four
/// postponements) so that it covers the whole Temporal date range. Ordinal
/// month 1 is Tishri. A leap year has 13 months: Adar I (<c>M05L</c>) is
/// ordinal 6 and Adar II (<c>M06</c>) ordinal 7.</summary>
internal sealed class HebrewCalendar : CalendarSystem
{
    private const long UnixEpochRd = 719163;

    // Rata Die of 1 Tishri AM 1.
    private const long HebrewEpochRd = -1373427;

    public override string Id => "hebrew";

    public override bool InLeapYear(int year) => CalendarMath.FloorMod((7L * year) + 1, 19) < 7;

    public override int MonthsInYear(int year) => InLeapYear(year) ? 13 : 12;

    public override int DaysInYear(int year) => (int)(NewYearRd(year + 1L) - NewYearRd(year));

    public override int DaysInMonth(int year, int month)
    {
        var leap = InLeapYear(year);
        switch (month)
        {
            case 2:
                // Heshvan has 30 days only in a complete year.
                return DaysInYear(year) % 10 == 5 ? 30 : 29;
            case 3:
                // Kislev has 29 days only in a deficient year.
                return DaysInYear(year) % 10 == 3 ? 29 : 30;
            case 6:
                // Adar I in a leap year, Adar in a common year.
                return leap ? 30 : 29;
        }

        // Fixed lengths, counted as in a common year: Tishri 30, Tevet 29,
        // Shevat 30, Nisan 30, Iyar 29, Sivan 30, Tamuz 29, Av 30, Elul 29.
        // Adar II maps to 6 and has 29 days.
        var commonMonth = leap && month > 6 ? month - 1 : month;
        return commonMonth switch
        {
            1 or 5 or 7 or 9 or 11 => 30,
            _ => 29,
        };
    }

    public override long ToEpochDays(int year, int month, int day)
    {
        var rd = NewYearRd(year) + day - 1;
        for (var m = 1; m < month; m++)
        {
            rd += DaysInMonth(year, m);
        }

        return rd - UnixEpochRd;
    }

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        var rd = epochDays + UnixEpochRd;

        // The mean year is 35975351 / 98496 days; the loops correct the estimate.
        var year = (int)CalendarMath.FloorDiv((rd - HebrewEpochRd) * 98496, 35975351) + 1;
        while (NewYearRd(year + 1L) <= rd)
        {
            year++;
        }

        while (NewYearRd(year) > rd)
        {
            year--;
        }

        var day = rd - NewYearRd(year);
        var month = 1;
        for (var length = DaysInMonth(year, month); day >= length; length = DaysInMonth(year, month))
        {
            day -= length;
            month++;
        }

        return new CalendarYmd(year, month, (int)day + 1);
    }

    public override MonthCode MonthCodeOf(int year, int month)
    {
        if (!InLeapYear(year) || month < 6)
        {
            return new MonthCode(month, false);
        }

        return month == 6 ? new MonthCode(5, true) : new MonthCode(month - 1, false);
    }

    public override bool IsValidMonthCode(MonthCode code) =>
        code.IsLeap ? code.Number == 5 : code.Number is >= 1 and <= 12;

    public override bool TryMonthFromCode(int year, MonthCode code, out int month)
    {
        var leap = InLeapYear(year);
        if (code.IsLeap)
        {
            // Adar I exists only in a leap year; a common year constrains it to Adar (M06).
            month = 6;
            return leap;
        }

        month = leap && code.Number >= 6 ? code.Number + 1 : code.Number;
        return true;
    }

    public override (long Year, int Month) BalanceYearMonth(long year, long month)
    {
        // Every 19-year cycle has 235 months, so whole cycles move the year directly.
        var cycles = CalendarMath.FloorDiv(month - 1, 235);
        year += 19 * cycles;
        month -= 235 * cycles;
        while (month < 1)
        {
            year--;
            month += MonthsInYear((int)year);
        }

        int months;
        while (month > (months = MonthsInYear((int)year)))
        {
            month -= months;
            year++;
        }

        return (year, (int)month);
    }

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => ("am", date.Year);

    public override int? YearFromEra(string era, long eraYear) =>
        era == "am" ? (int)Math.Clamp(eraYear, -1_000_000, 1_000_000) : null;

    /// <summary>Rata Die of 1 Tishri of <paramref name="year"/>.</summary>
    private static long NewYearRd(long year) => HebrewEpochRd + ElapsedDays(year) + YearLengthCorrection(year);

    /// <summary>Days from the epoch to the molad of Tishri, with the postponement
    /// that keeps Rosh Hashanah off Sunday, Wednesday and Friday.</summary>
    private static long ElapsedDays(long year)
    {
        var monthsElapsed = CalendarMath.FloorDiv((235 * year) - 234, 19);
        var partsElapsed = 12084 + (13753 * monthsElapsed);
        var days = (29 * monthsElapsed) + CalendarMath.FloorDiv(partsElapsed, 25920);
        return CalendarMath.FloorMod(3 * (days + 1), 7) < 3 ? days + 1 : days;
    }

    /// <summary>The postponements that keep every year 353 to 355 or 383 to 385 days long.</summary>
    private static long YearLengthCorrection(long year)
    {
        var ny0 = ElapsedDays(year - 1);
        var ny1 = ElapsedDays(year);
        var ny2 = ElapsedDays(year + 1);
        if (ny2 - ny1 == 356)
        {
            return 2;
        }

        return ny1 - ny0 == 382 ? 1 : 0;
    }
}

/// <summary>The Umm al-Qura calendar of Saudi Arabia. Inside the published
/// table (AH 1318 to 1500) it uses .NET's table; outside, it follows the
/// tabular islamic-civil calendar, as ICU does.</summary>
internal sealed class UmmAlQuraCalendar : CalendarSystem
{
    private const int FirstTableYear = 1318;
    private const int LastTableYear = 1500;

    private static readonly System.Globalization.UmAlQuraCalendar s_table = new();
    private static readonly long s_tableStart = ToEpochDays(s_table.MinSupportedDateTime);
    private static readonly long s_tableEnd = ToEpochDays(s_table.MaxSupportedDateTime);

    // Looked up on use: the registry constructs this calendar while it initializes.
    private static CalendarSystem Civil => ForId("islamic-civil");

    public override string Id => "islamic-umalqura";

    private static bool InTable(int year) => year is >= FirstTableYear and <= LastTableYear;

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        if (epochDays < s_tableStart || epochDays > s_tableEnd)
        {
            return Civil.FromEpochDays(epochDays);
        }

        var date = DateTime.UnixEpoch.AddDays(epochDays);
        return new CalendarYmd(s_table.GetYear(date), s_table.GetMonth(date), s_table.GetDayOfMonth(date));
    }

    public override long ToEpochDays(int year, int month, int day) =>
        InTable(year)
            ? ToEpochDays(s_table.ToDateTime(year, month, day, 0, 0, 0, 0))
            : Civil.ToEpochDays(year, month, day);

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) =>
        InTable(year) ? s_table.GetDaysInMonth(year, month) : Civil.DaysInMonth(year, month);

    public override int DaysInYear(int year) => InTable(year) ? s_table.GetDaysInYear(year) : Civil.DaysInYear(year);

    public override bool InLeapYear(int year) => DaysInYear(year) == 355;

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => Civil.EraOf(date);

    public override int? YearFromEra(string era, long eraYear) => Civil.YearFromEra(era, eraYear);

    private static long ToEpochDays(DateTime date) => (long)(date.Date - DateTime.UnixEpoch).TotalDays;
}
