// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.Fonts.Rendering;
using GlyphPaint = SixLabors.Fonts.Rendering.Paint;

namespace Starling.Paint.Vello;

internal sealed class TextGradientBrush(
    GlyphPaint paint, Matrix3x2 toPaint, GradientRepetitionMode repetition, ColorStop[] stops)
    : GradientBrush(repetition, stops)
{
    internal static Brush Create(GlyphPaint paint, PointF origin, Matrix4x4 transform)
    {
        if (paint is SolidPaint solid)
        {
            return Brushes.Solid(ToColor(solid.Color, paint.Opacity));
        }

        var (spread, colors) = paint switch
        {
            LinearGradientPaint linear => (linear.Spread, linear.Stops),
            RadialGradientPaint radial => (radial.Spread, radial.Stops),
            SweepGradientPaint sweep => (sweep.Spread, sweep.Stops),
            _ => throw new ArgumentOutOfRangeException(nameof(paint)),
        };
        var repetition = spread switch
        {
            SpreadMethod.Repeat => GradientRepetitionMode.Repeat,
            SpreadMethod.Reflect => GradientRepetitionMode.Reflect,
            _ => GradientRepetitionMode.None,
        };

        // Fonts places color stops in the layer's own space. Brushes sample device pixels.
        var toDevice = paint.Transform * Matrix3x2.CreateTranslation(origin.X, origin.Y)
            * new Matrix3x2(transform.M11, transform.M12, transform.M21, transform.M22, transform.M41, transform.M42);
        if (colors.Length == 0 || !Matrix3x2.Invert(toDevice, out var inverse))
        {
            return Brushes.Solid(Color.Transparent);
        }

        var stops = new ColorStop[colors.Length];
        for (var i = 0; i < colors.Length; i++)
        {
            stops[i] = new ColorStop(colors[i].Offset, ToColor(colors[i].Color, paint.Opacity));
        }

        return new TextGradientBrush(paint, inverse, repetition, stops);
    }

    private static Color ToColor(GlyphColor color, float opacity) =>
        new(new Rgba32(color.R, color.G, color.B, (byte)MathF.Round(color.A * Math.Clamp(opacity, 0, 1))));

    protected override float Position(Vector2 point)
    {
        var p = Vector2.Transform(point, toPaint);
        switch (paint)
        {
            case LinearGradientPaint linear:
                var axis = linear.P1 - linear.P0;
                if (linear.P2 is { } rotation && rotation != linear.P0)
                {
                    var across = Vector2.Normalize(rotation - linear.P0);
                    axis -= Vector2.Dot(axis, across) * across;
                }

                return Vector2.Dot(p - linear.P0, axis) / axis.LengthSquared();
            case SweepGradientPaint sweep:
                var delta = p - sweep.Center;
                var degrees = MathF.Atan2(delta.Y, delta.X) * (180 / MathF.PI);
                return (degrees < 0 ? degrees + 360 - sweep.StartAngle : degrees - sweep.StartAngle)
                    / (sweep.EndAngle - sweep.StartAngle);
            case RadialGradientPaint radial:
                return RadialPosition(radial, p);
            default:
                throw new InvalidOperationException();
        }
    }

    private static float RadialPosition(RadialGradientPaint radial, Vector2 point)
    {
        // Solve |point - center(t)| = radius(t) for the last nonnegative-radius circle.
        var delta = point - radial.Center0;
        var axis = radial.Center1 - radial.Center0;
        var radius = radial.Radius0;
        var dr = radial.Radius1 - radius;
        var a = axis.LengthSquared() - (dr * dr);
        var b = Vector2.Dot(delta, axis) + (radius * dr);
        var c = delta.LengthSquared() - (radius * radius);
        if (a == 0)
        {
            return c / (2 * b);
        }

        var root = MathF.Sqrt((b * b) - (a * c));
        var first = (b - root) / a;
        var last = (b + root) / a;
        var high = MathF.Max(first, last);
        return radius + (dr * high) >= 0 ? high : MathF.Min(first, last);
    }
}
