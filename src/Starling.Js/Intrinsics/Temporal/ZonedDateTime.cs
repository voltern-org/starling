// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

internal sealed class ZonedDateTimeObject(JsObject prototype, BigInteger epochNs, TimeZoneId timeZone, string calendar) : JsObject(prototype)
{
    public BigInteger EpochNs { get; } = epochNs;
    public TimeZoneId TimeZone { get; } = timeZone;
    public string Calendar { get; } = calendar;
}

/// <summary>Temporal.ZonedDateTime. Arithmetic, rounding and transitions
/// are in <c>ZonedDateTime.Arithmetic.cs</c>.</summary>
internal static partial class TemporalZonedDateTime
{
    public static void Install(JsRealm realm, TemporalIntrinsics intrinsics, JsObject ns)
    {
        var ctor = TemporalBuiltins.DefineConstructor(realm, ns, "ZonedDateTime", 2, (newTarget, args) =>
        {
            var epochNs = TemporalInstant.ToBigInt(realm, TemporalBuiltins.Arg(args, 0));
            TemporalInstant.RequireValidEpochNs(realm, epochNs);
            var timeZone = TimeZoneFromIdentifier(realm, TemporalBuiltins.Arg(args, 1));
            var calendar = CalendarFromIdentifier(realm, TemporalBuiltins.Arg(args, 2));
            var proto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, intrinsics.ZonedDateTimePrototype,
                static r => TemporalIntrinsics.For(r).ZonedDateTimePrototype);
            return JsValue.Object(new ZonedDateTimeObject(proto, epochNs, timeZone, calendar));
        }, out var proto);
        intrinsics.ZonedDateTimePrototype = proto;

        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (_, args)
            => JsValue.Object(ToTemporalZonedDateTime(realm, TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, ctor, "compare", 2, (_, args) =>
        {
            var one = ToTemporalZonedDateTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            var two = ToTemporalZonedDateTime(realm, TemporalBuiltins.Arg(args, 1), JsValue.Undefined);
            return JsValue.Number(one.EpochNs.CompareTo(two.EpochNs));
        });

        InstallGetters(realm, proto);

        IntrinsicHelpers.DefineMethod(realm, proto, "with", 1,
            (thisV, args) => JsValue.Object(With(realm, This(realm, thisV, "with"), TemporalBuiltins.Arg(args, 0), TemporalBuiltins.Arg(args, 1))));
        IntrinsicHelpers.DefineMethod(realm, proto, "withPlainTime", 0, (thisV, args) =>
        {
            var zoned = This(realm, thisV, "withPlainTime");
            var date = TemporalTimeZone.GetIsoDateTimeFor(zoned.TimeZone, zoned.EpochNs).Date;
            var timeLike = TemporalBuiltins.Arg(args, 0);
            BigInteger epochNs;
            if (timeLike.IsUndefined)
            {
                epochNs = TemporalTimeZone.GetStartOfDay(realm, zoned.TimeZone, date);
            }
            else
            {
                var time = TemporalPlainTime.ToTemporalTime(realm, timeLike, JsValue.Undefined);
                epochNs = TemporalTimeZone.GetEpochNanosecondsFor(realm, zoned.TimeZone, new IsoDateTime(date, time),
                    Disambiguation.Compatible);
            }

            return JsValue.Object(Create(realm, epochNs, zoned.TimeZone, zoned.Calendar, proto));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "withTimeZone", 1, (thisV, args) =>
        {
            var zoned = This(realm, thisV, "withTimeZone");
            var timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(Create(realm, zoned.EpochNs, timeZone, zoned.Calendar, proto));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "withCalendar", 1, (thisV, args) =>
        {
            var zoned = This(realm, thisV, "withCalendar");
            var calendar = TemporalCalendar.ToTemporalCalendarIdentifier(realm, TemporalBuiltins.Arg(args, 0));
            return JsValue.Object(Create(realm, zoned.EpochNs, zoned.TimeZone, calendar, proto));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "equals", 1, (thisV, args) =>
        {
            var zoned = This(realm, thisV, "equals");
            var other = ToTemporalZonedDateTime(realm, TemporalBuiltins.Arg(args, 0), JsValue.Undefined);
            return JsValue.Boolean(zoned.EpochNs == other.EpochNs
                && TemporalTimeZone.TimeZoneEquals(zoned.TimeZone, other.TimeZone)
                && zoned.Calendar == other.Calendar);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0,
            (thisV, args) => JsValue.String(ToStringWithOptions(realm, This(realm, thisV, "toString"), TemporalBuiltins.Arg(args, 0))));
        IntrinsicHelpers.DefineMethod(realm, proto, "toLocaleString", 0, (thisV, _) => JsValue.String(
            TemporalZonedDateTimeToString(This(realm, thisV, "toLocaleString"), TimePrecision.Auto, ShowCalendarName.Auto, ShowTimeZoneName.Auto, ShowOffset.Auto,
            1, TemporalUnit.Nanosecond, RoundingMode.Trunc)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toJSON", 0, (thisV, _) => JsValue.String(
            TemporalZonedDateTimeToString(This(realm, thisV, "toJSON"), TimePrecision.Auto, ShowCalendarName.Auto, ShowTimeZoneName.Auto, ShowOffset.Auto,
            1, TemporalUnit.Nanosecond, RoundingMode.Trunc)));
        IntrinsicHelpers.DefineMethod(realm, proto, "valueOf", 0,
            (_, _) => throw TemporalBuiltins.TypeError(realm,
                "Temporal.ZonedDateTime cannot be compared with < or >; use Temporal.ZonedDateTime.compare() or equals()"));
        IntrinsicHelpers.DefineMethod(realm, proto, "toInstant", 0,
            (thisV, _) => JsValue.Object(TemporalInstant.Create(realm, This(realm, thisV, "toInstant").EpochNs,
                TemporalIntrinsics.For(realm).InstantPrototype)));
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDate", 0, (thisV, _) =>
        {
            var zoned = This(realm, thisV, "toPlainDate");
            var dateTime = TemporalTimeZone.GetIsoDateTimeFor(zoned.TimeZone, zoned.EpochNs);
            return JsValue.Object(TemporalPlainDate.Create(realm, dateTime.Date, zoned.Calendar,
                TemporalIntrinsics.For(realm).PlainDatePrototype));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainTime", 0, (thisV, _) =>
        {
            var zoned = This(realm, thisV, "toPlainTime");
            var dateTime = TemporalTimeZone.GetIsoDateTimeFor(zoned.TimeZone, zoned.EpochNs);
            return JsValue.Object(TemporalPlainTime.Create(realm, dateTime.Time));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toPlainDateTime", 0, (thisV, _) =>
        {
            var zoned = This(realm, thisV, "toPlainDateTime");
            var dateTime = TemporalTimeZone.GetIsoDateTimeFor(zoned.TimeZone, zoned.EpochNs);
            return JsValue.Object(TemporalPlainDateTime.Create(realm, dateTime, zoned.Calendar,
                TemporalIntrinsics.For(realm).PlainDateTimePrototype));
        });

        InstallArithmetic(realm, proto);
    }

    /// <summary>Spec CreateTemporalZonedDateTime. RangeError outside the instant limits.</summary>
    public static ZonedDateTimeObject Create(JsRealm realm, BigInteger epochNs, TimeZoneId timeZone, string calendar, JsObject prototype)
    {
        TemporalInstant.RequireValidEpochNs(realm, epochNs);
        return new(prototype, epochNs, timeZone, calendar);
    }

    /// <summary>Spec ToTemporalZonedDateTime. <paramref name="options"/> is
    /// the raw options argument (undefined when absent).</summary>
    public static ZonedDateTimeObject ToTemporalZonedDateTime(JsRealm realm, JsValue item, JsValue options)
    {
        IsoDate date;
        IsoTime? time;
        TimeZoneId timeZone;
        string calendar;
        string? offsetString;
        var hasUtcDesignator = false;
        var matchExactly = true;
        Disambiguation disambiguation;
        OffsetOption offsetOption;
        if (item.IsObject)
        {
            var obj = item.AsObject;
            if (obj is ZonedDateTimeObject zoned)
            {
                var resolved = TemporalOptions.GetOptionsObject(realm, options);
                TemporalOptions.GetTemporalDisambiguationOption(realm, resolved);
                TemporalOptions.GetTemporalOffsetOption(realm, resolved, OffsetOption.Reject);
                TemporalOptions.GetTemporalOverflowOption(realm, resolved);
                return Create(realm, zoned.EpochNs, zoned.TimeZone, zoned.Calendar, TemporalIntrinsics.For(realm).ZonedDateTimePrototype);
            }

            calendar = TemporalCalendar.GetTemporalCalendarIdentifierWithIsoDefault(realm, obj);
            var fields = TemporalOptions.PrepareCalendarFields(realm, calendar, obj, TemporalFieldNames.Date,
                TemporalFieldNames.Time | TemporalFieldNames.Offset | TemporalFieldNames.TimeZone,
                TemporalFieldNames.TimeZone, partial: false);
            timeZone = fields.TimeZone!;
            offsetString = fields.Offset;
            var resolvedOptions = TemporalOptions.GetOptionsObject(realm, options);
            disambiguation = TemporalOptions.GetTemporalDisambiguationOption(realm, resolvedOptions);
            offsetOption = TemporalOptions.GetTemporalOffsetOption(realm, resolvedOptions, OffsetOption.Reject);
            var overflow = TemporalOptions.GetTemporalOverflowOption(realm, resolvedOptions);
            var dateTime = InterpretTemporalDateTimeFields(realm, calendar, fields, overflow);
            date = dateTime.Date;
            time = dateTime.Time;
        }
        else
        {
            if (!item.IsString)
            {
                throw TemporalBuiltins.TypeError(realm, "Temporal.ZonedDateTime requires an ISO 8601 string or an object");
            }

            var text = item.AsString;
            if (!TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.ZonedDateTime, out var parsed))
            {
                throw TemporalBuiltins.RangeError(realm, $"Invalid Temporal.ZonedDateTime string: {text}");
            }

            timeZone = TemporalTimeZone.ToTemporalTimeZoneIdentifier(realm, JsValue.String(parsed.TimeZoneAnnotation!));
            offsetString = (parsed.UtcOffset as ParsedUtcOffset.Numeric)?.Text;
            hasUtcDesignator = parsed.UtcOffset is ParsedUtcOffset.UtcDesignator;
            calendar = CanonicalizeCalendar(realm, parsed.Calendar ?? TemporalCalendar.Iso8601);
            matchExactly = offsetString is not null && TemporalParse.OffsetHasSeconds(offsetString);
            var resolvedOptions = TemporalOptions.GetOptionsObject(realm, options);
            disambiguation = TemporalOptions.GetTemporalDisambiguationOption(realm, resolvedOptions);
            offsetOption = TemporalOptions.GetTemporalOffsetOption(realm, resolvedOptions, OffsetOption.Reject);
            TemporalOptions.GetTemporalOverflowOption(realm, resolvedOptions);
            date = new IsoDate(parsed.Year!.Value, parsed.Month, parsed.Day);
            time = parsed.Time;
        }

        var offsetBehaviour = hasUtcDesignator
            ? OffsetBehaviour.Exact
            : offsetString is null ? OffsetBehaviour.Wall : OffsetBehaviour.Option;
        long offsetNs = 0;
        if (offsetBehaviour == OffsetBehaviour.Option && !TemporalParse.TryParseDateTimeUtcOffset(offsetString!, out offsetNs))
        {
            throw TemporalBuiltins.RangeError(realm, $"Invalid UTC offset: {offsetString}");
        }

        var epochNs = TemporalTimeZone.InterpretIsoDateTimeOffset(realm, date, time, offsetBehaviour, offsetNs, timeZone,
            disambiguation, offsetOption, matchExactly);
        return Create(realm, epochNs, timeZone, calendar, TemporalIntrinsics.For(realm).ZonedDateTimePrototype);
    }

    /// <summary>Spec TemporalZonedDateTimeToString.</summary>
    public static string TemporalZonedDateTimeToString(ZonedDateTimeObject zoned, TimePrecision precision, ShowCalendarName showCalendar,
        ShowTimeZoneName showTimeZone, ShowOffset showOffset, long increment, TemporalUnit unit, RoundingMode mode)
    {
        var epochNs = TemporalInstant.RoundTemporalInstant(zoned.EpochNs, increment, unit, mode);
        var timeZone = zoned.TimeZone;
        var offsetNs = TemporalTimeZone.GetOffsetNanosecondsFor(timeZone, epochNs);
        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(timeZone, epochNs);
        var result = TemporalFormat.FormatIsoDateTime(dateTime, precision);
        if (showOffset != ShowOffset.Never)
        {
            result += TemporalFormat.FormatUtcOffsetRounded(offsetNs);
        }

        if (showTimeZone != ShowTimeZoneName.Never)
        {
            result += showTimeZone == ShowTimeZoneName.Critical ? "[!" + timeZone.Identifier + "]" : "[" + timeZone.Identifier + "]";
        }

        return result + TemporalFormat.FormatCalendarAnnotation(zoned.Calendar, showCalendar);
    }

    private static ZonedDateTimeObject This(JsRealm realm, JsValue thisV, string method)
        => TemporalBuiltins.Require<ZonedDateTimeObject>(realm, thisV, "Temporal.ZonedDateTime.prototype." + method);

    /// <summary>The time zone argument of the constructor: a String that is an
    /// offset or an available named time zone.</summary>
    private static TimeZoneId TimeZoneFromIdentifier(JsRealm realm, JsValue value)
    {
        if (!value.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "Temporal.ZonedDateTime time zone must be a string");
        }

        var id = value.AsString;
        if (!TemporalParse.TryParseTimeZoneIdentifier(id, out var parsed))
        {
            throw TemporalBuiltins.RangeError(realm, $"Invalid time zone: {id}");
        }

        return TimeZoneId.FromParsed(parsed) ?? throw TemporalBuiltins.RangeError(realm, $"Unknown time zone: {id}");
    }

    /// <summary>The calendar argument of the constructor: undefined or a String calendar id.</summary>
    private static string CalendarFromIdentifier(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return TemporalCalendar.Iso8601;
        }

        return value.IsString
            ? CanonicalizeCalendar(realm, value.AsString)
            : throw TemporalBuiltins.TypeError(realm, "Temporal.ZonedDateTime calendar must be a string");
    }

    private static string CanonicalizeCalendar(JsRealm realm, string id)
        => TemporalCalendar.TryCanonicalizeCalendar(id, out var canonical)
            ? canonical
            : throw TemporalBuiltins.RangeError(realm, $"Unknown calendar: {id}");

    /// <summary>Spec InterpretTemporalDateTimeFields.</summary>
    private static IsoDateTime InterpretTemporalDateTimeFields(JsRealm realm, string calendar, TemporalFields fields, Overflow overflow)
    {
        var date = TemporalCalendar.CalendarDateFromFields(realm, calendar, fields, overflow);
        if (!TemporalMath.TryRegulateTime(fields.Hour ?? 0, fields.Minute ?? 0, fields.Second ?? 0, fields.Millisecond ?? 0,
                fields.Microsecond ?? 0, fields.Nanosecond ?? 0, overflow, out var time))
        {
            throw TemporalBuiltins.RangeError(realm, "Time fields are out of range");
        }

        return new IsoDateTime(date, time);
    }

    /// <summary>Temporal.ZonedDateTime.prototype.with.</summary>
    private static ZonedDateTimeObject With(JsRealm realm, ZonedDateTimeObject zoned, JsValue like, JsValue optionsValue)
    {
        if (!like.IsObject)
        {
            throw TemporalBuiltins.TypeError(realm, "Temporal.ZonedDateTime.prototype.with requires an object");
        }

        TemporalOptions.RejectTemporalLikeObject(realm, like.AsObject);
        var timeZone = zoned.TimeZone;
        var calendar = zoned.Calendar;
        var offsetNs = TemporalTimeZone.GetOffsetNanosecondsFor(timeZone, zoned.EpochNs);
        var dateTime = TemporalTimeZone.GetIsoDateTimeFor(timeZone, zoned.EpochNs);
        var fields = TemporalCalendar.IsoDateToFields(calendar, dateTime.Date, TemporalFieldNames.Date);
        fields.Hour = dateTime.Time.Hour;
        fields.Minute = dateTime.Time.Minute;
        fields.Second = dateTime.Time.Second;
        fields.Millisecond = dateTime.Time.Millisecond;
        fields.Microsecond = dateTime.Time.Microsecond;
        fields.Nanosecond = dateTime.Time.Nanosecond;
        fields.Offset = TemporalFormat.FormatUtcOffsetNanoseconds(offsetNs);
        var partial = TemporalOptions.PrepareCalendarFields(realm, calendar, like.AsObject, TemporalFieldNames.Date,
            TemporalFieldNames.Time | TemporalFieldNames.Offset, TemporalFieldNames.None, partial: true);
        fields = TemporalCalendar.CalendarMergeFields(calendar, fields, partial);
        var options = TemporalOptions.GetOptionsObject(realm, optionsValue);
        var disambiguation = TemporalOptions.GetTemporalDisambiguationOption(realm, options);
        var offsetOption = TemporalOptions.GetTemporalOffsetOption(realm, options, OffsetOption.Prefer);
        var overflow = TemporalOptions.GetTemporalOverflowOption(realm, options);
        var result = InterpretTemporalDateTimeFields(realm, calendar, fields, overflow);
        if (!TemporalParse.TryParseDateTimeUtcOffset(fields.Offset!, out var newOffsetNs))
        {
            throw TemporalBuiltins.RangeError(realm, $"Invalid UTC offset: {fields.Offset}");
        }

        var epochNs = TemporalTimeZone.InterpretIsoDateTimeOffset(realm, result.Date, result.Time, OffsetBehaviour.Option,
            newOffsetNs, timeZone, disambiguation, offsetOption, matchExactly: true);
        return Create(realm, epochNs, timeZone, calendar, TemporalIntrinsics.For(realm).ZonedDateTimePrototype);
    }

    /// <summary>Temporal.ZonedDateTime.prototype.toString.</summary>
    private static string ToStringWithOptions(JsRealm realm, ZonedDateTimeObject zoned, JsValue optionsValue)
    {
        var options = TemporalOptions.GetOptionsObject(realm, optionsValue);
        var showCalendar = TemporalOptions.GetTemporalShowCalendarNameOption(realm, options);
        var digits = TemporalOptions.GetTemporalFractionalSecondDigitsOption(realm, options);
        var showOffset = TemporalOptions.GetTemporalShowOffsetOption(realm, options);
        var mode = TemporalOptions.GetRoundingModeOption(realm, options, RoundingMode.Trunc);
        var smallestUnit = TemporalOptions.GetTemporalUnitValuedOption(realm, options, "smallestUnit", required: false);
        var showTimeZone = TemporalOptions.GetTemporalShowTimeZoneNameOption(realm, options);
        TemporalOptions.ValidateTemporalUnitValue(realm, smallestUnit, TemporalUnitGroup.Time, []);
        if (smallestUnit == TemporalUnit.Hour)
        {
            throw TemporalBuiltins.RangeError(realm, "smallestUnit must not be \"hour\"");
        }

        var precision = TemporalOptions.ToSecondsStringPrecisionRecord(smallestUnit, digits);
        return TemporalZonedDateTimeToString(zoned, precision.Precision, showCalendar, showTimeZone, showOffset,
            precision.Increment, precision.Unit, mode);
    }

    private static void InstallGetters(JsRealm realm, JsObject proto)
    {
        void Getter(string name, Func<ZonedDateTimeObject, JsValue> read)
            => TemporalBuiltins.DefineGetter(realm, proto, name, thisV => read(This(realm, thisV, name)));

        IsoDateTime DateTimeOf(ZonedDateTimeObject z) => TemporalTimeZone.GetIsoDateTimeFor(z.TimeZone, z.EpochNs);

        void DateGetter(string name, Func<CalendarDateRecord, JsValue> read)
            => Getter(name, z => read(TemporalCalendar.CalendarIsoToDate(z.Calendar, DateTimeOf(z).Date)));

        void TimeGetter(string name, Func<IsoTime, int> read)
            => Getter(name, z => JsValue.Number(read(DateTimeOf(z).Time)));

        static JsValue OptionalNumber(int? value) => value is { } v ? JsValue.Number(v) : JsValue.Undefined;

        Getter("calendarId", z => JsValue.String(z.Calendar));
        Getter("timeZoneId", z => JsValue.String(z.TimeZone.Identifier));
        DateGetter("era", d => d.Era is { } era ? JsValue.String(era) : JsValue.Undefined);
        DateGetter("eraYear", d => OptionalNumber(d.EraYear));
        DateGetter("year", d => JsValue.Number(d.Year));
        DateGetter("month", d => JsValue.Number(d.Month));
        DateGetter("monthCode", d => JsValue.String(d.MonthCode));
        DateGetter("day", d => JsValue.Number(d.Day));
        TimeGetter("hour", t => t.Hour);
        TimeGetter("minute", t => t.Minute);
        TimeGetter("second", t => t.Second);
        TimeGetter("millisecond", t => t.Millisecond);
        TimeGetter("microsecond", t => t.Microsecond);
        TimeGetter("nanosecond", t => t.Nanosecond);
        Getter("epochMilliseconds", z =>
        {
            var ms = BigInteger.DivRem(z.EpochNs, 1_000_000, out var rem);
            return JsValue.Number((double)(rem.Sign < 0 ? ms - 1 : ms));
        });
        Getter("epochNanoseconds", z => JsValue.BigInt(z.EpochNs));
        DateGetter("dayOfWeek", d => JsValue.Number(d.DayOfWeek));
        DateGetter("dayOfYear", d => JsValue.Number(d.DayOfYear));
        DateGetter("weekOfYear", d => OptionalNumber(d.WeekOfYear));
        DateGetter("yearOfWeek", d => OptionalNumber(d.YearOfWeek));
        DateGetter("daysInWeek", d => JsValue.Number(d.DaysInWeek));
        DateGetter("daysInMonth", d => JsValue.Number(d.DaysInMonth));
        DateGetter("daysInYear", d => JsValue.Number(d.DaysInYear));
        DateGetter("monthsInYear", d => JsValue.Number(d.MonthsInYear));
        DateGetter("inLeapYear", d => JsValue.Boolean(d.InLeapYear));
        Getter("offsetNanoseconds", z => JsValue.Number(TemporalTimeZone.GetOffsetNanosecondsFor(z.TimeZone, z.EpochNs)));
        Getter("offset", z => JsValue.String(
            TemporalFormat.FormatUtcOffsetNanoseconds(TemporalTimeZone.GetOffsetNanosecondsFor(z.TimeZone, z.EpochNs))));
    }
}
