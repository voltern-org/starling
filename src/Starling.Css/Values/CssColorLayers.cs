// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

internal sealed record CssColorLayers(string Mode, CssColorLayers.Layer[] Layers) : CssColorExpression
{
    internal readonly record struct Layer(CssValue Color, CssComponentValue ColorToken);

    internal override CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null)
    {
        Layer[]? changed = null;
        bool resolved = true;
        for (int i = 0; i < Layers.Length; i++)
        {
            ref readonly var layer = ref Layers[i];
            var value = ResolveColor(layer.Color, context, currentColor);
            resolved &= value is CssColor;
            if (!ReferenceEquals(value, layer.Color))
            {
                changed ??= (Layer[])Layers.Clone();
                changed[i] = layer with { Color = value };
            }
        }
        if (!resolved)
        {
            return changed is null ? this : this with { Layers = changed };
        }

        var layers = changed ?? Layers;
        Span<double> inputs = layers.Length <= 16 ? stackalloc double[layers.Length * 4] : new double[checked(layers.Length * 4)];
        for (int i = 0; i < layers.Length; i++)
        {
            var color = (CssColor)layers[i].Color;
            var item = inputs[(4 * i)..];
            (item[0], item[1], item[2]) = SolidSrgb(color);
            double alpha = Alpha(color);
            item[3] = double.IsNaN(alpha) ? 0 : Math.Clamp(alpha, 0, 1);
        }
        return ColorLayerBlend.Compose(inputs, ColorLayerBlend.Parse(Mode) ?? ColorLayerMode.Normal);
    }
}
