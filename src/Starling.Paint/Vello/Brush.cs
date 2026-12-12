// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;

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
            if (!coverage.IsEmpty && !coverage.ContainsAnyExcept(coverage[0]))
            {
                if (coverage[0] == 255 && color.A == 255 && opacity == 1)
                {
                    destination.Fill(color);
                    return;
                }

                // A straight antialiased edge over a flat background needs one blend per row.
                var pixels = MemoryMarshal.Cast<Rgba32, uint>(destination);
                if (!pixels.ContainsAnyExcept(pixels[0]))
                {
                    var pixel = destination[0];
                    PixelBlend.Over(ref pixel, color, coverage[0] * (opacity / 255f));
                    destination.Fill(pixel);
                    return;
                }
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
