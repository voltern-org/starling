// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Inline;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    // Rotate the annotation center while keeping marks upright.
    // Explicit sideways text draws marks in its own coordinates.
    private static void EmitEmphasis(InlineLayout.EmphasisMark mark, TextFragment source, double x, double y,
        Matrix2D orientation, CssColor color, CssTextShadow shadow, DisplayList list, Matrix2D current, Rect? cull, int turns)
    {
        var baseline = y + source.Y + source.Baseline + mark.BaselineShift;
        var row = baseline - mark.Ascent + mark.Size / 2;
        var width = mark.Shaped.Advance;
        foreach (var center in mark.Centers(source))
        {
            var (cx, cy) = orientation.Transform(x + source.X + center, row);
            var text = new DrawText
            {
                Text = mark.Text,
                X = cx - width / 2,
                BaselineY = Math.Floor(cy - mark.Size / 2 + .5) + mark.Ascent,
                FontSize = mark.Size,
                Color = color,
                Font = mark.Font,
                Shaped = mark.Shaped,
            };
            var bounds = new Rect(text.X, text.BaselineY - mark.Size, width, mark.Size * 1.3);
            var inset = EmitTextShadows(text, width, shadow, false, turns, null, list, current, cull);
            Emit(list, text, bounds, current, cull);
            if (inset)
            {
                EmitTextShadows(text, width, shadow, true, turns, null, list, current, cull);
            }
        }
    }

    private static bool EmitTextShadows(DrawText text, double width, CssTextShadow shadow, bool inset,
        int quarterTurns, IReadOnlyList<DrawTextDecoration>? decorations, DisplayList list, Matrix2D current, Rect? cull)
    {
        var hasInset = false;
        for (var i = shadow.Layers.Count - 1; i >= 0; i--)
        {
            var layer = shadow.Layers[i];
            if (layer.Inset != inset)
            {
                hasInset |= layer.Inset;
                continue;
            }
            var color = layer.ResolveColor(text.Color);
            if (color.A == 0)
            {
                continue;
            }

            // CSS offsets are physical. Convert to glyph coordinates.
            var (offsetX, offsetY) = quarterTurns switch
            {
                1 => (layer.OffsetY, -layer.OffsetX),
                -1 => (-layer.OffsetY, layer.OffsetX),
                _ => (layer.OffsetX, layer.OffsetY),
            };
            var item = new DrawTextShadow
            {
                Text = text.Text,
                X = text.X,
                BaselineY = text.BaselineY,
                FontSize = text.FontSize,
                Color = color,
                OffsetX = offsetX,
                OffsetY = offsetY,
                Blur = layer.Blur,
                Spread = layer.Spread,
                Inset = layer.Inset,
                Decorations = decorations ?? [],
                Font = text.Font,
                Shaped = text.Shaped,
            };
            Emit(list, item, item.InkBounds(width), current, cull);
        }
        return hasInset;
    }
}
