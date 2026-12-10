using System.Numerics;
using SysMath = System.Math;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §21.3 The Math Object. Installs the global <c>Math</c> namespace object on
/// the realm's global object as a non-callable, non-constructible plain object
/// with the full set of constants and static methods.
/// </summary>
/// <remarks>
/// Constants are sealed (non-writable + non-enumerable + non-configurable) per
/// spec; static methods follow the typical builtin descriptor
/// (writable + non-enumerable + configurable). Argument coercion routes through
/// <see cref="AbstractOperations.ToNumber(JsRealm, JsValue)"/>, so objects run
/// ToPrimitive and every argument converts before any result is computed. Several methods
/// deviate from the .NET <c>System.Math</c> behavior and are noted inline
/// (notably <c>round</c>, <c>sign</c>, <c>pow(NaN, 0)</c>, and variadic
/// <c>max</c>/<c>min</c>).
/// </remarks>
public static class MathObj
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var math = new JsObject(realm.ObjectPrototype);

        // ---------- Constants (sealed) ---------------------------------------
        DefineConst(math, "E", SysMath.E);
        DefineConst(math, "LN10", SysMath.Log(10));
        DefineConst(math, "LN2", SysMath.Log(2));
        DefineConst(math, "LOG10E", 0.4342944819032518); // 1 / ln(10) in double arithmetic is one ulp low
        DefineConst(math, "LOG2E", 1.0 / SysMath.Log(2));
        DefineConst(math, "PI", SysMath.PI);
        DefineConst(math, "SQRT1_2", SysMath.Sqrt(0.5));
        DefineConst(math, "SQRT2", SysMath.Sqrt(2));

        // ---------- Single-argument methods ----------------------------------
        DefineUnary(realm, math, "abs", SysMath.Abs);
        DefineUnary(realm, math, "acos", SysMath.Acos);
        DefineUnary(realm, math, "acosh", SysMath.Acosh);
        DefineUnary(realm, math, "asin", SysMath.Asin);
        DefineUnary(realm, math, "asinh", SysMath.Asinh);
        DefineUnary(realm, math, "atan", SysMath.Atan);
        DefineUnary(realm, math, "atanh", SysMath.Atanh);
        DefineUnary(realm, math, "cbrt", SysMath.Cbrt);
        DefineUnary(realm, math, "ceil", SysMath.Ceiling);
        DefineUnary(realm, math, "cos", SysMath.Cos);
        DefineUnary(realm, math, "cosh", SysMath.Cosh);
        DefineUnary(realm, math, "exp", SysMath.Exp);
        DefineUnary(realm, math, "expm1", Expm1);
        DefineUnary(realm, math, "floor", SysMath.Floor);
        DefineUnary(realm, math, "fround", x => (double)(float)x);
        DefineUnary(realm, math, "f16round", x => (double)(Half)x);
        DefineUnary(realm, math, "log", SysMath.Log);
        DefineUnary(realm, math, "log10", SysMath.Log10);
        DefineUnary(realm, math, "log1p", Log1p);
        DefineUnary(realm, math, "log2", SysMath.Log2);
        DefineUnary(realm, math, "sin", SysMath.Sin);
        DefineUnary(realm, math, "sinh", SysMath.Sinh);
        DefineUnary(realm, math, "sqrt", SysMath.Sqrt);
        DefineUnary(realm, math, "tan", SysMath.Tan);
        DefineUnary(realm, math, "tanh", SysMath.Tanh);
        DefineUnary(realm, math, "trunc", SysMath.Truncate);

        // Math.round — JS rounds half toward +∞ (NOT to even, NOT away from zero).
        // .NET's Math.Round uses banker's rounding by default, so we hand-roll.
        DefineUnary(realm, math, "round", JsRound);

        // Math.sign — preserves signed zero (Math.sign(-0) === -0).
        DefineUnary(realm, math, "sign", JsSign);

        // Math.clz32 — count leading zeroes of ToUint32(x). 32 when x is 0.
        DefineUnary(realm, math, "clz32", x => Clz32(x));

        // Math.random — pseudo-random number in [0, 1). §21.3.2.27 leaves the
        // algorithm implementation-defined and explicitly non-cryptographic;
        // Random.Shared is thread-safe (.NET 6+) which matters because the
        // engine may pump callbacks across threads.
        IntrinsicHelpers.DefineMethod(realm, math, "random", 0,
            (_, _) => JsValue.Number(System.Random.Shared.NextDouble()));

        // ---------- Two-argument methods -------------------------------------
        IntrinsicHelpers.DefineMethod(realm, math, "atan2", 2, (_, args) =>
        {
            var y = AbstractOperations.ToNumber(realm, Arg(args, 0));
            var x = AbstractOperations.ToNumber(realm, Arg(args, 1));
            return JsValue.Number(SysMath.Atan2(y, x));
        });

        IntrinsicHelpers.DefineMethod(realm, math, "pow", 2, (_, args) =>
        {
            var b = AbstractOperations.ToNumber(realm, Arg(args, 0));
            var e = AbstractOperations.ToNumber(realm, Arg(args, 1));
            return JsValue.Number(Pow(b, e));
        });

        IntrinsicHelpers.DefineMethod(realm, math, "imul", 2, (_, args) =>
        {
            var a = AbstractOperations.ToUint32(realm, Arg(args, 0));
            var b = AbstractOperations.ToUint32(realm, Arg(args, 1));
            // Truncate to Int32 after multiplication mod 2^32.
            unchecked
            {
                uint product = a * b;
                return JsValue.Number((int)product);
            }
        });

        // ---------- Variadic methods -----------------------------------------
        // Math.max / Math.min: spec length === 2 (declared as (value1, value2, ...values)).
        IntrinsicHelpers.DefineMethod(realm, math, "max", 2, (_, args) =>
        {
            // Math.max() === -Infinity per spec. Every argument converts first.
            var numbers = ToNumbersIfNeeded(realm, args);
            double best = double.NegativeInfinity;
            for (var i = 0; i < args.Length; i++)
            {
                var n = numbers is null ? args[i].AsNumber : numbers[i];
                if (double.IsNaN(n))
                {
                    return JsValue.NaN;
                }
                // +0 should beat -0 for max.
                if (n > best || (n == 0 && best == 0 && !double.IsNegative(n)))
                {
                    best = n;
                }
            }
            return JsValue.Number(best);
        });

        IntrinsicHelpers.DefineMethod(realm, math, "min", 2, (_, args) =>
        {
            // Math.min() === +Infinity per spec.
            var numbers = ToNumbersIfNeeded(realm, args);
            double best = double.PositiveInfinity;
            for (var i = 0; i < args.Length; i++)
            {
                var n = numbers is null ? args[i].AsNumber : numbers[i];
                if (double.IsNaN(n))
                {
                    return JsValue.NaN;
                }

                if (n < best || (n == 0 && best == 0 && double.IsNegative(n)))
                {
                    best = n;
                }
            }
            return JsValue.Number(best);
        });

        // Math.hypot: spec length === 2 (declared as (value1, value2, ...values)).
        IntrinsicHelpers.DefineMethod(realm, math, "hypot", 2, (_, args) => JsValue.Number(Hypot(ToNumbers(realm, args))));

        IntrinsicHelpers.DefineMethod(realm, math, "sumPrecise", 1, (_, args) => JsValue.Number(SumPrecise(realm, Arg(args, 0))));

        // §21.3.1 Math[@@toStringTag] = "Math".
        math.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Math"), writable: false, enumerable: false, configurable: true));

        // Stamp Math on the global object as writable + configurable + non-enumerable.
        realm.GlobalObject.DefineOwnProperty("Math",
            PropertyDescriptor.Data(JsValue.Object(math),
                writable: true, enumerable: false, configurable: true));
    }

    // ----------------------------------------------------------- helpers

    private static void DefineConst(JsObject math, string name, double value)
    {
        math.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Number(value),
                writable: false, enumerable: false, configurable: false));
    }

    private static void DefineUnary(JsRealm realm, JsObject math, string name, Func<double, double> fn)
    {
        // All single-argument Math.* statics declare a spec length of 1.
        IntrinsicHelpers.DefineMethod(realm, math, name, 1, (_, args) =>
            JsValue.Number(fn(AbstractOperations.ToNumber(realm, Arg(args, 0)))));
    }

    private static JsValue Arg(JsValue[] args, int index) => args.Length > index ? args[index] : JsValue.Undefined;

    /// <summary>ToNumber of each argument, in order, or null when every
    /// argument is already a Number and converts to itself.</summary>
    private static double[]? ToNumbersIfNeeded(JsRealm realm, JsValue[] args)
    {
        foreach (var arg in args)
        {
            if (!arg.IsNumber)
            {
                return ToNumbers(realm, args);
            }
        }

        return null;
    }

    private static double[] ToNumbers(JsRealm realm, JsValue[] args)
    {
        var numbers = new double[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            numbers[i] = AbstractOperations.ToNumber(realm, args[i]);
        }

        return numbers;
    }

    /// <summary>§21.3.2.34 Math.sumPrecise. Elements are not coerced: a
    /// non-Number closes the iterator and throws TypeError.</summary>
    private static double SumPrecise(JsRealm realm, JsValue items)
    {
        if (items.IsNullish)
        {
            throw new JsThrow(realm.NewTypeError("Math.sumPrecise requires an iterable"));
        }

        var vm = realm.ActiveVm;
        var record = AbstractOperations.GetIterator(realm, vm, items);
        var sawPlusInfinity = false;
        var sawMinusInfinity = false;
        var sawNaN = false;
        var allMinusZero = true;
        var sum = BigInteger.Zero; // exact, in units of 2^-1074
        var count = 0L;
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } result)
        {
            var next = AbstractOperations.IteratorValue(vm, result);
            count++;
            if (count >= 9007199254740992L)
            {
                AbstractOperations.IteratorClose(vm, record, isThrowing: true);
                throw new JsThrow(realm.NewRangeError("Math.sumPrecise: too many values"));
            }

            if (!next.IsNumber)
            {
                AbstractOperations.IteratorClose(vm, record, isThrowing: true);
                throw new JsThrow(realm.NewTypeError("Math.sumPrecise: value is not a Number"));
            }

            var n = next.AsNumber;
            if (double.IsNaN(n))
            {
                sawNaN = true;
            }
            else if (double.IsPositiveInfinity(n))
            {
                sawPlusInfinity = true;
            }
            else if (double.IsNegativeInfinity(n))
            {
                sawMinusInfinity = true;
            }
            else if (!(n == 0 && double.IsNegative(n)))
            {
                allMinusZero = false;
                sum += ScaledMantissa(n);
            }
        }

        if (sawNaN || (sawPlusInfinity && sawMinusInfinity))
        {
            return double.NaN;
        }

        if (sawPlusInfinity || sawMinusInfinity)
        {
            return sawPlusInfinity ? double.PositiveInfinity : double.NegativeInfinity;
        }

        return allMinusZero ? -0.0 : RoundScaled(sum);
    }

    /// <summary>A finite double as an exact integer count of 2^-1074.</summary>
    private static BigInteger ScaledMantissa(double n)
    {
        var bits = BitConverter.DoubleToInt64Bits(n);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var fraction = bits & 0xFFFFFFFFFFFFFL;
        BigInteger mantissa = exponent == 0 ? fraction : fraction | (1L << 52);
        var shifted = mantissa << (exponent == 0 ? 0 : exponent - 1);
        return bits < 0 ? -shifted : shifted;
    }

    /// <summary>sum × 2^-1074 rounded to the nearest double, ties to even;
    /// +0 for an exact zero.</summary>
    private static double RoundScaled(BigInteger sum)
    {
        var negative = sum.Sign < 0;
        var magnitude = BigInteger.Abs(sum);
        var bits = (int)magnitude.GetBitLength();
        double result;
        if (bits <= 53)
        {
            result = SysMath.ScaleB((double)magnitude, -1074);
        }
        else
        {
            var shift = bits - 53;
            var mantissa = magnitude >> shift;
            var remainder = magnitude - (mantissa << shift);
            var half = BigInteger.One << (shift - 1);
            if (remainder > half || (remainder == half && !mantissa.IsEven))
            {
                mantissa += 1;
            }

            // Exact for finite results; ScaleB overflows to Infinity at 2^1024.
            result = SysMath.ScaleB((double)mantissa, shift - 1074);
        }

        return negative ? -result : result;
    }

    /// <summary>§6.1.6.1.3 Number::exponentiate. IEEE pow differs for a NaN
    /// exponent with base 1 and for |base| = 1 with an infinite exponent.</summary>
    internal static double Pow(double b, double e)
    {
        if (double.IsNaN(e))
        {
            return double.NaN;
        }

        if (e == 0)
        {
            return 1;
        }

        if (double.IsInfinity(e) && SysMath.Abs(b) == 1)
        {
            return double.NaN;
        }

        return SysMath.Pow(b, e);
    }

    /// <summary>§21.3.2.18: ±∞ wins over NaN; scaled to avoid overflow.</summary>
    private static double Hypot(double[] values)
    {
        var max = 0.0;
        var anyNaN = false;
        foreach (var n in values)
        {
            if (double.IsInfinity(n))
            {
                return double.PositiveInfinity;
            }

            anyNaN |= double.IsNaN(n);
            max = SysMath.Max(max, SysMath.Abs(n));
        }

        if (anyNaN)
        {
            return double.NaN;
        }

        if (max == 0)
        {
            return 0;
        }

        var sum = 0.0;
        foreach (var n in values)
        {
            var r = n / max;
            sum += r * r;
        }

        return SysMath.Sqrt(sum) * max;
    }

    /// <summary>e^x − 1, accurate near 0 and monotone.</summary>
    /// <remarks>
    /// Ported from fdlibm 5.3 <c>s_expm1.c</c> (<c>@(#)s_expm1.c 1.5 04/04/22</c>,
    /// https://www.netlib.org/fdlibm/s_expm1.c). The upstream notice follows.
    ///
    /// Copyright (C) 2004 by Sun Microsystems, Inc. All rights reserved.
    ///
    /// Permission to use, copy, modify, and distribute this
    /// software is freely granted, provided that this notice
    /// is preserved.
    /// </remarks>
    private static double Expm1(double x)
    {
        const double ln2Hi = 6.93147180369123816490e-01;
        const double ln2Lo = 1.90821492927058770002e-10;
        const double invLn2 = 1.44269504088896338700e+00;
        const double q1 = -3.33333333333331316428e-02;
        const double q2 = 1.58730158725481460165e-03;
        const double q3 = -7.93650757867487942473e-05;
        const double q4 = 4.00821782732936239552e-06;
        const double q5 = -2.01099218183624371326e-07;

        var high = (uint)(BitConverter.DoubleToInt64Bits(x) >> 32);
        var negative = (high & 0x80000000u) != 0;
        high &= 0x7FFFFFFFu;

        if (high >= 0x4043687Au)
        {
            // |x| >= 56 ln 2
            if (high >= 0x7FF00000u)
            {
                return double.IsNaN(x) ? x : negative ? -1 : x;
            }

            if (x > 7.09782712893383973096e+02)
            {
                return double.PositiveInfinity;
            }

            if (negative)
            {
                return -1;
            }
        }

        int k;
        double c = 0;
        if (high > 0x3FD62E42u)
        {
            // |x| > ln 2 / 2: reduce to x − k ln 2.
            double hi;
            double lo;
            if (high < 0x3FF0A2B2u)
            {
                k = negative ? -1 : 1;
                hi = negative ? x + ln2Hi : x - ln2Hi;
                lo = negative ? -ln2Lo : ln2Lo;
            }
            else
            {
                k = (int)((invLn2 * x) + (negative ? -0.5 : 0.5));
                hi = x - (k * ln2Hi);
                lo = k * ln2Lo;
            }

            x = hi - lo;
            c = (hi - x) - lo;
        }
        else if (high < 0x3C900000u)
        {
            return x; // |x| < 2^-54, including ±0
        }
        else
        {
            k = 0;
        }

        var hfx = 0.5 * x;
        var hxs = x * hfx;
        var r1 = 1 + (hxs * (q1 + (hxs * (q2 + (hxs * (q3 + (hxs * (q4 + (hxs * q5)))))))));
        var t = 3.0 - (r1 * hfx);
        var e = hxs * ((r1 - t) / (6.0 - (x * t)));
        if (k == 0)
        {
            return x - ((x * e) - hxs);
        }

        e = (x * (e - c)) - c;
        e -= hxs;
        if (k == -1)
        {
            return (0.5 * (x - e)) - 0.5;
        }

        if (k == 1)
        {
            return x < -0.25 ? -2.0 * (e - (x + 0.5)) : 1 + (2.0 * (x - e));
        }

        double y;
        if (k <= -2 || k > 56)
        {
            y = 1 - (e - x);
            return SysMath.ScaleB(y, k) - 1;
        }

        if (k < 20)
        {
            y = (1 - SysMath.ScaleB(1.0, -k)) - (e - x);
        }
        else
        {
            y = x - (e + SysMath.ScaleB(1.0, -k));
            y += 1;
        }

        return SysMath.ScaleB(y, k);
    }

    /// <summary>ln(1 + x) without cancellation near 0.</summary>
    private static double Log1p(double x)
    {
        if (double.IsNaN(x) || x == 0 || double.IsPositiveInfinity(x))
        {
            return x;
        }

        var u = 1 + x;
        return u == 1 ? x : SysMath.Log(u) * (x / (u - 1));
    }

    /// <summary>JS-style Math.round: rounds half toward +∞, with NaN / ±Infinity
    /// / signed-zero passthrough. <c>floor(x + 0.5)</c> is wrong where x + 0.5
    /// rounds, so the fraction is compared instead.</summary>
    private static double JsRound(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x))
        {
            return x;
        }

        if (x == 0)
        {
            return x; // preserves -0 / +0
        }
        // Math.round(-0.5) === -0, Math.round(-0.4) === -0, … negative values
        // in [-0.5, 0] round to -0. Math.round(0.5) === 1.
        if (x < 0 && x >= -0.5)
        {
            return -0.0;
        }

        if (x > 0 && x < 0.5)
        {
            return 0.0;
        }

        if (SysMath.Abs(x) >= 4503599627370496.0)
        {
            return x; // 2^52 and above are integers
        }

        var floor = SysMath.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    /// <summary>JS-style Math.sign: returns -0 for -0, +0 for +0, ±1 otherwise.</summary>
    private static double JsSign(double x)
    {
        if (double.IsNaN(x))
        {
            return double.NaN;
        }

        if (x > 0)
        {
            return 1.0;
        }

        if (x < 0)
        {
            return -1.0;
        }

        return x; // preserves signed zero
    }

    /// <summary>ToUint32 per §7.1.7 on a Number already converted.</summary>
    private static uint ToUint32(double n)
    {
        if (double.IsNaN(n) || double.IsInfinity(n) || n == 0)
        {
            return 0;
        }

        var i = SysMath.Truncate(n);
        // Modulo 2^32, then map to unsigned.
        var mod = i - SysMath.Floor(i / 4294967296.0) * 4294967296.0;
        return (uint)mod;
    }

    private static double Clz32(double x)
    {
        var u = ToUint32(x);
        if (u == 0)
        {
            return 32;
        }

        int c = 0;
        while ((u & 0x80000000u) == 0) { c++; u <<= 1; }
        return c;
    }
}
