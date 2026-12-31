// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

internal sealed record CssRelativeColor(string Name, ColorSpace Space, CssValue Origin, CssComponentValue OriginToken,
    CssRelativeColor.Channel[] Channels, bool HasAlpha) : CssColorExpression
{
    internal readonly record struct Channel(CalcNode? Node, bool IsMath);

    internal override CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null)
    {
        var origin = ResolveColor(Origin, context, currentColor);
        if (context is { HasPercentageBasis: true })
        {
            context = context with { PercentageBasisPx = double.NaN };
        }

        // A dependent length uses the declaring element's context, even if
        // the color itself will inherit and resolve against a different color.
        Channel[]? updated = null;
        for (int i = 0; i < Channels.Length; i++)
        {
            if (Channels[i] is not { IsMath: true, Node: { } expression } || !HasRelativeUnits(expression))
            {
                continue;
            }
            if (context is null)
            {
                return this;
            }
            updated ??= (Channel[])Channels.Clone();
            updated[i] = new(CssCalcResolver.ResolveNode(expression, context), true);
        }
        if (origin is not CssColor source)
        {
            return updated is null && ReferenceEquals(Origin, origin) ? this
                : this with { Origin = origin, Channels = updated ?? Channels };
        }

        var space = Name == "alpha" ? source.Space : Space;
        var (a, b, c) = ColorParser.InterpolationComponents(space, source);
        double alpha = Alpha(source);
        Span<double> values = stackalloc double[5] { a, b, c, alpha, 0 };
        // A component keyword yields a number in the target function's
        // input range. In particular rgb() and color(srgb) have different bases.
        if (Name == "rgb")
        {
            a *= 255;
            b *= 255;
            c *= 255;
        }
        else if (Name is "hsl" or "hwb")
        {
            b *= 100;
            c *= 100;
        }

        var input = updated ?? Channels;
        ReadOnlySpan<double> keywords = stackalloc double[] { a, b, c, alpha };
        int percentages = 0;
        for (int i = Name == "alpha" ? 3 : 0; i < (HasAlpha ? 4 : 3); i++)
        {
            var node = input[i].Node;
            if (node is null)
            {
                values[i] = double.NaN;
                continue;
            }
            if (input[i].IsMath)
            {
                var basis = context ?? CssResolutionContext.Default;
                node = CssCalcResolver.ResolveNode(Bind(node, keywords),
                    node.Type == NumericType.Percentage ? basis.WithNumericPercentages() : basis);
            }
            if (node is CalcColorChannel symbol)
            {
                values[i] = keywords[symbol.Index];
                continue;
            }
            if (node is CalcPercentage)
            {
                percentages |= 1 << i;
            }
            var value = CalcEvaluator.GetAbsoluteValue(node);
            values[i] = double.IsNaN(value) ? 0 : value;
        }
        ColorParser.NormalizeChannels(values, Name, percentages, absolute: false);
        var result = CssColor.FromComponents(space, values[0], values[1], values[2], values[3]);
        return space is ColorSpace.Hsl or ColorSpace.Hwb ? result with { IsColorFunction = true } : result;
    }

    private static bool HasRelativeUnits(CalcNode node)
    {
        switch (node)
        {
            case CalcLength length:
                return !length.Unit.IsAbsolute();
            case CalcBinary binary:
                return HasRelativeUnits(binary.Left) || HasRelativeUnits(binary.Right);
            case CalcNegate negate:
                return HasRelativeUnits(negate.Operand);
            case CalcFunction function:
                for (int i = 0; i < function.Arguments.Count; i++)
                {
                    if (HasRelativeUnits(function.Arguments[i]))
                    {
                        return true;
                    }
                }
                break;
        }
        return false;
    }

    // Only math converts a missing channel to zero. A bare reference
    // preserves the missing component for the next color interpolation.
    private static CalcNode Bind(CalcNode node, ReadOnlySpan<double> keywords)
    {
        switch (node)
        {
            case CalcColorChannel channel:
                double value = keywords[channel.Index];
                return new CalcNumber(double.IsNaN(value) ? 0 : value);
            case CalcBinary binary:
                return binary with { Left = Bind(binary.Left, keywords), Right = Bind(binary.Right, keywords) };
            case CalcNegate negate:
                return negate with { Operand = Bind(negate.Operand, keywords) };
            case CalcFunction function:
                var args = new CalcNode[function.Arguments.Count];
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = Bind(function.Arguments[i], keywords);
                }
                return function with { Arguments = args };
            default:
                return node;
        }
    }
}
