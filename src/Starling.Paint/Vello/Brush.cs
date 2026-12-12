// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal abstract class Brush
{
    internal virtual Brush Transform(Matrix4x4 matrix) => this;
    internal abstract void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity);
}

internal static class Brushes
{
    public static Brush Solid(Color color) => new SolidBrush(color.Pixel);

    internal sealed class SolidBrush(Rgba32 color) : Brush
    {
        internal Rgba32 Color => color;

        internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
        {
            if (color.A == 255 && opacity == 1 && !coverage.ContainsAnyExcept((byte)255))
            {
                destination.Fill(color);
                return;
            }

            for (var i = 0; i < destination.Length; i++)
            {
                PixelBlend.Over(ref destination[i], color, coverage[i] * (opacity / 255f));
            }
        }
    }
}

internal sealed record Pen(Brush Brush, float Width, float[] Pattern, float Offset)
{
    public StrokeOptions StrokeOptions { get; init; } = new();

    public VectorPath GeneratePath(VectorPath path) => path.GenerateOutline(Width, Pattern, Offset, StrokeOptions);
}

internal static class Pens
{
    public static Pen Solid(Color color, float width) => new(Brushes.Solid(color), width, [], 0);
    public static Pen Dot(Color color, float width) => new(Brushes.Solid(color), width, [1, 1], 0);
    public static Pen Dash(Color color, float width) => new(Brushes.Solid(color), width, [3, 1], 0);
}
