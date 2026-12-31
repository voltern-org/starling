// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD_ENGINE
using System.Buffers;
#endif
using SixLabors.ImageSharp;
using Starling.Layout.Inline;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class ImageSharpBackend
{
    // CSS Text Decoration 4 §2.10.4. A crossing interrupts the line
    // only over the contour at that height, not the full glyph advance.
    private static void DrawLineAroundInk(PathTarget canvas, DrawTextDecoration decoration,
        float left, float right, float center, float thickness, Color color, float scale)
    {
        var style = decoration.Style;
        if (decoration.Ink is not { Shaped: ImageSharpShapedRun run } text)
        {
            DrawDecorationLine(canvas, left, right, center, thickness, color, style);
            return;
        }

        var half = thickness / 2;
        var top = center - half - text.BaselineY;
        var bottom = center + half - text.BaselineY;
        if (style == TextDecorationStyleKind.Double)
        {
            bottom += thickness + Math.Max(1, thickness);
        }
        else if (style == TextDecorationStyleKind.Wavy)
        {
            top -= Math.Max(1, thickness);
            bottom += Math.Max(1, thickness);
        }

        var clearance = Math.Min(thickness, Math.Max(1, text.FontSize * 0.1));
        List<(float Start, float End)>? gaps = null;
        var glyphs = TextGeometrySource.GetDecorationGlyphs(text);
        for (var i = 0; i < glyphs.Length; i++)
        {
            ref readonly var glyph = ref glyphs[i];
            if (glyph.Y + glyph.Bounds.Bottom <= top || glyph.Y + glyph.Bounds.Y >= bottom)
            {
                continue;
            }
            if (!decoration.SkipIdeographicInk && glyphs.Length == run.PaintGlyphs.Length
                && LineBreakRules.IsIdeographic((int)run.Glyphs[run.PaintGlyphs[i].GlyphIndex].GlyphId))
            {
                continue;
            }

            var origin = text.X + glyph.X;
            foreach (var contour in glyph.Outline.Contours)
            {
                var (low, high) = ProjectInk(contour, top - glyph.Y, bottom - glyph.Y);
                if (low <= high)
                {
                    var start = (float)(Math.Floor((origin + low - clearance) * scale) / scale);
                    var end = (float)(Math.Ceiling((origin + high + clearance) * scale) / scale);
                    if (start < right && end > left)
                    {
                        (gaps ??= []).Add((start, end));
                    }
                }
            }
        }

        if (gaps is not null)
        {
            gaps.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            foreach (var (start, end) in gaps)
            {
                if (start > left)
                {
                    DrawDecorationLine(canvas, left, start, center, thickness, color, style);
                }
                left = Math.Max(left, end);
            }
        }

        if (left < right)
        {
            DrawDecorationLine(canvas, left, right, center, thickness, color, style);
        }
    }

    private static (double Left, double Right) ProjectInk(IReadOnlyList<(double X, double Y)> points, double top, double bottom)
    {
#if STARLING_BLOOD_ENGINE
        var length = 2 + points.Count * 2;
        double[]? buffer = null;
        Span<double> values = length <= 130 ? stackalloc double[length] : (buffer = ArrayPool<double>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            values[0] = top;
            values[1] = bottom;
            for (var i = 0; i < points.Count; i++)
            {
                (values[2 + 2 * i], values[3 + 2 * i]) = points[i];
            }
            if (Starling.Codecs.BloodNative.TryCssDecorationMetrics(values, 3))
            {
                return (values[0], values[1]);
            }
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<double>.Shared.Return(buffer);
            }
        }
#endif
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        var previous = points[^1];
        for (var i = 0; i < points.Count; i++)
        {
            var next = points[i];
            if (Math.Max(previous.Y, next.Y) >= top && Math.Min(previous.Y, next.Y) <= bottom)
            {
                var a = previous.X;
                var b = next.X;
                if (previous.Y != next.Y)
                {
                    var slope = (b - a) / (next.Y - previous.Y);
                    a += (Math.Clamp(previous.Y, top, bottom) - previous.Y) * slope;
                    b += (Math.Clamp(next.Y, top, bottom) - next.Y) * slope;
                }
                min = Math.Min(min, Math.Min(a, b));
                max = Math.Max(max, Math.Max(a, b));
            }
            previous = next;
        }
        return (min, max);
    }
}
