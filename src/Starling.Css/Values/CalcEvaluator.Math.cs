// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

public static partial class CalcEvaluator
{
    // Keep in sync with css_math.blood. Both paths use radians at the
    // numeric boundary and canonical CSS units for their input dimensions.
    private enum MathFunction { Sin = 1, Cos, Tan, Asin, Acos, Atan, Atan2, Sqrt, Exp, Log, Pow, Hypot }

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
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static CalcNode MathFunc(string name, CalcNode[] args)
    {
        var op = Operation(name);
        bool validArity = op switch
        {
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
            var next = args[i].Type;
            if (input != next)
            {
                input = IsLengthPercentage(input) && IsLengthPercentage(next)
                    ? NumericType.LengthPercentage : NumericType.Unknown;
            }
        }

        // atan2() and hypot() accept dimensions, provided they can be
        // expressed in a common unit. Percentages can defer that decision.
        var resultType = op switch
        {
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

        return op == MathFunction.Hypot ? args[0] switch
        {
            CalcAngle => new CalcAngle(value, CssAngleUnit.Degrees),
            CalcTime => new CalcTime(value, CssTimeUnit.Seconds),
            CalcFrequency => new CalcFrequency(value, CssFrequencyUnit.Hertz),
            CalcResolution => new CalcResolution(value, CssResolutionUnit.Dppx),
            CalcLength => new CalcLength(value, CssLengthUnit.Px),
            CalcPercentage => new CalcPercentage(value),
            _ => new CalcNumber(value),
        } : new CalcNumber(value);
    }

    private static double EvaluateMath(MathFunction op, ReadOnlySpan<double> values)
    {
        var x = values[0];
        if (op == MathFunction.Hypot)
        {
            // CSS propagates NaN even when hypot() also contains infinity.
            if (values.Contains(double.NaN))
            {
                return double.NaN;
            }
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
            MathFunction.Log => values.Length == 1 ? Math.Log(x) : Math.Log(x) / Math.Log(values[1]),
            MathFunction.Pow => Math.Pow(x, values[1]),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }
}
