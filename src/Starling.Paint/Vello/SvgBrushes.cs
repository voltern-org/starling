// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal enum GradientRepetitionMode
{
    None = 0,
    Repeat,
    Reflect,
}

internal readonly record struct ColorStop(float Offset, Color Color);

internal abstract class GradientBrush(GradientRepetitionMode repetition, ColorStop[] stops) : Brush
{
    protected abstract float Position(Vector2 point);

    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            if (coverage[i] == 0)
            {
                continue;
            }

            var t = Position(new Vector2(x + i + 0.5f, y + 0.5f));
            t = repetition switch
            {
                GradientRepetitionMode.Repeat => t - MathF.Floor(t),
                GradientRepetitionMode.Reflect => 1 - MathF.Abs((MathF.Abs(t) % 2) - 1),
                _ => Math.Clamp(t, 0, 1),
            };
            PixelBlend.Over(ref destination[i], Sample(t), opacity * (coverage[i] / 255f));
        }
    }

    private Rgba32 Sample(float t)
    {
        // SVG 1.1 §13.2.4: at equal offsets the last stop wins.
        var low = 0;
        var high = stops.Length;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (stops[mid].Offset <= t)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low == 0)
        {
            return stops[0].Color.Pixel;
        }

        if (low == stops.Length)
        {
            return stops[^1].Color.Pixel;
        }

        var left = stops[low - 1];
        var right = stops[low];
        var amount = (t - left.Offset) / (right.Offset - left.Offset);
        // SVG interpolates color and opacity independently, without premultiplication.
        return Rgba32.FromScaledVector4(Vector4.Lerp(
            left.Color.Pixel.ToScaledVector4(), right.Color.Pixel.ToScaledVector4(), amount));
    }
}

internal sealed class LinearGradientBrush(Vector2 start, Vector2 end, GradientRepetitionMode repetition, ColorStop[] stops)
    : GradientBrush(repetition, stops)
{
    private readonly Vector2 _projection = (end - start) / Vector2.DistanceSquared(start, end);

    protected override float Position(Vector2 point) => Vector2.Dot(point - start, _projection);
}

internal sealed class RadialGradientBrush(Vector2 center, float radius, GradientRepetitionMode repetition, ColorStop[] stops)
    : GradientBrush(repetition, stops)
{
    protected override float Position(Vector2 point) => Vector2.Distance(point, center) / radius;
}

internal sealed class PatternBrush(RasterSurface tile) : Brush
{
    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
    {
        var row = tile.Row(y % tile.Height);
        var column = x % row.Length;
        for (var i = 0; i < destination.Length; i++)
        {
            PixelBlend.Over(ref destination[i], row[column], opacity * (coverage[i] / 255f));
            if (++column == row.Length)
            {
                column = 0;
            }
        }
    }
}
