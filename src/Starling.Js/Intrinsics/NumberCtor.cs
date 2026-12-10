using System.Globalization;
using System.Numerics;
using System.Text;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>§21.1 Number Objects. Installs Number as callable/constructible,
/// its constants/statics, and Number.prototype formatting/value methods.</summary>
public static class NumberCtor
{
    private const double MaxSafeInteger = 9007199254740991d;
    private const double MinSafeInteger = -9007199254740991d;

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.NumberPrototype;

        JsNativeFunction? ctor = null;
        ctor = new JsNativeFunction(realm, "Number", length: 1, (newTarget, args) =>
        {
            // §21.1.1.1 step 1.a: Number(value) converts a BigInt numerically
            // (the only ToNumber-adjacent path that does).
            var n = args.Length == 0 ? 0 : ToNumberAllowBigInt(realm, args[0]);
            // §21.1.1.1: constructed → wrapper prototyped from new.target.
            if (IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                var box = realm.BoxNumber(JsValue.Number(n));
                var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, r => r.NumberPrototype);
                if (!ReferenceEquals(instProto, proto))
                {
                    box.SetPrototypeOf(instProto);
                }

                return JsValue.Object(box);
            }
            return JsValue.Number(n);
        }, isConstructor: true);
        DefineData(ctor, "prototype", JsValue.Object(proto), false, false, false);

        DefineConst(ctor, "EPSILON", Math.Pow(2, -52));
        DefineConst(ctor, "MAX_SAFE_INTEGER", MaxSafeInteger);
        DefineConst(ctor, "MIN_SAFE_INTEGER", MinSafeInteger);
        DefineConst(ctor, "MAX_VALUE", double.MaxValue);
        DefineConst(ctor, "MIN_VALUE", double.Epsilon);
        DefineConst(ctor, "POSITIVE_INFINITY", double.PositiveInfinity);
        DefineConst(ctor, "NEGATIVE_INFINITY", double.NegativeInfinity);
        DefineConst(ctor, "NaN", double.NaN);

        IntrinsicHelpers.DefineMethod(realm, ctor, "isFinite", 1, (_, args) => JsValue.Boolean(args.Length > 0 && args[0].IsNumber && double.IsFinite(args[0].AsNumber)));
        IntrinsicHelpers.DefineMethod(realm, ctor, "isInteger", 1, (_, args) => JsValue.Boolean(args.Length > 0 && IsInteger(args[0])));
        IntrinsicHelpers.DefineMethod(realm, ctor, "isNaN", 1, (_, args) => JsValue.Boolean(args.Length > 0 && args[0].IsNumber && double.IsNaN(args[0].AsNumber)));
        IntrinsicHelpers.DefineMethod(realm, ctor, "isSafeInteger", 1, (_, args) => JsValue.Boolean(args.Length > 0 && IsSafeInteger(args[0])));
        IntrinsicHelpers.DefineMethod(realm, ctor, "parseFloat", 1, (_, args) => ParseFloat(realm, args));
        IntrinsicHelpers.DefineMethod(realm, ctor, "parseInt", 2, (_, args) => ParseInt(realm, args));

        // Bulk-install constructor + the six prototype methods by adopting one
        // precomputed shape. Same creation order as the prior sequential install
        // (constructor was previously defined right after the prototype slot, then
        // the methods), so getOwnPropertyNames order is unchanged and the result
        // is byte-identical.
        IntrinsicHelpers.BulkInstallBuiltins(realm, proto, new[]
        {
            new IntrinsicHelpers.BulkMember("constructor", 0, null, JsValue.Object(ctor)),
            new IntrinsicHelpers.BulkMember("toString", 1, (thisV, args) => JsValue.String(NumberToString(ThisNumber(realm, thisV), args.Length > 0 ? args[0] : JsValue.Undefined, realm))),
            new IntrinsicHelpers.BulkMember("toFixed", 1, (thisV, args) => JsValue.String(ToFixed(ThisNumber(realm, thisV), args.Length > 0 ? args[0] : JsValue.Undefined, realm))),
            new IntrinsicHelpers.BulkMember("toPrecision", 1, (thisV, args) => ToPrecision(ThisNumber(realm, thisV), args.Length > 0 ? args[0] : JsValue.Undefined, realm)),
            new IntrinsicHelpers.BulkMember("toExponential", 1, (thisV, args) => JsValue.String(ToExponential(ThisNumber(realm, thisV), args.Length > 0 ? args[0] : JsValue.Undefined, realm))),
            new IntrinsicHelpers.BulkMember("valueOf", 0, (thisV, _) => JsValue.Number(ThisNumber(realm, thisV))),
            new IntrinsicHelpers.BulkMember("toLocaleString", 0, (thisV, args) => JsValue.String(IntlObj.FormatNumberToLocaleString(realm, ThisNumber(realm, thisV), args))),
        });

        realm.NumberConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("Number", PropertyDescriptor.Data(JsValue.Object(ctor), true, false, true));
    }

    /// <summary>§19.2.5 parseInt: ToString of the input before ToInt32 of the radix.</summary>
    private static JsValue ParseInt(JsRealm realm, JsValue[] args)
    {
        var input = AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var radix = AbstractOperations.ToInt32(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
        return JsValue.Number(ParseIntString(TrimStartJs(input), radix));
    }

    private static JsValue ParseFloat(JsRealm realm, JsValue[] args)
    {
        var input = AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        return JsValue.Number(ParseFloatString(TrimStartJs(input)));
    }

    private static ReadOnlySpan<char> TrimStartJs(string s)
    {
        var start = 0;
        while (start < s.Length && AbstractOperations.IsJsWhiteSpace(s[start]))
        {
            start++;
        }

        return s.AsSpan(start);
    }

    private static double ToNumberAllowBigInt(JsRealm realm, JsValue value)
    {
        // §21.1.1.1 step 1: ToNumeric, then a BigInt converts to the nearest Number.
        if (value.IsObject)
        {
            value = AbstractOperations.ToPrimitive(realm.ActiveVm, value, "number");
        }

        return value.IsBigInt
            ? AbstractOperations.BigIntegerToDouble(value.AsBigInt)
            : AbstractOperations.ToNumber(realm, value);
    }

    private static bool IsInteger(JsValue value)
    {
        if (!value.IsNumber)
        {
            return false;
        }

        var n = value.AsNumber;
        return double.IsFinite(n) && n == Math.Truncate(n);
    }

    private static bool IsSafeInteger(JsValue value) => IsInteger(value) && Math.Abs(value.AsNumber) <= MaxSafeInteger;

    private static double ThisNumber(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsNumber)
        {
            return thisV.AsNumber;
        }

        if (thisV.IsObject)
        {
            if (thisV.AsObject is JsPrimitiveBox box && box.Primitive.IsNumber)
            {
                return box.Primitive.AsNumber;
            }
        }
        throw new JsThrow(realm.NewTypeError("Number.prototype method called on incompatible receiver"));
    }

    /// <summary>§19.2.5 parseInt steps 4 to 16 on a trimmed string and a ToInt32 radix.</summary>
    private static double ParseIntString(ReadOnlySpan<char> s, int radix)
    {
        var pos = 0;
        var negative = false;
        if (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
        {
            negative = s[pos] == '-';
            pos++;
        }

        var stripPrefix = true;
        if (radix != 0)
        {
            if (radix < 2 || radix > 36)
            {
                return double.NaN;
            }

            stripPrefix = radix == 16;
        }
        else
        {
            radix = 10;
        }

        if (stripPrefix && pos + 1 < s.Length && s[pos] == '0' && (s[pos + 1] == 'x' || s[pos + 1] == 'X'))
        {
            radix = 16;
            pos += 2;
        }

        var start = pos;
        while (pos < s.Length && DigitValue(s[pos]) is var d && d >= 0 && d < radix)
        {
            pos++;
        }

        if (pos == start)
        {
            return double.NaN;
        }

        double value;
        if (radix == 10)
        {
            // Correctly rounded; the spec allows it for more than 20 significant digits.
            var digits = s[start..pos];
            if (!NumberConversion.TryParseDecimalFast(digits, out value))
            {
                value = double.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }
        else
        {
            var acc = BigInteger.Zero;
            for (var i = start; i < pos; i++)
            {
                acc = (acc * radix) + DigitValue(s[i]);
            }

            value = AbstractOperations.BigIntegerToDouble(acc);
        }

        return negative ? -value : value;
    }

    private static double ParseFloatString(ReadOnlySpan<char> s)
    {
        if (s.Length == 0)
        {
            return double.NaN;
        }

        var pos = 0;
        if (s[pos] == '+' || s[pos] == '-')
        {
            pos++;
        }

        if (s[pos..].StartsWith("Infinity", StringComparison.Ordinal))
        {
            return s[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        }

        var startDigits = pos;
        while (pos < s.Length && char.IsAsciiDigit(s[pos]))
        {
            pos++;
        }

        var before = pos > startDigits;
        if (pos < s.Length && s[pos] == '.')
        {
            pos++;
            var fracStart = pos;
            while (pos < s.Length && char.IsAsciiDigit(s[pos]))
            {
                pos++;
            }

            before = before || pos > fracStart;
        }
        if (!before)
        {
            return double.NaN;
        }

        if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
        {
            var expMark = pos++;
            if (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
            {
                pos++;
            }

            var expStart = pos;
            while (pos < s.Length && char.IsAsciiDigit(s[pos]))
            {
                pos++;
            }

            if (pos == expStart)
            {
                pos = expMark;
            }
        }
        if (NumberConversion.TryParseDecimalFast(s[..pos], out var d))
        {
            return d;
        }

        return double.TryParse(s[..pos], NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : double.NaN;
    }

    private static int DigitValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'z' => c - 'a' + 10,
        >= 'A' and <= 'Z' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>§21.1.3.6 Number.prototype.toString — base conversion for radix 2..36.</summary>
    private static string NumberToString(double n, JsValue radixValue, JsRealm realm)
    {
        var radix = radixValue.IsUndefined ? 10 : AbstractOperations.ToIntegerOrInfinity(realm, radixValue);
        if (radix < 2 || radix > 36)
        {
            throw new JsThrow(realm.NewRangeError("radix must be between 2 and 36"));
        }

        if (radix == 10)
        {
            return JsValue.ToStringValue(JsValue.Number(n));
        }

        var radixInt = (int)radix;
        if (double.IsNaN(n))
        {
            return "NaN";
        }

        if (double.IsPositiveInfinity(n))
        {
            return "Infinity";
        }

        if (double.IsNegativeInfinity(n))
        {
            return "-Infinity";
        }

        if (n == 0)
        {
            return "0";
        }

        var sign = n < 0 ? "-" : "";
        n = Math.Abs(n);
        var integer = Math.Truncate(n);
        var sb = new StringBuilder();
        do
        {
            var d = (int)(integer % radixInt);
            sb.Insert(0, "0123456789abcdefghijklmnopqrstuvwxyz"[d]);
            integer = Math.Floor(integer / radixInt);
        } while (integer > 0);
        var frac = n - Math.Truncate(n);
        if (frac > 0)
        {
            sb.Append('.');
            for (var i = 0; i < 32 && frac > 0; i++)
            {
                frac *= radixInt;
                var d = (int)Math.Floor(frac);
                sb.Append("0123456789abcdefghijklmnopqrstuvwxyz"[d]);
                frac -= d;
            }
        }
        return sign + sb;
    }

    /// <summary>§21.1.3.3 Number.prototype.toFixed, exact: n is the integer
    /// nearest to x × 10^f, the larger one on a tie.</summary>
    private static string ToFixed(double x, JsValue digitsValue, JsRealm realm)
    {
        var f = AbstractOperations.ToIntegerOrInfinity(realm, digitsValue);
        if (f < 0 || f > 100)
        {
            throw new JsThrow(realm.NewRangeError("toFixed() digits argument must be between 0 and 100"));
        }

        if (!double.IsFinite(x) || Math.Abs(x) >= 1e21)
        {
            return JsValue.ToStringValue(JsValue.Number(x));
        }

        var digits = (int)f;
        if (digits <= MaxFastFixedDigits)
        {
            return ToFixedFast(x, digits);
        }

        var sign = x < 0 ? "-" : "";
        var m = RoundScaled(Math.Abs(x), digits).ToString(CultureInfo.InvariantCulture);
        if (digits != 0)
        {
            if (m.Length <= digits)
            {
                m = new string('0', digits + 1 - m.Length) + m;
            }

            m = m[..^digits] + "." + m[^digits..];
        }

        return sign + m;
    }

    /// <summary>With |x| &lt; 1e21 &lt; 2^70 and 10^17 &lt; 2^57, the scaled
    /// significand stays below 2^127, so UInt128 holds it exactly.</summary>
    private const int MaxFastFixedDigits = 17;

    /// <summary>§21.1.3.3 steps 10 to 13 for a finite |x| &lt; 1e21 and
    /// f ≤ <see cref="MaxFastFixedDigits"/>: x = m × 2^e exactly, so n is
    /// ⌊m × 10^f / 2^−e⌋ rounded half up, all in integer arithmetic.</summary>
    private static string ToFixedFast(double x, int digits)
    {
        var bits = BitConverter.DoubleToInt64Bits(x);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var fraction = (ulong)bits & 0xFFFFFFFFFFFFFUL;
        var significand = exponent == 0 ? fraction : fraction | (1UL << 52);
        var binaryExponent = exponent == 0 ? -1074 : exponent - 1075;
        UInt128 num = significand;
        if (binaryExponent > 0)
        {
            num <<= binaryExponent;
        }

        for (var i = 0; i < digits; i++)
        {
            num *= 10;
        }

        UInt128 n;
        if (binaryExponent >= 0)
        {
            n = num;
        }
        else if (-binaryExponent >= 128)
        {
            // num < 2^127 ≤ 2^(k−1), so the quotient rounds down to 0.
            n = 0;
        }
        else
        {
            var k = -binaryExponent;
            n = num >> k;
            var remainder = num - (n << k);
            if (remainder >= (UInt128.One << (k - 1)))
            {
                n++;
            }
        }

        // Sign, 22 integer digits at most, the point and 17 fraction digits.
        Span<char> buffer = stackalloc char[48];
        var pos = 0;
        if (x < 0)
        {
            buffer[pos++] = '-';
        }

        Span<char> m = stackalloc char[40];
        n.TryFormat(m, out var len, default, CultureInfo.InvariantCulture);
        if (digits == 0)
        {
            m[..len].CopyTo(buffer[pos..]);
            return new string(buffer[..(pos + len)]);
        }

        if (len <= digits)
        {
            // Left-pad with zeros to digits + 1 chars, as step 12.a.i says.
            var pad = digits + 1 - len;
            buffer.Slice(pos, pad).Fill('0');
            m[..len].CopyTo(buffer[(pos + pad)..]);
            len = digits + 1;
            buffer.Slice(pos, len).CopyTo(m);
        }

        var intLen = len - digits;
        m[..intLen].CopyTo(buffer[pos..]);
        pos += intLen;
        buffer[pos++] = '.';
        m.Slice(intLen, digits).CopyTo(buffer[pos..]);
        return new string(buffer[..(pos + digits)]);
    }

    private static JsValue ToPrecision(double x, JsValue precisionValue, JsRealm realm)
    {
        if (precisionValue.IsUndefined)
        {
            return JsValue.String(JsValue.ToStringValue(JsValue.Number(x)));
        }

        var p = AbstractOperations.ToIntegerOrInfinity(realm, precisionValue);
        if (!double.IsFinite(x))
        {
            return JsValue.String(JsValue.ToStringValue(JsValue.Number(x)));
        }

        if (p < 1 || p > 100)
        {
            throw new JsThrow(realm.NewRangeError("toPrecision() argument must be between 1 and 100"));
        }

        var precision = (int)p;
        var sign = x < 0 ? "-" : "";
        x = Math.Abs(x);
        string m;
        var e = 0;
        if (x == 0)
        {
            m = new string('0', precision);
        }
        else
        {
            m = ExactDigits(x, precision, out e).ToString(CultureInfo.InvariantCulture);
            if (e < -6 || e >= precision)
            {
                return JsValue.String(sign + WithExponent(m, e));
            }
        }

        if (e == precision - 1)
        {
            return JsValue.String(sign + m);
        }

        m = e >= 0 ? m[..(e + 1)] + "." + m[(e + 1)..] : "0." + new string('0', -(e + 1)) + m;
        return JsValue.String(sign + m);
    }

    private static string ToExponential(double x, JsValue digitsValue, JsRealm realm)
    {
        var f = AbstractOperations.ToIntegerOrInfinity(realm, digitsValue);
        if (!double.IsFinite(x))
        {
            return JsValue.ToStringValue(JsValue.Number(x));
        }

        if (f < 0 || f > 100)
        {
            throw new JsThrow(realm.NewRangeError("toExponential() argument must be between 0 and 100"));
        }

        var sign = x < 0 ? "-" : "";
        x = Math.Abs(x);
        string m;
        var e = 0;
        if (x == 0)
        {
            m = new string('0', (int)f + 1);
        }
        else if (digitsValue.IsUndefined)
        {
            m = ShortestDigits(x, out e);
        }
        else
        {
            m = ExactDigits(x, (int)f + 1, out e).ToString(CultureInfo.InvariantCulture);
        }

        return sign + WithExponent(m, e);
    }

    /// <summary>d.ddd followed by e+N or e-N.</summary>
    private static string WithExponent(string digits, int e)
    {
        var mantissa = digits.Length > 1 ? digits[..1] + "." + digits[1..] : digits;
        return mantissa + "e" + (e >= 0 ? "+" : "-") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The integer nearest to x × 10^scale for a finite x ≥ 0, the
    /// larger one on a tie, computed without rounding error.</summary>
    private static BigInteger RoundScaled(double x, int scale)
    {
        var (num, den) = Scaled(x, scale);
        var q = BigInteger.DivRem(num, den, out var r);
        return r * 2 >= den ? q + 1 : q;
    }

    /// <summary>x × 10^scale as an exact fraction num / den.</summary>
    private static (BigInteger Num, BigInteger Den) Scaled(double x, int scale)
    {
        var bits = BitConverter.DoubleToInt64Bits(x);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var fraction = bits & 0xFFFFFFFFFFFFFL;
        BigInteger num = exponent == 0 ? fraction : fraction | (1L << 52);
        var binaryExponent = exponent == 0 ? -1074 : exponent - 1075;
        var den = BigInteger.One;
        if (binaryExponent >= 0)
        {
            num <<= binaryExponent;
        }
        else
        {
            den <<= -binaryExponent;
        }

        if (scale >= 0)
        {
            num *= BigInteger.Pow(10, scale);
        }
        else
        {
            den *= BigInteger.Pow(10, -scale);
        }

        return (num, den);
    }

    /// <summary>The p-digit integer n and exponent e for which n × 10^(e − p + 1)
    /// is nearest to x &gt; 0, the larger n on a tie.</summary>
    private static BigInteger ExactDigits(double x, int p, out int e)
    {
        // Exact e = floor(log10(x)): 10^e ≤ x, that is x × 10^−e ≥ 1, and x × 10^−(e+1) < 1.
        e = (int)Math.Floor(Math.Log10(x));
        while (Scaled(x, -e) is var (lo, loDen) && lo < loDen)
        {
            e--;
        }

        while (Scaled(x, -(e + 1)) is var (hi, hiDen) && hi >= hiDen)
        {
            e++;
        }

        var n = RoundScaled(x, p - 1 - e);
        if (n == BigInteger.Pow(10, p))
        {
            n /= 10;
            e++;
        }

        return n;
    }

    /// <summary>The shortest digits that round-trip x &gt; 0 (as Number::toString
    /// picks them), with the decimal exponent of the first digit.</summary>
    private static string ShortestDigits(double x, out int e)
    {
        var r = x.ToString("R", CultureInfo.InvariantCulture);
        var exp = 0;
        var ePos = r.IndexOf('E');
        if (ePos >= 0)
        {
            exp = int.Parse(r.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..ePos];
        }

        var dot = r.IndexOf('.');
        var intLen = dot < 0 ? r.Length : dot;
        var digits = dot < 0 ? r : r.Remove(dot, 1);
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0')
        {
            lead++;
        }

        e = exp + intLen - 1 - lead;
        return digits[lead..].TrimEnd('0') is { Length: > 0 } trimmed ? trimmed : "0";
    }

    private static void DefineConst(JsObject target, string name, double value) => DefineData(target, name, JsValue.Number(value), false, false, false);

    private static void DefineData(JsObject target, string name, JsValue value, bool writable, bool enumerable, bool configurable)
        => target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable, enumerable, configurable));
}
