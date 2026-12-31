// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

/// <summary>A color-mix() that still needs a style-dependent color or weight.</summary>
internal sealed record CssColorMix(ColorSpace Space, HueInterpolationMethod Hue, CssColorMix.Item[] Items) : CssValue
{
    internal readonly record struct Item(CssValue Color, CssValue? Weight, CssComponentValue ColorToken, CssComponentValue? WeightToken);

    // Preserve an unresolved currentcolor through inheritance. Choosing a
    // color scheme and computing percentages happen before that substitution.
    internal CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null)
    {
        if (context is { HasPercentageBasis: true })
        {
            context = context with { PercentageBasisPx = double.NaN };
        }

        Item[]? changed = null;
        bool resolved = true;
        for (int i = 0; i < Items.Length; i++)
        {
            ref readonly var item = ref Items[i];
            var color = item.Color;
            if (color is CssFunctionValue && context is not null)
            {
                color = CssCalcResolver.Resolve(color, context);
            }
            color = color switch
            {
                CssKeyword { Name: "currentcolor" } when currentColor is not null => currentColor,
                CssKeyword keyword when SystemColors.TryGet(keyword.Name, out var system) => system,
                CssColorMix nested => nested.Compute(context, currentColor),
                _ => color,
            };
            var weight = item.Weight is CssCalc calc && context is not null ? CssCalcResolver.Resolve(calc, context) : item.Weight;
            if (color is not CssColor || weight is CssCalc)
            {
                resolved = false;
            }
            if (!ReferenceEquals(color, item.Color) || !ReferenceEquals(weight, item.Weight))
            {
                changed ??= (Item[])Items.Clone();
                changed[i] = item with { Color = color, Weight = weight };
            }
        }

        if (!resolved)
        {
            return changed is null ? this : this with { Items = changed };
        }

        var colors = changed ?? Items;
        Span<double> inputs = colors.Length <= 16 ? stackalloc double[colors.Length * 5] : new double[checked(colors.Length * 5)];
        for (int i = 0; i < colors.Length; i++)
        {
            var color = (CssColor)colors[i].Color;
            var item = inputs[(5 * i)..];
            (item[0], item[1], item[2]) = ColorParser.InterpolationComponents(Space, color);
            item[3] = color.AlphaF == 1 && color.A != 255 ? color.A / 255d : Math.Clamp(color.AlphaF, 0, 1);
            item[4] = colors[i].Weight is CssPercentage weight
                ? double.IsNaN(weight.Value) ? 0 : Math.Clamp(weight.Value / 100, 0, 1)
                : double.NaN;
        }

        Interpolate(inputs, Space, Hue);
        var result = CssColor.FromComponents(Space, inputs[0], inputs[1], inputs[2], inputs[3]);
        return Space is ColorSpace.Hsl or ColorSpace.Hwb ? result with { IsColorFunction = true } : result;
    }

    // CSS Color 5 §3.3. Weight normalization cancels in the pairwise ratio.
    // Any unassigned percentage attenuates the final alpha exactly once.
    internal static void Interpolate(Span<double> items, ColorSpace space, HueInterpolationMethod hue)
    {
        int hueChannel = space switch
        {
            ColorSpace.Hsl or ColorSpace.Hwb => 0,
            ColorSpace.Lch or ColorSpace.Oklch => 2,
            _ => -1,
        };
#if STARLING_BLOOD_ENGINE
        int operation = hueChannel < 0 ? 0 : (hueChannel == 0 ? 1 : 5) + (int)hue;
        if (Starling.Codecs.BloodNative.TryColorMix(items, operation))
        {
            return;
        }
#endif

        double total = 0;
        int omitted = 0;
        for (int i = 4; i < items.Length; i += 5)
        {
            if (double.IsNaN(items[i]))
            {
                omitted++;
            }
            else
            {
                total += items[i];
            }
        }
        double implied = omitted == 0 ? 0 : Math.Max(0, 1 - total) / omitted;
        double weight = double.IsNaN(items[4]) ? implied : items[4];
        for (int i = 5; i < items.Length; i += 5)
        {
            double next = double.IsNaN(items[i + 4]) ? implied : items[i + 4];
            double sum = weight + next;
            double t = sum == 0 ? 0.5 : next / sum;
            double inverse = sum == 0 ? 0.5 : weight / sum;
            weight = sum;

            var (a, b) = CarryForward(items[3], items[i + 3]);
            bool missingAlpha = double.IsNaN(a);
            double left = missingAlpha ? inverse : inverse * a;
            double right = missingAlpha ? t : t * b;
            double alpha = left + right;
            for (int channel = 0; channel < 3; channel++)
            {
                var (x, y) = CarryForward(items[channel], items[i + channel]);
                items[channel] = double.IsNaN(x) ? double.NaN
                    : channel == hueChannel ? InterpolateHue(x, y, t, hue)
                    : alpha == 0 ? 0 : (x * left + y * right) / alpha;
            }
            items[3] = missingAlpha ? double.NaN : alpha;
        }
        if (omitted == 0 && total < 1)
        {
            items[3] *= total;
        }
    }

    private static (double Left, double Right) CarryForward(double left, double right)
        => (double.IsNaN(left) ? right : left, double.IsNaN(right) ? left : right);

    private static double InterpolateHue(double start, double end, double t, HueInterpolationMethod method)
    {
        static double Normalize(double h) => h - 360 * Math.Floor(h / 360);
        start = Normalize(start);
        double delta = Normalize(end) - start;
        delta = method switch
        {
            HueInterpolationMethod.Shorter when delta > 180 => delta - 360,
            HueInterpolationMethod.Shorter when delta < -180 => delta + 360,
            HueInterpolationMethod.Longer when delta is > 0 and < 180 => delta - 360,
            HueInterpolationMethod.Longer when delta is > -180 and <= 0 => delta + 360,
            HueInterpolationMethod.Increasing when delta < 0 => delta + 360,
            HueInterpolationMethod.Decreasing when delta > 0 => delta - 360,
            _ => delta,
        };
        return Normalize(start + t * delta);
    }
}
