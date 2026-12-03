// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Reading Temporal options objects, numeric arguments and property
/// bags. Each reader performs the observable Get and conversion steps of the
/// spec and throws TypeError or RangeError through the realm. A null options
/// object stands for an undefined options argument: every option then takes
/// its default without a read.</summary>
internal static class TemporalOptions
{
    /// <summary>Spec GetOptionsObject: null for undefined, the object itself,
    /// otherwise TypeError.</summary>
    public static JsObject? GetOptionsObject(JsRealm realm, JsValue options)
    {
        if (options.IsUndefined)
        {
            return null;
        }

        return options.IsObject
            ? options.AsObject
            : throw TemporalBuiltins.TypeError(realm, "options must be an object or undefined");
    }

    /// <summary>Spec GetOption with type "string": null when the option is
    /// undefined, else ToString checked against <paramref name="allowed"/>.</summary>
    public static string? GetStringOption(JsRealm realm, JsObject? options, string property, ReadOnlySpan<string> allowed)
    {
        if (options is null)
        {
            return null;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, property);
        if (value.IsUndefined)
        {
            return null;
        }

        var s = AbstractOperations.ToStringJs(realm, value);
        if (allowed.Length > 0 && allowed.IndexOf(s) < 0)
        {
            throw TemporalBuiltins.RangeError(realm, $"{s} is not a valid value for {property}");
        }

        return s;
    }

    public static Overflow GetTemporalOverflowOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "overflow", ["constrain", "reject"]) switch
        {
            null or "constrain" => Overflow.Constrain,
            "reject" => Overflow.Reject,
            _ => throw new UnreachableException(),
        };

    public static Disambiguation GetTemporalDisambiguationOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "disambiguation", ["compatible", "earlier", "later", "reject"]) switch
        {
            null or "compatible" => Disambiguation.Compatible,
            "earlier" => Disambiguation.Earlier,
            "later" => Disambiguation.Later,
            "reject" => Disambiguation.Reject,
            _ => throw new UnreachableException(),
        };

    public static OffsetOption GetTemporalOffsetOption(JsRealm realm, JsObject? options, OffsetOption fallback) =>
        GetStringOption(realm, options, "offset", ["prefer", "use", "ignore", "reject"]) switch
        {
            null => fallback,
            "prefer" => OffsetOption.Prefer,
            "use" => OffsetOption.Use,
            "ignore" => OffsetOption.Ignore,
            "reject" => OffsetOption.Reject,
            _ => throw new UnreachableException(),
        };

    public static RoundingMode GetRoundingModeOption(JsRealm realm, JsObject? options, RoundingMode fallback) =>
        GetStringOption(realm, options, "roundingMode",
            ["ceil", "floor", "expand", "trunc", "halfCeil", "halfFloor", "halfExpand", "halfTrunc", "halfEven"]) switch
        {
            null => fallback,
            "ceil" => RoundingMode.Ceil,
            "floor" => RoundingMode.Floor,
            "expand" => RoundingMode.Expand,
            "trunc" => RoundingMode.Trunc,
            "halfCeil" => RoundingMode.HalfCeil,
            "halfFloor" => RoundingMode.HalfFloor,
            "halfExpand" => RoundingMode.HalfExpand,
            "halfTrunc" => RoundingMode.HalfTrunc,
            "halfEven" => RoundingMode.HalfEven,
            _ => throw new UnreachableException(),
        };

    public static ShowCalendarName GetTemporalShowCalendarNameOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "calendarName", ["auto", "always", "never", "critical"]) switch
        {
            null or "auto" => ShowCalendarName.Auto,
            "always" => ShowCalendarName.Always,
            "never" => ShowCalendarName.Never,
            "critical" => ShowCalendarName.Critical,
            _ => throw new UnreachableException(),
        };

    public static ShowTimeZoneName GetTemporalShowTimeZoneNameOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "timeZoneName", ["auto", "never", "critical"]) switch
        {
            null or "auto" => ShowTimeZoneName.Auto,
            "never" => ShowTimeZoneName.Never,
            "critical" => ShowTimeZoneName.Critical,
            _ => throw new UnreachableException(),
        };

    public static ShowOffset GetTemporalShowOffsetOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "offset", ["auto", "never"]) switch
        {
            null or "auto" => ShowOffset.Auto,
            "never" => ShowOffset.Never,
            _ => throw new UnreachableException(),
        };

    /// <summary>Spec GetDirectionOption: true for "next", false for
    /// "previous"; RangeError when missing.</summary>
    public static bool GetDirectionOption(JsRealm realm, JsObject? options) =>
        GetStringOption(realm, options, "direction", ["next", "previous"]) switch
        {
            null => throw TemporalBuiltins.RangeError(realm, "direction is required"),
            var s => s == "next",
        };

    /// <summary>Spec NegateRoundingMode.</summary>
    public static RoundingMode NegateRoundingMode(RoundingMode mode) => mode switch
    {
        RoundingMode.Ceil => RoundingMode.Floor,
        RoundingMode.Floor => RoundingMode.Ceil,
        RoundingMode.HalfCeil => RoundingMode.HalfFloor,
        RoundingMode.HalfFloor => RoundingMode.HalfCeil,
        _ => mode,
    };

    /// <summary>Spec GetRoundingIncrementOption: integer 1 to 10^9, default 1.</summary>
    public static long GetRoundingIncrementOption(JsRealm realm, JsObject? options)
    {
        if (options is null)
        {
            return 1;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, "roundingIncrement");
        if (value.IsUndefined)
        {
            return 1;
        }

        var n = ToIntegerWithTruncation(realm, value);
        return n is < 1 or > 1e9
            ? throw TemporalBuiltins.RangeError(realm, $"roundingIncrement {n} is out of range")
            : (long)n;
    }

    /// <summary>Spec ValidateTemporalRoundingIncrement.</summary>
    public static void ValidateTemporalRoundingIncrement(JsRealm realm, long increment, long dividend, bool inclusive)
    {
        if (!TemporalMath.IsValidRoundingIncrement(increment, dividend, inclusive))
        {
            throw TemporalBuiltins.RangeError(realm, $"roundingIncrement {increment} is out of range or does not divide {dividend}");
        }
    }

    /// <summary>Spec GetTemporalFractionalSecondDigitsOption. Null means "auto".</summary>
    public static int? GetTemporalFractionalSecondDigitsOption(JsRealm realm, JsObject? options)
    {
        if (options is null)
        {
            return null;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, "fractionalSecondDigits");
        if (value.IsUndefined)
        {
            return null;
        }

        if (!value.IsNumber)
        {
            return AbstractOperations.ToStringJs(realm, value) == "auto"
                ? null
                : throw TemporalBuiltins.RangeError(realm, "fractionalSecondDigits must be 'auto' or 0 to 9");
        }

        var digits = Math.Floor(value.AsNumber);
        return double.IsNaN(digits) || digits is < 0 or > 9
            ? throw TemporalBuiltins.RangeError(realm, "fractionalSecondDigits must be 'auto' or 0 to 9")
            : (int)digits;
    }

    /// <summary>Spec ToSecondsStringPrecisionRecord.</summary>
    public static SecondsStringPrecision ToSecondsStringPrecisionRecord(TemporalUnit? smallestUnit, int? fractionalDigits)
    {
        switch (smallestUnit)
        {
            case TemporalUnit.Minute:
                return new(TimePrecision.Minute, TemporalUnit.Minute, 1);
            case TemporalUnit.Second:
                return new(TimePrecision.Digits(0), TemporalUnit.Second, 1);
            case TemporalUnit.Millisecond:
                return new(TimePrecision.Digits(3), TemporalUnit.Millisecond, 1);
            case TemporalUnit.Microsecond:
                return new(TimePrecision.Digits(6), TemporalUnit.Microsecond, 1);
            case TemporalUnit.Nanosecond:
                return new(TimePrecision.Digits(9), TemporalUnit.Nanosecond, 1);
        }

        return fractionalDigits switch
        {
            null => new(TimePrecision.Auto, TemporalUnit.Nanosecond, 1),
            0 => new(TimePrecision.Digits(0), TemporalUnit.Second, 1),
            <= 3 and var d => new(TimePrecision.Digits(d), TemporalUnit.Millisecond, Pow10(3 - d)),
            <= 6 and var d => new(TimePrecision.Digits(d), TemporalUnit.Microsecond, Pow10(6 - d)),
            var d => new(TimePrecision.Digits(d.Value), TemporalUnit.Nanosecond, Pow10(9 - d.Value)),
        };
    }

    private static long Pow10(int n)
    {
        long r = 1;
        for (var i = 0; i < n; i++)
        {
            r *= 10;
        }

        return r;
    }

    // ----- units -----

    /// <summary>The unit for a singular or plural unit name, or null.</summary>
    public static TemporalUnit? ParseUnit(string s) => s switch
    {
        "year" or "years" => TemporalUnit.Year,
        "month" or "months" => TemporalUnit.Month,
        "week" or "weeks" => TemporalUnit.Week,
        "day" or "days" => TemporalUnit.Day,
        "hour" or "hours" => TemporalUnit.Hour,
        "minute" or "minutes" => TemporalUnit.Minute,
        "second" or "seconds" => TemporalUnit.Second,
        "millisecond" or "milliseconds" => TemporalUnit.Millisecond,
        "microsecond" or "microseconds" => TemporalUnit.Microsecond,
        "nanosecond" or "nanoseconds" => TemporalUnit.Nanosecond,
        _ => null,
    };

    /// <summary>The singular option name of a unit, or "auto".</summary>
    public static string UnitName(TemporalUnit unit) => unit switch
    {
        TemporalUnit.Year => "year",
        TemporalUnit.Month => "month",
        TemporalUnit.Week => "week",
        TemporalUnit.Day => "day",
        TemporalUnit.Hour => "hour",
        TemporalUnit.Minute => "minute",
        TemporalUnit.Second => "second",
        TemporalUnit.Millisecond => "millisecond",
        TemporalUnit.Microsecond => "microsecond",
        TemporalUnit.Nanosecond => "nanosecond",
        TemporalUnit.Auto => "auto",
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    /// <summary>Spec GetTemporalUnitValuedOption: reads <paramref name="key"/>
    /// and accepts singular and plural unit names and "auto" (as
    /// <see cref="TemporalUnit.Auto"/>). Null means unset. With
    /// <paramref name="required"/>, unset is a RangeError.</summary>
    public static TemporalUnit? GetTemporalUnitValuedOption(JsRealm realm, JsObject? options, string key, bool required)
    {
        var value = options is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, options, key);
        if (value.IsUndefined)
        {
            return required ? throw TemporalBuiltins.RangeError(realm, $"{key} is required") : null;
        }

        var s = AbstractOperations.ToStringJs(realm, value);
        if (s == "auto")
        {
            return TemporalUnit.Auto;
        }

        return ParseUnit(s) ?? throw TemporalBuiltins.RangeError(realm, $"{s} is not a valid value for {key}");
    }

    /// <summary>Spec ValidateTemporalUnitValue: RangeError unless
    /// <paramref name="value"/> is unset, is in <paramref name="extraValues"/>,
    /// or is a unit of <paramref name="group"/>. "auto" passes only as an extra value.</summary>
    public static void ValidateTemporalUnitValue(JsRealm realm, TemporalUnit? value, TemporalUnitGroup group,
        ReadOnlySpan<TemporalUnit> extraValues)
    {
        if (value is not { } unit || extraValues.Contains(unit))
        {
            return;
        }

        var ok = unit != TemporalUnit.Auto && group switch
        {
            TemporalUnitGroup.Date => TemporalMath.IsDateUnit(unit),
            TemporalUnitGroup.Time => !TemporalMath.IsDateUnit(unit),
            TemporalUnitGroup.DateTime => true,
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
        if (!ok)
        {
            throw TemporalBuiltins.RangeError(realm, $"{UnitName(unit)} is not a valid unit here");
        }
    }

    /// <summary>Spec GetDifferenceSettings. <paramref name="options"/> is the
    /// result of <see cref="GetOptionsObject"/>. All four options are read
    /// before any of them is validated.</summary>
    public static (TemporalUnit SmallestUnit, TemporalUnit LargestUnit, RoundingMode RoundingMode, long RoundingIncrement)
        GetDifferenceSettings(JsRealm realm, bool since, JsObject? options, TemporalUnitGroup group,
            ReadOnlySpan<TemporalUnit> disallowedUnits, TemporalUnit fallbackSmallestUnit, TemporalUnit smallestLargestDefaultUnit)
    {
        var largest = GetTemporalUnitValuedOption(realm, options, "largestUnit", required: false);
        var increment = GetRoundingIncrementOption(realm, options);
        var mode = GetRoundingModeOption(realm, options, RoundingMode.Trunc);
        var smallest = GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);

        ValidateTemporalUnitValue(realm, largest, group, [TemporalUnit.Auto]);
        var largestUnit = largest ?? TemporalUnit.Auto;
        if (disallowedUnits.IndexOf(largestUnit) >= 0)
        {
            throw TemporalBuiltins.RangeError(realm, $"{UnitName(largestUnit)} is not a valid value for largestUnit");
        }

        ValidateTemporalUnitValue(realm, smallest, group, []);
        var smallestUnit = smallest ?? fallbackSmallestUnit;
        if (disallowedUnits.IndexOf(smallestUnit) >= 0)
        {
            throw TemporalBuiltins.RangeError(realm, $"{UnitName(smallestUnit)} is not a valid value for smallestUnit");
        }

        if (largestUnit == TemporalUnit.Auto)
        {
            largestUnit = TemporalMath.LargerOfTwoTemporalUnits(smallestLargestDefaultUnit, smallestUnit);
        }

        if (TemporalMath.LargerOfTwoTemporalUnits(largestUnit, smallestUnit) != largestUnit)
        {
            throw TemporalBuiltins.RangeError(realm, "largestUnit must not be smaller than smallestUnit");
        }

        if (TemporalMath.MaximumRoundingIncrement(smallestUnit) is { } maximum)
        {
            ValidateTemporalRoundingIncrement(realm, increment, maximum, inclusive: false);
        }

        return (smallestUnit, largestUnit, since ? NegateRoundingMode(mode) : mode, increment);
    }

    /// <summary>The options of a <c>round()</c> call: a string is the
    /// smallestUnit shorthand, undefined is a TypeError, anything else goes
    /// through <see cref="GetOptionsObject"/>.</summary>
    public static JsObject? GetRoundToOptions(JsRealm realm, JsValue roundTo)
    {
        if (roundTo.IsUndefined)
        {
            throw TemporalBuiltins.TypeError(realm, "round requires an argument");
        }

        if (!roundTo.IsString)
        {
            return GetOptionsObject(realm, roundTo);
        }

        var o = new JsObject(null);
        o.DefineOwnProperty("smallestUnit", PropertyDescriptor.Data(roundTo, writable: true, enumerable: true, configurable: true));
        return o;
    }

    // ----- numeric conversion -----

    /// <summary>Spec ToIntegerWithTruncation: RangeError for NaN and infinities.</summary>
    public static double ToIntegerWithTruncation(JsRealm realm, JsValue value)
    {
        var n = AbstractOperations.ToNumber(realm, value);
        return double.IsFinite(n)
            ? Math.Truncate(n) + 0.0
            : throw TemporalBuiltins.RangeError(realm, $"{JsValue.ToStringValue(JsValue.Number(n))} is not a finite number");
    }

    /// <summary>Spec ToPositiveIntegerWithTruncation.</summary>
    public static double ToPositiveIntegerWithTruncation(JsRealm realm, JsValue value)
    {
        var n = ToIntegerWithTruncation(realm, value);
        return n > 0 ? n : throw TemporalBuiltins.RangeError(realm, $"{n} is not a positive integer");
    }

    /// <summary>Spec ToIntegerIfIntegral: RangeError for a non-integral Number.</summary>
    public static double ToIntegerIfIntegral(JsRealm realm, JsValue value)
    {
        var n = AbstractOperations.ToNumber(realm, value);
        return double.IsFinite(n) && Math.Truncate(n) == n
            ? n + 0.0
            : throw TemporalBuiltins.RangeError(realm, $"{JsValue.ToStringValue(JsValue.Number(n))} is not an integer");
    }

    // ----- property bags -----

    private static readonly (TemporalFieldNames Field, string Name)[] s_fieldOrder =
    [
        (TemporalFieldNames.Day, "day"),
        (TemporalFieldNames.Era, "era"),
        (TemporalFieldNames.EraYear, "eraYear"),
        (TemporalFieldNames.Hour, "hour"),
        (TemporalFieldNames.Microsecond, "microsecond"),
        (TemporalFieldNames.Millisecond, "millisecond"),
        (TemporalFieldNames.Minute, "minute"),
        (TemporalFieldNames.Month, "month"),
        (TemporalFieldNames.MonthCode, "monthCode"),
        (TemporalFieldNames.Nanosecond, "nanosecond"),
        (TemporalFieldNames.Offset, "offset"),
        (TemporalFieldNames.Second, "second"),
        (TemporalFieldNames.TimeZone, "timeZone"),
        (TemporalFieldNames.Year, "year"),
    ];

    /// <summary>Spec PrepareCalendarFields. Reads the fields in alphabetical
    /// order. With <paramref name="partial"/>, TypeError when no field is
    /// present; otherwise TypeError for each missing field in
    /// <paramref name="required"/>, and absent time fields become 0.</summary>
    public static TemporalFields PrepareCalendarFields(JsRealm realm, string calendar, JsObject fields,
        TemporalFieldNames calendarFieldNames, TemporalFieldNames nonCalendarFieldNames, TemporalFieldNames required, bool partial)
    {
        var names = calendarFieldNames | nonCalendarFieldNames;
        if (calendar != TemporalCalendar.Iso8601)
        {
            names |= TemporalCalendar.CalendarExtraFields(calendar, calendarFieldNames);
        }

        var vm = realm.ActiveVm;
        var result = new TemporalFields();
        var any = false;
        foreach (var (field, name) in s_fieldOrder)
        {
            if ((names & field) == 0)
            {
                continue;
            }

            var value = AbstractOperations.Get(vm, fields, name);
            if (value.IsUndefined)
            {
                if (!partial && (required & field) != 0)
                {
                    throw TemporalBuiltins.TypeError(realm, $"required property '{name}' is missing or undefined");
                }

                continue;
            }

            any = true;
            switch (field)
            {
                case TemporalFieldNames.Day:
                    result.Day = ToPositiveIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Month:
                    result.Month = ToPositiveIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Era:
                    result.Era = AbstractOperations.ToStringJs(realm, value);
                    break;
                case TemporalFieldNames.EraYear:
                    result.EraYear = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Year:
                    result.Year = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Hour:
                    result.Hour = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Minute:
                    result.Minute = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Second:
                    result.Second = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Millisecond:
                    result.Millisecond = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Microsecond:
                    result.Microsecond = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.Nanosecond:
                    result.Nanosecond = ToIntegerWithTruncation(realm, value);
                    break;
                case TemporalFieldNames.MonthCode:
                    var code = ToPrimitiveString(realm, value, name);
                    result.MonthCode = TryParseMonthCode(code, out _, out _)
                        ? code
                        : throw TemporalBuiltins.RangeError(realm, $"{code} is not a valid month code");
                    break;
                case TemporalFieldNames.Offset:
                    var offset = ToPrimitiveString(realm, value, name);
                    result.Offset = IsUtcOffsetString(offset)
                        ? offset
                        : throw TemporalBuiltins.RangeError(realm, $"{offset} is not a valid UTC offset");
                    break;
                case TemporalFieldNames.TimeZone:
                    result.TimeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, value);
                    break;
            }
        }

        if (partial)
        {
            if (!any)
            {
                throw TemporalBuiltins.TypeError(realm, "a property bag must have at least one recognized property");
            }
        }
        else
        {
            DefaultTimeFields(result, names);
        }

        return result;
    }

    // Only the requested time fields get the 0 default; the others stay unset.
    private static void DefaultTimeFields(TemporalFields f, TemporalFieldNames names)
    {
        if ((names & TemporalFieldNames.Hour) != 0)
        {
            f.Hour ??= 0;
        }

        if ((names & TemporalFieldNames.Minute) != 0)
        {
            f.Minute ??= 0;
        }

        if ((names & TemporalFieldNames.Second) != 0)
        {
            f.Second ??= 0;
        }

        if ((names & TemporalFieldNames.Millisecond) != 0)
        {
            f.Millisecond ??= 0;
        }

        if ((names & TemporalFieldNames.Microsecond) != 0)
        {
            f.Microsecond ??= 0;
        }

        if ((names & TemporalFieldNames.Nanosecond) != 0)
        {
            f.Nanosecond ??= 0;
        }
    }

    /// <summary>Spec ToTemporalTimeRecord. With <paramref name="partial"/>,
    /// absent fields stay null; otherwise they default to 0. TypeError when
    /// no time field is present.</summary>
    public static TemporalFields ToTemporalTimeRecord(JsRealm realm, JsObject temporalTimeLike, bool partial)
    {
        var result = PrepareCalendarFields(realm, TemporalCalendar.Iso8601, temporalTimeLike,
            TemporalFieldNames.None, TemporalFieldNames.Time, TemporalFieldNames.None, partial: true);
        if (!partial)
        {
            DefaultTimeFields(result, TemporalFieldNames.Time);
        }

        return result;
    }

    /// <summary>Spec IsPartialTemporalObject: TypeError for a Temporal object
    /// or for a bag with <c>calendar</c> or <c>timeZone</c>.</summary>
    public static void RejectTemporalLikeObject(JsRealm realm, JsObject value)
    {
        if (value is PlainDateObject or PlainDateTimeObject or PlainMonthDayObject or PlainTimeObject
            or PlainYearMonthObject or ZonedDateTimeObject)
        {
            throw TemporalBuiltins.TypeError(realm, "argument must be a plain object, not a Temporal object");
        }

        if (!AbstractOperations.Get(realm.ActiveVm, value, "calendar").IsUndefined)
        {
            throw TemporalBuiltins.TypeError(realm, "argument must not have a calendar property");
        }

        if (!AbstractOperations.Get(realm.ActiveVm, value, "timeZone").IsUndefined)
        {
            throw TemporalBuiltins.TypeError(realm, "argument must not have a timeZone property");
        }
    }

    private static string ToPrimitiveString(JsRealm realm, JsValue value, string name)
    {
        var prim = AbstractOperations.ToPrimitive(realm.ActiveVm, value, "string");
        return prim.IsString ? prim.AsString : throw TemporalBuiltins.TypeError(realm, $"{name} must be a string");
    }

    /// <summary>ParseMonthCode syntax: <c>M</c>, two digits, optional <c>L</c>;
    /// <c>M00</c> is only valid with <c>L</c>.</summary>
    internal static bool TryParseMonthCode(string code, out int month, out bool leap)
    {
        month = 0;
        leap = false;
        if (code.Length is not (3 or 4) || code[0] != 'M' || !char.IsAsciiDigit(code[1]) || !char.IsAsciiDigit(code[2]))
        {
            return false;
        }

        if (code.Length == 4)
        {
            if (code[3] != 'L')
            {
                return false;
            }

            leap = true;
        }

        month = ((code[1] - '0') * 10) + (code[2] - '0');
        return month != 0 || leap;
    }

    /// <summary>Syntax check for a UTC offset string: sign, two-digit hour,
    /// and optional minutes, seconds and 1 to 9 fraction digits, in the basic
    /// or the extended format. Hours must be under 24 and minutes and seconds
    /// under 60.</summary>
    internal static bool IsUtcOffsetString(string s)
    {
        var span = s.AsSpan();
        if (span.Length < 3 || span[0] is not ('+' or '-'))
        {
            return false;
        }

        var i = 1;
        if (!TwoDigits(span, ref i, 23))
        {
            return false;
        }

        if (i == span.Length)
        {
            return true;
        }

        var extended = span[i] == ':';
        if (extended)
        {
            i++;
        }

        if (!TwoDigits(span, ref i, 59))
        {
            return false;
        }

        if (i == span.Length)
        {
            return true;
        }

        if (extended)
        {
            if (span[i] != ':')
            {
                return false;
            }

            i++;
        }

        if (!TwoDigits(span, ref i, 59))
        {
            return false;
        }

        if (i == span.Length)
        {
            return true;
        }

        if (span[i] is not ('.' or ','))
        {
            return false;
        }

        i++;
        var digits = span.Length - i;
        if (digits is < 1 or > 9)
        {
            return false;
        }

        foreach (var c in span[i..])
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TwoDigits(ReadOnlySpan<char> s, ref int i, int max)
    {
        if (i + 2 > s.Length || !char.IsAsciiDigit(s[i]) || !char.IsAsciiDigit(s[i + 1]))
        {
            return false;
        }

        var v = ((s[i] - '0') * 10) + (s[i + 1] - '0');
        i += 2;
        return v <= max;
    }
}
