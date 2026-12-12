// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal sealed class TextGradientBrush(GlyphOp op, Matrix3x2 toPaint, Vector2 start, Vector2 end,
    Vector2 radii, GradientRepetitionMode repetition, ColorStop[] stops) : GradientBrush(repetition, stops)
{
    internal static Brush Create(GlyphOp op, ReadOnlySpan<double> paint, Matrix3x2 toDevice, Brush foreground)
    {
        if (op == GlyphOp.Solid)
        {
            if (paint[0] < 0 && paint[3] == 1)
            {
                return foreground;
            }

            return Brushes.Solid(ReadColor(paint, foreground));
        }

        var start = new Vector2((float)paint[0], (float)paint[1]);
        var end = new Vector2((float)paint[2], (float)paint[3]);
        var radii = op == GlyphOp.Radial ? new Vector2((float)paint[4], (float)paint[5]) : default;
        paint = paint[(op == GlyphOp.Radial ? 6 : 4)..];
        var repetition = (GradientRepetitionMode)paint[0];
        paint = paint[1..];
        if (paint.IsEmpty || !Matrix3x2.Invert(toDevice, out var inverse))
        {
            return Brushes.Solid(Color.Transparent);
        }

        var stops = new ColorStop[paint.Length / 5];
        for (var i = 0; i < stops.Length; i++)
        {
            stops[i] = new ColorStop((float)paint[0], ReadColor(paint[1..], foreground));
            paint = paint[5..];
        }

        return new TextGradientBrush(op, inverse, start, end, radii, repetition, stops);
    }

    private static Color ReadColor(ReadOnlySpan<double> rgba, Brush foreground)
    {
        if (rgba[0] < 0)
        {
            Span<Rgba32> pixel = stackalloc Rgba32[1];
            pixel.Clear();
            foreground.Apply(pixel, [255], 0, 0, (float)rgba[3]);
            return new Color(pixel[0]);
        }

        var alpha = (byte)Math.Round(Math.Clamp(rgba[3], 0, 255));
        return new Color(new Rgba32((byte)rgba[0], (byte)rgba[1], (byte)rgba[2], alpha));
    }

    protected override float Position(Vector2 point)
    {
        var delta = Vector2.Transform(point, toPaint) - start;
        if (op == GlyphOp.Sweep)
        {
            // Skrifa has converted the sector to clockwise degrees, but design y still points up.
            var degrees = MathF.Atan2(-delta.Y, delta.X) * (180 / MathF.PI);
            return ((degrees < 0 ? degrees + 360 : degrees) - end.X) / (end.Y - end.X);
        }

        var axis = end - start;
        if (op == GlyphOp.Linear)
        {
            return Vector2.Dot(delta, axis) / axis.LengthSquared();
        }

        // Solve |point - center(t)| = radius(t) for the last nonnegative-radius circle.
        var dr = radii.Y - radii.X;
        var a = axis.LengthSquared() - (dr * dr);
        var b = Vector2.Dot(delta, axis) + (radii.X * dr);
        var c = delta.LengthSquared() - (radii.X * radii.X);
        if (a == 0)
        {
            return c / (2 * b);
        }

        var root = MathF.Sqrt((b * b) - (a * c));
        var first = (b - root) / a;
        var last = (b + root) / a;
        var high = MathF.Max(first, last);
        return radii.X + (dr * high) >= 0 ? high : MathF.Min(first, last);
    }
}
