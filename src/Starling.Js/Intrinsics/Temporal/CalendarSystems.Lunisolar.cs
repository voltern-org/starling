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

/// <summary>The Umm al-Qura calendar of Saudi Arabia. AH 1300 to 1600 use
/// ICU's month-length table; other years follow the tabular islamic-civil
/// calendar, as ICU does. Both ends of the table meet islamic-civil exactly.</summary>
internal sealed class UmmAlQuraCalendar : CalendarSystem
{
    private const int FirstTableYear = 1300;
    private const int LastTableYear = 1600;

    // One entry per year from AH 1300. Bit 11 is month 1; a set bit is a 30-day month.
    // From ICU islamcal.cpp UMALQURA_MONTHLENGTH, commit 59af52bb6f96:
    // © 2016 and later: Unicode, Inc. and others. Copyright (C) 2003-2015,
    // International Business Machines Corporation and others. All Rights Reserved.
    // Unicode License v3; see THIRD_PARTY_NOTICES.md.
    private static readonly ushort[] s_monthLengths =
    [
        0xAAA, 0xD54, 0xEC9, 0x6D4, 0x6EA, 0x36C, 0xAAD, 0x555, 0x6A9, 0x792,
        0xBA9, 0x5D4, 0xADA, 0x55C, 0xD2D, 0x695, 0x74A, 0xB54, 0xB6A, 0x5AD,
        0x4AE, 0xA4F, 0x517, 0x68B, 0x6A5, 0xAD5, 0x2D6, 0x95B, 0x49D, 0xA4D,
        0xD26, 0xD95, 0x5AC, 0x9B6, 0x2BA, 0xA5B, 0x52B, 0xA95, 0x6CA, 0xAE9,
        0x2F4, 0x976, 0x2B6, 0x956, 0xACA, 0xBA4, 0xBD2, 0x5D9, 0x2DC, 0x96D,
        0x54D, 0xAA5, 0xB52, 0xBA5, 0x5B4, 0x9B6, 0x557, 0x297, 0x54B, 0x6A3,
        0x752, 0xB65, 0x56A, 0xAAB, 0x52B, 0xC95, 0xD4A, 0xDA5, 0x5CA, 0xAD6,
        0x957, 0x4AB, 0x94B, 0xAA5, 0xB52, 0xB6A, 0x575, 0x276, 0x8B7, 0x45B,
        0x555, 0x5A9, 0x5B4, 0x9DA, 0x4DD, 0x26E, 0x936, 0xAAA, 0xD54, 0xDB2,
        0x5D5, 0x2DA, 0x95B, 0x4AB, 0xA55, 0xB49, 0xB64, 0xB71, 0x5B4, 0xAB5,
        0xA55, 0xD25, 0xE92, 0xEC9, 0x6D4, 0xAE9, 0x96B, 0x4AB, 0xA93, 0xD49,
        0xDA4, 0xDB2, 0xAB9, 0x4BA, 0xA5B, 0x52B, 0xA95, 0xB2A, 0xB55, 0x55C,
        0x4BD, 0x23D, 0x91D, 0xA95, 0xB4A, 0xB5A, 0x56D, 0x2B6, 0x93B, 0x49B,
        0x655, 0x6A9, 0x754, 0xB6A, 0x56C, 0xAAD, 0x555, 0xB29, 0xB92, 0xBA9,
        0x5D4, 0xADA, 0x55A, 0xAAB, 0x595, 0x749, 0x764, 0xBAA, 0x5B5, 0x2B6,
        0xA56, 0xE4D, 0xB25, 0xB52, 0xB6A, 0x5AD, 0x2AE, 0x92F, 0x497, 0x64B,
        0x6A5, 0x6AC, 0xAD6, 0x55D, 0x49D, 0xA4D, 0xD16, 0xD95, 0x5AA, 0x5B5,
        0x2DA, 0x95B, 0x4AD, 0x595, 0x6CA, 0x6E4, 0xAEA, 0x4F5, 0x2B6, 0x956,
        0xAAA, 0xB54, 0xBD2, 0x5D9, 0x2EA, 0x96D, 0x4AD, 0xA95, 0xB4A, 0xBA5,
        0x5B2, 0x9B5, 0x4D6, 0xA97, 0x547, 0x693, 0x749, 0xB55, 0x56A, 0xA6B,
        0x52B, 0xA8B, 0xD46, 0xDA3, 0x5CA, 0xAD6, 0x4DB, 0x26B, 0x94B, 0xAA5,
        0xB52, 0xB69, 0x575, 0x176, 0x8B7, 0x25B, 0x52B, 0x565, 0x5B4, 0x9DA,
        0x4ED, 0x16D, 0x8B6, 0xAA6, 0xD52, 0xDA9, 0x5D4, 0xADA, 0x95B, 0x4AB,
        0x653, 0x729, 0x762, 0xBA9, 0x5B2, 0xAB5, 0x555, 0xB25, 0xD92, 0xEC9,
        0x6D2, 0xAE9, 0x56B, 0x4AB, 0xA55, 0xD29, 0xD54, 0xDAA, 0x9B5, 0x4BA,
        0xA3B, 0x49B, 0xA4D, 0xAAA, 0xAD5, 0x2DA, 0x95D, 0x45E, 0xA2E, 0xC9A,
        0xD55, 0x6B2, 0x6B9, 0x4BA, 0xA5D, 0x52D, 0xA95, 0xB52, 0xBA8, 0xBB4,
        0x5B9, 0x2DA, 0x95A, 0xB4A, 0xDA4, 0xED1, 0x6E8, 0xB6A, 0x56D, 0x535,
        0x695, 0xD4A, 0xDA8, 0xDD4, 0x6DA, 0x55B, 0x29D, 0x62B, 0xB15, 0xB4A,
        0xB95, 0x5AA, 0xAAE, 0x92E, 0xC8F, 0x527, 0x695, 0x6AA, 0xAD6, 0x55D,
        0x29D,
    ];

    // Epoch days of 1 Muharram for each table year, plus the year after the table.
    private static readonly long[] s_yearStarts = BuildYearStarts();

    public override string Id => "islamic-umalqura";

    // Looked up on use: the registry constructs this calendar while it initializes.
    private static CalendarSystem Civil => ForId("islamic-civil");

    private static bool InTable(int year) => year is >= FirstTableYear and <= LastTableYear;

    private static long[] BuildYearStarts()
    {
        var starts = new long[s_monthLengths.Length + 1];
        starts[0] = new TabularIslamicCalendar("islamic-civil", TabularIslamicCalendar.CivilEpochRd).ToEpochDays(FirstTableYear, 1, 1);
        for (var i = 0; i < s_monthLengths.Length; i++)
        {
            starts[i + 1] = starts[i] + 348 + System.Numerics.BitOperations.PopCount(s_monthLengths[i]);
        }

        return starts;
    }

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        if (epochDays < s_yearStarts[0] || epochDays >= s_yearStarts[^1])
        {
            return Civil.FromEpochDays(epochDays);
        }

        var index = Array.BinarySearch(s_yearStarts, epochDays);
        if (index < 0)
        {
            index = ~index - 1;
        }

        var year = FirstTableYear + index;
        var day = epochDays - s_yearStarts[index];
        var month = 1;
        for (var length = DaysInMonth(year, month); day >= length; length = DaysInMonth(year, month))
        {
            day -= length;
            month++;
        }

        return new CalendarYmd(year, month, (int)day + 1);
    }

    public override long ToEpochDays(int year, int month, int day)
    {
        if (!InTable(year))
        {
            return Civil.ToEpochDays(year, month, day);
        }

        var days = s_yearStarts[year - FirstTableYear] + day - 1;
        for (var m = 1; m < month; m++)
        {
            days += DaysInMonth(year, m);
        }

        return days;
    }

    public override int MonthsInYear(int year) => 12;

    public override int DaysInMonth(int year, int month) =>
        InTable(year)
            ? ((s_monthLengths[year - FirstTableYear] >> (12 - month)) & 1) == 1 ? 30 : 29
            : Civil.DaysInMonth(year, month);

    public override int DaysInYear(int year) =>
        InTable(year)
            ? (int)(s_yearStarts[year - FirstTableYear + 1] - s_yearStarts[year - FirstTableYear])
            : Civil.DaysInYear(year);

    public override bool InLeapYear(int year) => DaysInYear(year) == 355;

    public override bool HasEras => true;

    public override (string? Era, int? EraYear) EraOf(CalendarYmd date) => Civil.EraOf(date);

    public override int? YearFromEra(string era, long eraYear) => Civil.YearFromEra(era, eraYear);
}
