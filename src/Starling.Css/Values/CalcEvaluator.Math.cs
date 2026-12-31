// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

public static partial class CalcEvaluator
{
    // Keep in sync with css_math.blood. Both paths use radians at the
    // numeric boundary and canonical CSS units for their input dimensions.
    private enum MathFunction { Sin = 1, Cos, Tan, Asin, Acos, Atan, Atan2, Sqrt, Exp, Log, Pow, Hypot, Progress = 21, UnclampedProgress }

    private static MathFunction Operation(string name) => name switch
    {
        "sin" => MathFunction.Sin,
        "cos" => MathFunction.Cos,
        "tan" => MathFunction.Tan,
        "asin" => MathFunction.Asin,
        "acos" => MathFunction.Acos,
        "atan" => MathFunction.Atan,
        "atan2" => MathFunction.Atan2,
        "sqrt" => MathFunction.Sqrt,
        "exp" => MathFunction.Exp,
        "log" => MathFunction.Log,
        "pow" => MathFunction.Pow,
        "hypot" => MathFunction.Hypot,
        "progress" => MathFunction.Progress,
        "progress-no-clamp" => MathFunction.UnclampedProgress,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static CalcNode MathFunc(string name, CalcNode[] args, MathScope scope)
    {
        var op = Operation(name);
        bool validArity = op switch
        {
            MathFunction.Progress or MathFunction.UnclampedProgress => args.Length == 3,
            MathFunction.Hypot => args.Length >= 1,
            MathFunction.Log => args.Length is 1 or 2,
            MathFunction.Atan2 or MathFunction.Pow => args.Length == 2,
            _ => args.Length == 1,
        };
        if (!validArity)
        {
            throw new FormatException($"Invalid number of arguments to {name}().");
        }

        var input = args[0].Type;
        for (int i = 1; i < args.Length; i++)
        {
            input = ConsistentType(input, args[i].Type);
        }

        // atan2() and hypot() accept dimensions, provided they can be
        // expressed in a common unit. Percentages can defer that decision.
        var resultType = op switch
        {
            // A number from a mix of lengths and percentages still has
            // a length percentage hint. Reject it in a scalar slot.
            MathFunction.Progress or MathFunction.UnclampedProgress
                when input != NumericType.Unknown && (input != NumericType.LengthPercentage || !scope.NoLengthBasis)
                => NumericType.Number,
            MathFunction.Hypot => input,
            MathFunction.Atan2 when input != NumericType.Unknown => NumericType.Angle,
            MathFunction.Asin or MathFunction.Acos or MathFunction.Atan when input == NumericType.Number => NumericType.Angle,
            MathFunction.Sin or MathFunction.Cos or MathFunction.Tan when input is NumericType.Number or NumericType.Angle => NumericType.Number,
            MathFunction.Sqrt or MathFunction.Exp or MathFunction.Log or MathFunction.Pow when input == NumericType.Number => NumericType.Number,
            _ => throw new FormatException($"Incompatible arguments to {name}()."),
        };
        if (resultType == NumericType.Unknown)
        {
            throw new FormatException($"Incompatible arguments to {name}().");
        }

        return CanFold(args) ? FoldMath(op, args) : new CalcFunction(name, args, resultType);
    }

    private static NumericType ConsistentType(NumericType a, NumericType b)
    {
        return a == b ? a : IsLengthPercentage(a) && IsLengthPercentage(b)
            ? NumericType.LengthPercentage : NumericType.Unknown;

        static bool IsLengthPercentage(NumericType t) => t is NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage;
    }

    internal static CalcNode FoldMath(string name, IReadOnlyList<CalcNode> args) => FoldMath(Operation(name), args);

    private static CalcNode FoldMath(MathFunction op, IReadOnlyList<CalcNode> args)
    {
        Span<double> values = args.Count <= 16 ? stackalloc double[args.Count] : new double[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            values[i] = GetAbsoluteValue(args[i]);
        }

        if (op is MathFunction.Sin or MathFunction.Cos or MathFunction.Tan && args[0] is CalcAngle)
        {
            var degrees = values[0] % 360.0;
            if (degrees % 90 == 0)
            {
                // At an exact quarter turn, avoid losing the zero (or the
                // sign of a tangent asymptote) in the conversion to radians.
                var quarter = degrees is 90 or -270 ? 1 : -1;
                return new CalcNumber(op switch
                {
                    MathFunction.Cos => Math.Abs(degrees) == 180 ? -1 : degrees == 0 ? 1 : 0,
                    _ when degrees % 180 == 0 => Math.CopySign(0, degrees),
                    MathFunction.Sin => quarter,
                    _ => quarter * double.PositiveInfinity,
                });
            }
            values[0] = degrees * (Math.PI / 180.0);
        }

#if STARLING_BLOOD_ENGINE
        var value = Starling.Codecs.BloodNative.CssMath((int)op, values) ?? EvaluateMath(op, values);
#else
        var value = EvaluateMath(op, values);
#endif
        if (op is MathFunction.Asin or MathFunction.Acos or MathFunction.Atan or MathFunction.Atan2)
        {
            return new CalcAngle(value * (180.0 / Math.PI), CssAngleUnit.Degrees);
        }

        return op == MathFunction.Hypot ? CanonicalLiteral(value, args[0].Type) : new CalcNumber(value);
    }

    internal static CalcNode CanonicalLiteral(double value, NumericType type) => type switch
    {
        NumericType.Angle => new CalcAngle(value, CssAngleUnit.Degrees),
        NumericType.Time => new CalcTime(value, CssTimeUnit.Seconds),
        NumericType.Frequency => new CalcFrequency(value, CssFrequencyUnit.Hertz),
        NumericType.Resolution => new CalcResolution(value, CssResolutionUnit.Dppx),
        NumericType.Length or NumericType.LengthPercentage => new CalcLength(value, CssLengthUnit.Px),
        NumericType.Percentage => new CalcPercentage(value),
        _ => new CalcNumber(value),
    };

    private static double EvaluateMath(MathFunction op, ReadOnlySpan<double> values)
    {
        var x = values[0];
        // IEEE pow(NaN, 0) and hypot(infinity, NaN) make exceptions
        // to NaN propagation. CSS Values §10.9.2 does not.
        if (values.Contains(double.NaN))
        {
            return double.NaN;
        }
        if (op is MathFunction.Progress or MathFunction.UnclampedProgress)
        {
            var start = values[1];
            var end = values[2];
            if (start == end)
            {
                return op == MathFunction.Progress || x == start ? 0
                    : x < start ? double.NegativeInfinity : double.PositiveInfinity;
            }
            var result = (x - start) / (end - start);
            return op == MathFunction.UnclampedProgress ? result : Math.Max(0, Math.Min(1, result));
        }
        if (op == MathFunction.Hypot)
        {
            var length = Math.Abs(x);
            for (var i = 1; i < values.Length; i++)
            {
                length = double.Hypot(length, values[i]);
            }
            return length;
        }

        return op switch
        {
            MathFunction.Sin => Math.Sin(x),
            MathFunction.Cos => Math.Cos(x),
            MathFunction.Tan => Math.Tan(x),
            MathFunction.Asin => Math.Asin(x),
            MathFunction.Acos => Math.Acos(x),
            MathFunction.Atan => Math.Atan(x),
            MathFunction.Atan2 => Math.Atan2(x, values[1]),
            MathFunction.Sqrt => Math.Sqrt(x),
            MathFunction.Exp => Math.Exp(x),
            MathFunction.Log when values.Length == 2 && values[1] is <= 0 or 1 => double.NaN,
            MathFunction.Log when x == 1 => 0,
            MathFunction.Log => values.Length == 1 ? Math.Log(x) : Math.Log(x) / Math.Log(values[1]),
            MathFunction.Pow when Math.Abs(x) == 1 && double.IsInfinity(values[1]) => double.NaN,
            MathFunction.Pow => Math.Pow(x, values[1]),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }

    internal static double Round(double value, double interval, ReadOnlySpan<char> strategy)
    {
        if (interval == 0 || double.IsNaN(value) || double.IsNaN(interval))
        {
            return double.NaN;
        }
        if (double.IsInfinity(value))
        {
            return double.IsInfinity(interval) ? double.NaN : value;
        }
        if (double.IsInfinity(interval))
        {
            return strategy switch
            {
                "up" when value > 0 => double.PositiveInfinity,
                "down" when value < 0 => double.NegativeInfinity,
                _ => Math.CopySign(0, value),
            };
        }

#if STARLING_BLOOD_ENGINE
        var operation = strategy switch { "up" => 17, "down" => 18, "to-zero" => 19, _ => 16 };
        if (Starling.Codecs.BloodNative.CssMath(operation, [value, interval]) is { } native)
        {
            return native;
        }
#endif
        var step = Math.Abs(interval);
        var q = value / step;
        var rounded = strategy switch
        {
            "up" => Math.Ceiling(q),
            "down" => Math.Floor(q),
            "to-zero" => Math.Truncate(q),
            // CSS Values §10.3 breaks ties towards positive infinity.
            _ => q - Math.Floor(q) < 0.5 ? Math.Floor(q) : Math.Ceiling(q),
        };
        return rounded == 0 ? Math.CopySign(0, value) : rounded * step;
    }

    internal static double Remainder(double value, double interval, bool mod)
    {
        if (interval == 0 || double.IsInfinity(value) || double.IsNaN(value) || double.IsNaN(interval))
        {
            return double.NaN;
        }
        if (double.IsInfinity(interval))
        {
            return mod && double.IsNegative(value) != double.IsNegative(interval) ? double.NaN : value;
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssMath(mod ? 14 : 15, [value, interval]) is { } native)
        {
            return native;
        }
#endif
        var remainder = value % interval;
        if (!mod)
        {
            return remainder;
        }
        if (remainder == 0)
        {
            return Math.CopySign(0, interval);
        }
        return double.IsNegative(remainder) == double.IsNegative(interval) ? remainder : remainder + interval;
    }
}
