// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Intrinsics.Temporal;

/// <summary>A calendar operation failed. The JS layer throws a RangeError or
/// a TypeError with the message.</summary>
internal sealed class CalendarException : Exception
{
    public CalendarException()
    {
    }

    public CalendarException(string message) : base(message) => IsRangeError = true;

    public CalendarException(string message, Exception innerException) : base(message, innerException) => IsRangeError = true;

    /// <summary>False for a TypeError.</summary>
    public bool IsRangeError { get; private init; }

    public static CalendarException Range(string message) => new(message);

    public static CalendarException Type(string message) => new(message) { IsRangeError = false };
}

/// <summary>Which fields a calendar operation needs (CalendarResolveFields type).</summary>
internal enum CalendarFieldsType
{
    Unset,
    Date,
    YearMonth,
    MonthDay,
}

/// <summary>A Calendar Fields Record for the date fields. Null means unset.
/// Integers are already converted (truncated, positive where the spec says so).</summary>
internal sealed class CalendarFields
{
    public string? Era { get; set; }

    public long? EraYear { get; set; }

    public long? Year { get; set; }

    public long? Month { get; set; }

    public MonthCode? MonthCode { get; set; }

    public long? Day { get; set; }

    public CalendarFields Clone() => (CalendarFields)MemberwiseClone();
}

internal abstract partial class CalendarSystem
{
    /// <summary>Epoch days of -271821-04-19 and +275760-09-13.</summary>
    public const long MinEpochDays = -100_000_001;

    public const long MaxEpochDays = 100_000_000;

    // Calendar years past every representable date; larger inputs fail the limits.
    private const long YearBound = 1_000_000;

    /// <summary>ISODateWithinLimits for a date given as epoch days.</summary>
    public static bool DateWithinLimits(long epochDays) => epochDays is >= MinEpochDays and <= MaxEpochDays;

    /// <summary>CalendarResolveFields: checks that the fields are complete for
    /// the type and consistent, then sets <see cref="CalendarFields.Year"/> from
    /// era fields and <see cref="CalendarFields.Month"/> from the month code
    /// when a year is known. TypeErrors come before RangeErrors.</summary>
    public void ResolveFields(CalendarFields fields, CalendarFieldsType type)
    {
        var needsYear = type is CalendarFieldsType.Date or CalendarFieldsType.YearMonth;
        var needsDay = type is CalendarFieldsType.Date or CalendarFieldsType.MonthDay;
        if (HasEras && (fields.Era is null) != (fields.EraYear is null))
        {
            throw CalendarException.Type("era and eraYear must be given together");
        }

        if (needsYear && fields.Year is null && (!HasEras || fields.Era is null))
        {
            throw CalendarException.Type("year is required");
        }

        if (needsDay && fields.Day is null)
        {
            throw CalendarException.Type("day is required");
        }

        if (fields.Month is null && fields.MonthCode is null)
        {
            throw CalendarException.Type("month or monthCode is required");
        }

        // An ordinal month names different months in different years, so it needs a year.
        if (type == CalendarFieldsType.MonthDay && RequiresYearWithOrdinalMonth && fields.Month is not null &&
            fields.Year is null && fields.Era is null)
        {
            throw CalendarException.Type("a year is required with month in this calendar");
        }

        if (HasEras && fields.Era is not null)
        {
            var fromEra = YearFromEra(fields.Era, fields.EraYear!.Value)
                ?? throw CalendarException.Range($"era {fields.Era} is not valid for calendar {Id}");
            if (fields.Year is not null && fields.Year != fromEra)
            {
                throw CalendarException.Range("year does not match era and eraYear");
            }

            fields.Year = fromEra;
        }

        // A month-day checks its year in MonthDayToReferenceEpochDays, where ISO accepts any year.
        var yearInBounds = fields.Year is { } year && year >= -YearBound && year <= YearBound;
        if (fields.Year is not null && !yearInBounds && type != CalendarFieldsType.MonthDay)
        {
            throw CalendarException.Range("date is outside the supported range");
        }

        if (fields.MonthCode is { } code)
        {
            if (!IsValidMonthCode(code))
            {
                throw CalendarException.Range($"month code {code} is not valid for calendar {Id}");
            }

            if (yearInBounds)
            {
                // A leap month the year lacks gives the constrained month; overflow
                // decides later, but a given ordinal month must still agree with it.
                TryMonthFromCode((int)fields.Year!.Value, code, out var month);
                if (fields.Month is { } given && given != month)
                {
                    throw CalendarException.Range("month and monthCode do not agree");
                }

                fields.Month = month;
            }
            else
            {
                if (fields.Month is { } given && given != code.Number)
                {
                    throw CalendarException.Range("month and monthCode do not agree");
                }

                fields.Month = code.Number;
            }
        }
    }

    /// <summary>CalendarDateToISO after <see cref="ResolveFields"/>: the epoch
    /// days of the date, regulated by <paramref name="reject"/>.</summary>
    public long DateToEpochDays(CalendarFields fields, bool reject)
    {
        var year = (int)fields.Year!.Value;
        var monthsInYear = MonthsInYear(year);
        int month;
        if (fields.MonthCode is { } code && !TryMonthFromCode(year, code, out month))
        {
            if (reject)
            {
                throw CalendarException.Range($"month code {code} does not exist in year {year}");
            }
        }
        else
        {
            var m = fields.Month!.Value;
            if (m > monthsInYear && reject)
            {
                throw CalendarException.Range("month is out of range");
            }

            month = (int)Math.Min(m, monthsInYear);
        }

        var d = fields.Day!.Value;
        var daysInMonth = DaysInMonth(year, month);
        if (d > daysInMonth && reject)
        {
            throw CalendarException.Range("day is out of range");
        }

        return ToEpochDays(year, month, (int)Math.Min(d, daysInMonth));
    }

    /// <summary>CalendarMonthDayToISOReferenceDate after <see cref="ResolveFields"/>.
    /// ISO uses 1972; other calendars use the latest ISO date on or before
    /// 1972-12-31 whose calendar date has the month code and day.</summary>
    public virtual long MonthDayToReferenceEpochDays(CalendarFields fields, bool reject)
    {
        MonthCode code;
        long day;
        if (fields.Year is { } year)
        {
            (code, day) = RegulateMonthDayInYear(fields, year, reject);
        }
        else
        {
            code = fields.MonthCode!.Value;
            day = fields.Day!.Value;
        }

        var limit = TemporalMath.IsoDateToEpochDays(1972, 12, 31);
        var startYear = FromEpochDays(limit).Year;
        var maxDay = 0;
        for (var y = startYear; y > startYear - 80; y--)
        {
            if (TryMonthFromCode(y, code, out var month))
            {
                maxDay = Math.Max(maxDay, DaysInMonth(y, month));
            }
        }

        if (maxDay == 0)
        {
            throw CalendarException.Range($"month code {code} has no reference year");
        }

        if (day > maxDay)
        {
            if (reject)
            {
                throw CalendarException.Range("day is out of range");
            }

            day = maxDay;
        }

        for (var y = startYear; y > startYear - 80; y--)
        {
            if (TryMonthFromCode(y, code, out var month) && day <= DaysInMonth(y, month))
            {
                var epoch = ToEpochDays(y, month, (int)day);
                if (epoch <= limit)
                {
                    return epoch;
                }
            }
        }

        throw CalendarException.Range($"month code {code} and day {day} have no reference year");
    }

    /// <summary>The month code and day that a month-day with a year names,
    /// regulated in that year before the reference year is looked up.</summary>
    protected (MonthCode Code, int Day) RegulateMonthDayInYear(CalendarFields fields, long year, bool reject)
    {
        // The year only regulates the month and day, but it must contain a representable date.
        if (year < -YearBound || year > YearBound ||
            ToEpochDays((int)year + 1, 1, 1) <= MinEpochDays || ToEpochDays((int)year, 1, 1) > MaxEpochDays)
        {
            throw CalendarException.Range("year is outside the supported range");
        }

        var ymd = FromEpochDays(DateToEpochDays(fields, reject));
        return (MonthCodeOf(ymd.Year, ymd.Month), ymd.Day);
    }

    /// <summary>CalendarDateAdd. The caller checks the result against the date limits.</summary>
    public long DateAdd(long epochDays, long years, long months, long weeks, long days, bool reject)
    {
        if (years == 0 && months == 0)
        {
            return checked(epochDays + (7 * weeks) + days);
        }

        var start = FromEpochDays(epochDays);
        var y0 = start.Year + years;
        if (y0 < -YearBound || y0 > YearBound)
        {
            throw CalendarException.Range("date is outside the supported range");
        }

        var code = MonthCodeOf(start.Year, start.Month);
        if (!TryMonthFromCode((int)y0, code, out var month) && reject)
        {
            throw CalendarException.Range($"month code {code} does not exist in year {y0}");
        }

        var (y1, m1) = BalanceYearMonth(y0, month + months);
        if (y1 < -YearBound || y1 > YearBound)
        {
            throw CalendarException.Range("date is outside the supported range");
        }

        var dim = DaysInMonth((int)y1, m1);
        if (start.Day > dim && reject)
        {
            throw CalendarException.Range("day is out of range");
        }

        return checked(ToEpochDays((int)y1, m1, Math.Min(start.Day, dim)) + (7 * weeks) + days);
    }

    /// <summary>CalendarDateUntil: the difference from <paramref name="one"/>
    /// to <paramref name="two"/> with no unit larger than <paramref name="largestUnit"/>.
    /// Matches the ISODateSurpasses loop of the spec, computed directly.</summary>
    public DateDuration DateUntil(long one, long two, TemporalUnit largestUnit)
    {
        var sign = Math.Sign(two - one);
        if (sign == 0)
        {
            return default;
        }

        if (largestUnit is not (TemporalUnit.Year or TemporalUnit.Month))
        {
            var total = two - one;
            return largestUnit == TemporalUnit.Week ? new DateDuration(0, 0, total / 7, total % 7) : new DateDuration(0, 0, 0, total);
        }

        var parts = FromEpochDays(one);
        var target = FromEpochDays(two);
        var code = MonthCodeOf(parts.Year, parts.Month);

        long years = 0;
        if (largestUnit == TemporalUnit.Year)
        {
            years = target.Year - parts.Year;
            if (years != 0 && YearsSurpass(sign, parts.Year + years, code, parts.Day, target))
            {
                years -= sign;
            }
        }

        var y0 = parts.Year + years;
        TryMonthFromCode((int)y0, code, out var baseMonth);

        // Estimate, then step until the months do not surpass and one more would.
        var months = MonthsBetween(y0, baseMonth, target.Year, target.Month);
        while (months != 0 && MonthsSurpass(sign, y0, baseMonth, months, parts.Day, target))
        {
            months -= sign;
        }

        while (!MonthsSurpass(sign, y0, baseMonth, months + sign, parts.Day, target))
        {
            months += sign;
        }

        var (y1, m1) = BalanceYearMonth(y0, baseMonth + months);
        var regulated = ToEpochDays((int)y1, m1, Math.Min(parts.Day, DaysInMonth((int)y1, m1)));
        return new DateDuration(years, months, 0, two - regulated);
    }

    private long MonthsBetween(long y0, int m0, long y1, int m1)
    {
        // Exact for calendars with a constant number of months; a start for others.
        var perYear = MonthsInYear((int)y0);
        return ((y1 - y0) * perYear) + (m1 - m0);
    }

    // The month code is compared as given, then constrained to the year: a leap
    // month that the year lacks becomes its following month at the start day.
    private bool YearsSurpass(int sign, long year, MonthCode code, int day, CalendarYmd target)
    {
        if (CompareSurpasses(sign, year, code, null, day, target))
        {
            return true;
        }

        TryMonthFromCode((int)year, code, out var month);
        return MonthsSurpass(sign, year, month, 0, day, target);
    }

    private bool MonthsSurpass(int sign, long y0, int m0, long months, int day, CalendarYmd target)
    {
        var (y, m) = BalanceYearMonth(y0, m0 + months);
        return CompareSurpasses(sign, y, null, m, day, target);
    }

    // CompareSurpasses with either a month code or an ordinal month.
    private bool CompareSurpasses(int sign, long year, MonthCode? code, int? month, int day, CalendarYmd target)
    {
        if (year != target.Year)
        {
            return sign * (year - target.Year) > 0;
        }

        if (code is { } c)
        {
            var targetCode = MonthCodeOf(target.Year, target.Month).ToString();
            var cmp = string.CompareOrdinal(c.ToString(), targetCode);
            if (cmp != 0)
            {
                return sign * cmp > 0;
            }
        }
        else if (month != target.Month)
        {
            return sign * (month!.Value - target.Month) > 0;
        }

        return day != target.Day && sign * (day - target.Day) > 0;
    }

    /// <summary>CalendarMergeFields: <paramref name="additional"/> overrides
    /// <paramref name="fields"/>, and keys that conflict with a given key
    /// (CalendarFieldKeysToIgnore) are dropped from the base.</summary>
    public CalendarFields MergeFields(CalendarFields fields, CalendarFields additional)
    {
        var merged = fields.Clone();
        var monthGiven = additional.Month is not null || additional.MonthCode is not null;
        if (monthGiven)
        {
            merged.Month = additional.Month;
            merged.MonthCode = additional.MonthCode;
        }

        if (additional.Day is not null)
        {
            merged.Day = additional.Day;
        }

        var yearGiven = additional.Year is not null || additional.Era is not null || additional.EraYear is not null;

        // Japanese eras can change mid-year, so month or day changes also drop the era.
        var dropEra = HasEras && (yearGiven || (ErasChangeWithinYear && (monthGiven || additional.Day is not null)));
        if (yearGiven || dropEra)
        {
            if (yearGiven || HasEras)
            {
                merged.Year = additional.Year ?? (yearGiven ? null : merged.Year);
            }

            if (HasEras)
            {
                merged.Era = additional.Era;
                merged.EraYear = additional.EraYear;
            }
        }

        return merged;
    }
}
