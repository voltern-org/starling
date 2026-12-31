// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class ColorParser
{
    // A literal none uses NaN internally. A calculation producing NaN
    // instead resolves to zero (CSS Values 4 §10.9.2).
    internal readonly record struct Channel(double Value, NumericType Type = NumericType.Number, CalcNode? Calculation = null)
    {
        internal bool IsNone => Calculation is null && double.IsNaN(Value);
        internal bool NeedsContext => Calculation is not (null or CalcNumber or CalcPercentage or CalcAngle);

        internal double Resolve(CssResolutionContext? context)
        {
            if (Calculation is null)
            {
                return Value;
            }
            if (!NeedsContext)
            {
                return NotNaN(CalcEvaluator.GetAbsoluteValue(Calculation));
            }
            return context is null ? double.NaN
                : NotNaN(CalcEvaluator.GetAbsoluteValue(CssCalcResolver.ResolveNode(Calculation,
                    Type == NumericType.Percentage ? context.WithNumericPercentages() : context)));
        }
    }

    // Parse once for specified serialization and computed values. Keep
    // ordinary number and percentage channels out of the calc tree.
    internal readonly record struct AbsoluteColor(string Name, ColorSpace Space, Channel First, Channel Second, Channel Third, Channel Alpha)
    {
        internal bool NeedsContext => First.NeedsContext || Second.NeedsContext || Third.NeedsContext || Alpha.NeedsContext;
        internal bool HasCalculations => First.Calculation is not null || Second.Calculation is not null
            || Third.Calculation is not null || Alpha.Calculation is not null;

        internal void Normalize(Span<double> values, CssResolutionContext? context)
        {
            // Color percentages have channel-specific bases, independent
            // of the lengths in the containing property.
            if (context is { HasPercentageBasis: true })
            {
                context = context with { PercentageBasisPx = double.NaN };
            }
            values[0] = First.Resolve(context);
            values[1] = Second.Resolve(context);
            values[2] = Third.Resolve(context);
            values[3] = Alpha.Resolve(context);
            int percentages = (First.Type == NumericType.Percentage ? 1 : 0)
                | (Second.Type == NumericType.Percentage ? 2 : 0)
                | (Third.Type == NumericType.Percentage ? 4 : 0)
                | (Alpha.Type == NumericType.Percentage ? 8 : 0);
            NormalizeChannels(values, Name, percentages, absolute: true);
        }

        internal CssColor Compute(CssResolutionContext? context = null)
        {
            Span<double> channels = stackalloc double[5];
            Normalize(channels, context);
            var a = channels[0];
            var b = channels[1];
            var c = channels[2];
            var alpha = channels[3];
            if (Name == "rgb")
            {
                return CssColor.FromSrgb(a, b, c, alpha);
            }
            if (Space is not (ColorSpace.Hsl or ColorSpace.Hwb))
            {
                return CssColor.FromComponents(Space, a, b, c, alpha);
            }

            var (red, green, blue) = Space == ColorSpace.Hsl
                ? ColorConversion.ExtendedHslToSrgb(NotNaN(a), NotNaN(b), NotNaN(c))
                : ColorConversion.HwbToSrgb(NotNaN(a), NotNaN(b), NotNaN(c));
            // Above 100% saturation or outside the usual lightness range,
            // convert first and map the result to the display gamut.
            if (red is < 0 or > 1 || green is < 0 or > 1 || blue is < 0 or > 1)
            {
                return CssColor.FromComponents(Space, a, b, c, alpha);
            }
            return CssColor.FromSrgb(red, green, blue, alpha) with { Space = Space, C1 = a, C2 = b, C3 = c };
        }
    }

    internal static bool TryReadAbsolute(string name, IReadOnlyList<CssComponentValue> raw, out AbsoluteColor result)
    {
        result = default;
        var input = new ComponentValues(raw);
        int position = 0;
        name = name switch { "rgba" => "rgb", "hsla" => "hsl", _ => name };
        if (name == "alpha" || !TryColorSpace(name, input, ref position, out var space, out var channels)
            || !TryChannel(Read(input, ref position), channels[0] == 'h', out var first))
        {
            return false;
        }

        // CSS Color 4 §§4.1.1 and 4.1.2. Commas only belong to legacy RGB
        // and HSL. Those forms require the same units on all RGB components
        // or percentages for HSL saturation and lightness, and disallow none.
        var next = Read(input, ref position);
        bool legacy = next is CssTokenValue { Token.Type: CssTokenType.Comma };
        if (legacy && name is not ("rgb" or "hsl")
            || !TryChannel(legacy ? Read(input, ref position) : next, hue: false, out var second)
            || legacy && Read(input, ref position) is not CssTokenValue { Token.Type: CssTokenType.Comma }
            || !TryChannel(Read(input, ref position), channels[2] == 'h', out var third)
            || legacy && (first.IsNone || second.IsNone || third.IsNone || second.Type != third.Type
                || second.Type != (name == "rgb" ? first.Type : NumericType.Percentage)))
        {
            return false;
        }

        var alpha = new Channel(1);
        if (Read(input, ref position) is { } separator
            && (legacy && separator is not CssTokenValue { Token.Type: CssTokenType.Comma }
                || !legacy && separator is not CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '/' } }
                || !TryChannel(Read(input, ref position), hue: false, out alpha)
                || legacy && alpha.IsNone || Read(input, ref position) is not null))
        {
            return false;
        }
        result = new AbsoluteColor(name, space, first, second, third, alpha);
        return true;
    }

    private static bool TryChannel(CssComponentValue? token, bool hue, out Channel channel)
    {
        channel = default;
        if (IsKeyword(token, "none"))
        {
            channel = new(double.NaN);
            return true;
        }
        switch (token)
        {
            case CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } }:
                channel = new(number);
                return true;
            case CssTokenValue { Token: { Type: CssTokenType.Percentage, Number: var percent } } when !hue:
                channel = new(percent, NumericType.Percentage);
                return true;
            case CssTokenValue { Token: { Type: CssTokenType.Dimension, Number: var value, Unit: var unit } }
                when hue && Angle(value, unit) is { } angle:
                channel = new(angle.InDegrees(), NumericType.Angle);
                return true;
            case CssFunction function when CssValueParser.IsMathFunction(function.Name.ToLowerInvariant()):
                try
                {
                    var node = CalcEvaluator.ParseFunctionNode(function.Name, function.Values);
                    if (!ValidChannelCalculation(node, hue))
                    {
                        return false;
                    }
                    channel = new(0, node.Type, node);
                    return true;
                }
                catch (FormatException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool ValidChannelCalculation(CalcNode node, bool hue)
        => (node.Type == NumericType.Number || node.Type == (hue ? NumericType.Angle : NumericType.Percentage))
            && !RequiresLengthBasis(node);

    // Color channels have no percentage basis in pixels. An inner
    // length-percentage is invalid even when sign() masks its type.
    private static bool RequiresLengthBasis(CalcNode node)
    {
        if (node.Type == NumericType.LengthPercentage)
        {
            return true;
        }
        switch (node)
        {
            case CalcBinary binary:
                return RequiresLengthBasis(binary.Left) || RequiresLengthBasis(binary.Right);
            case CalcNegate negate:
                return RequiresLengthBasis(negate.Operand);
            case CalcFunction function:
                for (int i = 0; i < function.Arguments.Count; i++)
                {
                    if (RequiresLengthBasis(function.Arguments[i]))
                    {
                        return true;
                    }
                }
                break;
        }
        return false;
    }

    private static CalcAngle? Angle(double value, string unit)
        => unit.ToLowerInvariant() switch
        {
            "deg" => new CalcAngle(value, CssAngleUnit.Degrees),
            "grad" => new CalcAngle(value, CssAngleUnit.Gradians),
            "rad" => new CalcAngle(value, CssAngleUnit.Radians),
            "turn" => new CalcAngle(value, CssAngleUnit.Turns),
            _ => null,
        };

    private static double NotNaN(double value) => double.IsNaN(value) ? 0 : value;
}

// Only style-dependent calculations need to survive parsing.
internal sealed record CssCalculatedColor(ColorParser.AbsoluteColor Color) : CssColorExpression
{
    internal override CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null)
        => context is null ? this : Color.Compute(context);
}
