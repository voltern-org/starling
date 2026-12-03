// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-402 Intl.DurationFormat (§13 of the 2025 edition). Each unit
/// is formatted with the engine's own NumberFormat and joined with its
/// ListFormat unit patterns, so the output follows the same locale data.</summary>
public static partial class IntlObj
{
    private static readonly string[] DurationUnits =
        ["years", "months", "weeks", "days", "hours", "minutes", "seconds", "milliseconds", "microseconds", "nanoseconds"];

    private static readonly string[] DateUnitStyles = ["long", "short", "narrow"];
    private static readonly string[] TimeUnitStyles = ["long", "short", "narrow", "numeric", "2-digit"];
    private static readonly string[] SubsecondUnitStyles = ["long", "short", "narrow", "numeric"];
    private static readonly string[] DisplayValues = ["auto", "always"];

    private sealed class DurationFormatState
    {
        public required string Locale { get; init; }

        public required string NumberingSystem { get; init; }

        public required string Style { get; init; }

        /// <summary>Style of each unit in <see cref="DurationUnits"/> order; "fractional" for a sub-second unit folded into the next larger one.</summary>
        public required string[] UnitStyles { get; init; }

        public required string[] UnitDisplays { get; init; }

        /// <summary>Null when the option was absent.</summary>
        public required int? FractionalDigits { get; init; }
    }

    private sealed class IntlDurationFormatObject(JsObject prototype, DurationFormatState state) : JsObject(prototype)
    {
        public DurationFormatState State { get; } = state;
    }

    private static void InstallDurationFormat(JsRealm realm, JsObject intl)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, "DurationFormat", 0, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Constructor Intl.DurationFormat requires 'new'"));
            }

            // The prototype is read before any option, as OrdinaryCreateFromConstructor runs first.
            var instProto = IntlPrototypeFor(realm, newTarget, "DurationFormat", proto);
            var state = CreateDurationFormatState(realm,
                args.Length > 0 ? args[0] : JsValue.Undefined,
                args.Length > 1 ? args[1] : JsValue.Undefined);
            return JsValue.Object(new IntlDurationFormatObject(instProto, state));
        }, isConstructor: true);
        WireIntlCtor(realm, intl, ctor, proto, "DurationFormat", "Intl.DurationFormat",
            tag => BestAvailableDurationLocale(tag) is not null);

        IntrinsicHelpers.DefineMethod(realm, proto, "format", 1, (thisV, args) =>
        {
            var df = RequireDurationFormat(realm, thisV);
            var record = ToDurationRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var sb = new System.Text.StringBuilder();
            foreach (var part in PartitionDurationFormatPattern(realm, df.State, record))
            {
                sb.Append(part.Value);
            }

            return JsValue.String(sb.ToString());
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "formatToParts", 1, (thisV, args) =>
        {
            var df = RequireDurationFormat(realm, thisV);
            var record = ToDurationRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var arr = new JsArray(realm);
            foreach (var part in PartitionDurationFormatPattern(realm, df.State, record))
            {
                var obj = realm.NewOrdinaryObject();
                obj.Set("type", JsValue.String(part.Type));
                obj.Set("value", JsValue.String(part.Value));
                if (part.Unit is not null)
                {
                    obj.Set("unit", JsValue.String(part.Unit));
                }

                arr.Push(JsValue.Object(obj));
            }

            return JsValue.Object(arr);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "resolvedOptions", 0, (thisV, _) =>
        {
            var df = RequireDurationFormat(realm, thisV).State;
            var o = realm.NewOrdinaryObject();
            o.Set("locale", JsValue.String(df.Locale));
            o.Set("numberingSystem", JsValue.String(df.NumberingSystem));
            o.Set("style", JsValue.String(df.Style));
            for (var i = 0; i < DurationUnits.Length; i++)
            {
                var style = df.UnitStyles[i];
                o.Set(DurationUnits[i], JsValue.String(style == "fractional" ? "numeric" : style));
                o.Set(DurationUnits[i] + "Display", JsValue.String(df.UnitDisplays[i]));
            }

            if (df.FractionalDigits is { } fd)
            {
                o.Set("fractionalDigits", JsValue.Number(fd));
            }

            return JsValue.Object(o);
        });
    }

    private static IntlDurationFormatObject RequireDurationFormat(JsRealm realm, JsValue thisV)
        => thisV.IsObject && thisV.AsObject is IntlDurationFormatObject df
            ? df
            : throw new JsThrow(realm.NewTypeError("Intl.DurationFormat method called on incompatible receiver"));

    private static DurationFormatState CreateDurationFormatState(JsRealm realm, JsValue locales, JsValue optionsValue)
    {
        var requested = ReadRequestedLocales(realm, locales);
        var options = GetOptionsObject(realm, optionsValue);
        _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
        var nuOption = GetOptionEnum(realm, options, "numberingSystem", null, null);
        if (nuOption is not null && !IsWellFormedNumberingSystem(nuOption))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid numberingSystem: \"{nuOption}\""));
        }

        var (name, nu) = ResolveDurationLocale(requested, nuOption);
        var baseStyle = GetOptionEnum(realm, options, "style", ["long", "short", "narrow", "digital"], "short")!;
        var unitStyles = new string[DurationUnits.Length];
        var unitDisplays = new string[DurationUnits.Length];
        var prevStyle = "";
        for (var i = 0; i < DurationUnits.Length; i++)
        {
            var unit = DurationUnits[i];
            var styles = i < 4 ? DateUnitStyles : i < 7 ? TimeUnitStyles : SubsecondUnitStyles;
            var digitalBase = i < 4 ? "short" : "numeric";
            var (style, display) = GetDurationUnitOptions(realm, options, unit, baseStyle, styles, digitalBase, prevStyle);
            unitStyles[i] = style;
            unitDisplays[i] = display;
            if (i is >= 4 and <= 8)
            {
                prevStyle = style;
            }
        }

        return new DurationFormatState
        {
            Locale = name,
            NumberingSystem = nu,
            Style = baseStyle,
            UnitStyles = unitStyles,
            UnitDisplays = unitDisplays,
            FractionalDigits = GetNumberOptionSpec(realm, options, "fractionalDigits", 0, 9, null),
        };
    }

    /// <summary>ResolveLocale over the locales that have duration unit names.</summary>
    private static (string Name, string Nu) ResolveDurationLocale(List<string> requested, string? nuOption)
    {
        foreach (var tag in requested)
        {
            if (BestAvailableDurationLocale(tag) is { } available)
            {
                return ResolveNumberingSystem(available, ExtensionValue(tag, "nu"), nuOption);
            }
        }

        return ResolveNumberingSystem(BestAvailableDurationLocale(DefaultLocale)!, null, nuOption);
    }

    /// <summary>BestAvailableLocale (ECMA-402 §9.2.2) over
    /// <see cref="DurationFormatLocales"/>; null when no prefix of the tag is available.</summary>
    private static string? BestAvailableDurationLocale(string tag)
    {
        var candidate = StripExtensions(tag);
        while (true)
        {
            if (DurationFormatLocales.Contains(candidate))
            {
                return candidate;
            }

            var pos = candidate.LastIndexOf('-');
            if (pos < 0)
            {
                return null;
            }

            if (pos >= 2 && candidate[pos - 2] == '-')
            {
                pos -= 2;
            }

            candidate = candidate[..pos];
        }
    }

    /// <summary>GetDurationUnitOptions, including ValidateDurationUnitStyle.
    /// No supported locale uses two-digit hours in the digital format.</summary>
    private static (string Style, string Display) GetDurationUnitOptions(
        JsRealm realm, JsObject? options, string unit, string baseStyle, string[] styles, string digitalBase, string prevStyle)
    {
        var style = GetOptionEnum(realm, options, unit, styles, null);
        var displayDefault = "always";
        var isHms = unit is "hours" or "minutes" or "seconds";
        if (style is null)
        {
            if (baseStyle == "digital")
            {
                if (!isHms)
                {
                    displayDefault = "auto";
                }

                style = digitalBase;
            }
            else if (prevStyle is "fractional" or "numeric" or "2-digit")
            {
                if (unit is not ("minutes" or "seconds"))
                {
                    displayDefault = "auto";
                }

                style = "numeric";
            }
            else
            {
                displayDefault = "auto";
                style = baseStyle;
            }
        }

        if (style == "numeric" && unit is "milliseconds" or "microseconds" or "nanoseconds")
        {
            style = "fractional";
            displayDefault = "auto";
        }

        var display = GetOptionEnum(realm, options, unit + "Display", DisplayValues, displayDefault)!;
        if (display == "always" && style == "fractional")
        {
            throw new JsThrow(realm.NewRangeError($"{unit}Display \"always\" is not allowed with a fractional {unit} style"));
        }

        if (prevStyle == "fractional" && style != "fractional")
        {
            throw new JsThrow(realm.NewRangeError($"{unit} style \"{style}\" cannot follow a fractional unit"));
        }

        if (prevStyle is "numeric" or "2-digit" && style is not ("fractional" or "numeric" or "2-digit"))
        {
            throw new JsThrow(realm.NewRangeError($"{unit} style \"{style}\" cannot follow a numeric unit"));
        }

        if (unit is "minutes" or "seconds" && prevStyle is "numeric" or "2-digit")
        {
            style = "2-digit";
        }

        return (style, display);
    }

    /// <summary>ToDurationRecord: reads the ten fields in alphabetical order
    /// with ToIntegerIfIntegral, then applies IsValidDuration. With Temporal it
    /// is ToTemporalDuration: a string is parsed and a Temporal.Duration gives
    /// its internal fields, so the prototype getters are not called.</summary>
    private static double[] ToDurationRecord(JsRealm realm, JsValue input)
    {
        if ((input.IsObject && input.AsObject is Temporal.DurationObject) || input.IsString)
        {
            var d = Temporal.TemporalDuration.ToTemporalDuration(realm, input);
            return [d.Years, d.Months, d.Weeks, d.Days, d.Hours, d.Minutes, d.Seconds, d.Milliseconds, d.Microseconds, d.Nanoseconds];
        }

        if (!input.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Duration must be an object"));
        }

        var obj = input.AsObject;
        var result = new double[10];
        var any = false;
        foreach (var unit in (ReadOnlySpan<string>)["days", "hours", "microseconds", "milliseconds", "minutes", "months", "nanoseconds", "seconds", "weeks", "years"])
        {
            var value = AbstractOperations.Get(realm.ActiveVm, obj, unit);
            if (value.IsUndefined)
            {
                continue;
            }

            any = true;
            var numeric = AbstractOperations.ToNumeric(realm, value);
            if (numeric.IsBigInt)
            {
                throw new JsThrow(realm.NewTypeError("Cannot convert a BigInt value to a number"));
            }

            var n = JsValue.ToNumber(numeric);
            if (!double.IsFinite(n) || Math.Truncate(n) != n)
            {
                throw new JsThrow(realm.NewRangeError($"Duration field \"{unit}\" must be an integer"));
            }

            result[Array.IndexOf(DurationUnits, unit)] = n + 0.0;
        }

        if (!any)
        {
            throw new JsThrow(realm.NewTypeError("Duration must have at least one duration property"));
        }

        if (!IsValidDurationRecord(result))
        {
            throw new JsThrow(realm.NewRangeError("Duration is out of range"));
        }

        return result;
    }

    private static bool IsValidDurationRecord(double[] d)
    {
        var sign = 0;
        foreach (var v in d)
        {
            var s = Math.Sign(v);
            if (s != 0)
            {
                if (sign != 0 && s != sign)
                {
                    return false;
                }

                sign = s;
            }
        }

        const double TwoPow32 = 4294967296d;
        if (Math.Abs(d[0]) >= TwoPow32 || Math.Abs(d[1]) >= TwoPow32 || Math.Abs(d[2]) >= TwoPow32)
        {
            return false;
        }

        // Normalized seconds in nanoseconds: days through nanoseconds must stay below 2^53 seconds.
        var ns = new BigInteger(d[3]) * 86_400_000_000_000
            + new BigInteger(d[4]) * 3_600_000_000_000
            + new BigInteger(d[5]) * 60_000_000_000
            + new BigInteger(d[6]) * 1_000_000_000
            + new BigInteger(d[7]) * 1_000_000
            + new BigInteger(d[8]) * 1_000
            + new BigInteger(d[9]);
        var limit = BigInteger.Pow(2, 53) * 1_000_000_000;
        return BigInteger.Abs(ns) < limit;
    }

    private readonly record struct DurationPart(string Type, string Value, string? Unit);

    /// <summary>Exact decimal value of seconds, milliseconds or microseconds
    /// with all smaller units folded in (exponent 9, 6 or 3).</summary>
    private static DecimalNum DurationToFractional(double[] d, int exponent)
    {
        BigInteger ns = new BigInteger(d[9]);
        if (exponent >= 3)
        {
            ns += new BigInteger(d[8]) * 1_000;
        }

        if (exponent >= 6)
        {
            ns += new BigInteger(d[7]) * 1_000_000;
        }

        if (exponent >= 9)
        {
            ns += new BigInteger(d[6]) * 1_000_000_000;
        }

        var negative = ns.Sign < 0;
        var digits = BigInteger.Abs(ns).ToString(CultureInfo.InvariantCulture).PadLeft(exponent + 1, '0');
        var text = (negative ? "-" : "") + digits[..^exponent] + "." + digits[^exponent..];
        return DecimalNum.FromNumericString(text);
    }

    /// <summary>PartitionDurationFormatPattern: one NumberFormat per shown
    /// unit, numeric units joined by the time separator, then the ListFormat
    /// unit pattern of the base style.</summary>
    private static List<DurationPart> PartitionDurationFormatPattern(JsRealm realm, DurationFormatState df, double[] d)
    {
        var groups = new List<List<DurationPart>>();
        var needSeparator = false;
        var displayNegativeSign = true;
        var negativeDuration = Array.Exists(d, v => v < 0);

        for (var i = 0; i < DurationUnits.Length; i++)
        {
            var unit = DurationUnits[i];
            var style = df.UnitStyles[i];
            var display = df.UnitDisplays[i];
            var nfUnit = unit[..^1];
            var nfOpts = realm.NewObjectWithProto(null);
            DecimalNum value = DecimalNum.FromDouble(d[i]);
            var isZero = d[i] == 0;
            var done = false;

            if (i is >= 6 and <= 8 && df.UnitStyles[i + 1] == "fractional")
            {
                var exponent = 9 - (i - 6) * 3;
                value = DurationToFractional(d, exponent);
                isZero = true;
                for (var j = i; j < DurationUnits.Length; j++)
                {
                    isZero &= d[j] == 0;
                }

                nfOpts.Set("maximumFractionDigits", JsValue.Number(df.FractionalDigits ?? 9));
                nfOpts.Set("minimumFractionDigits", JsValue.Number(df.FractionalDigits ?? 0));
                nfOpts.Set("roundingMode", JsValue.String("trunc"));
                done = true;
            }

            var displayRequired = false;
            if (unit == "minutes" && needSeparator)
            {
                displayRequired = df.UnitDisplays[6] == "always" || d[6] != 0 || d[7] != 0 || d[8] != 0 || d[9] != 0;
            }

            if (!isZero || display != "auto" || displayRequired)
            {
                if (displayNegativeSign)
                {
                    displayNegativeSign = false;
                    if (isZero && negativeDuration)
                    {
                        value = DecimalNum.Zero(negative: true);
                    }
                }
                else
                {
                    nfOpts.Set("signDisplay", JsValue.String("never"));
                }

                nfOpts.Set("numberingSystem", JsValue.String(df.NumberingSystem));
                if (style == "2-digit")
                {
                    nfOpts.Set("minimumIntegerDigits", JsValue.Number(2));
                }

                var numeric = style is "numeric" or "2-digit" or "fractional";
                if (!numeric)
                {
                    nfOpts.Set("style", JsValue.String("unit"));
                    nfOpts.Set("unit", JsValue.String(nfUnit));
                    nfOpts.Set("unitDisplay", JsValue.String(style));
                }
                else
                {
                    nfOpts.Set("useGrouping", JsValue.False);
                }

                var nf = CreateNumberFormatState(realm, JsValue.String(df.Locale), JsValue.Object(nfOpts));
                List<DurationPart> list;
                if (!needSeparator)
                {
                    list = [];
                }
                else
                {
                    list = groups[^1];
                    list.Add(new DurationPart("literal", TimeSeparatorFor(df.Locale), null));
                }

                foreach (var p in PartitionNumberPattern(nf, value))
                {
                    list.Add(new DurationPart(p.Type, p.Value, nfUnit));
                }

                if (!needSeparator)
                {
                    if (style is "2-digit" or "numeric")
                    {
                        needSeparator = true;
                    }

                    groups.Add(list);
                }
            }

            if (done)
            {
                break;
            }
        }

        var listStyle = df.Style == "digital" ? "short" : df.Style;
        var patterns = ListPatternsFor(StripExtensions(df.Locale), "unit", listStyle);
        var result = new List<DurationPart>();
        for (var i = 0; i < groups.Count; i++)
        {
            if (i > 0)
            {
                result.Add(new DurationPart("literal", SeparatorBefore(patterns, groups.Count, i), null));
            }

            result.AddRange(groups[i]);
        }

        return result;
    }
}
