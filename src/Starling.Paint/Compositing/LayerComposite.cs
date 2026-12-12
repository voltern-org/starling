// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using Starling.Paint.DisplayList;
using Starling.Paint.Vello;

namespace Starling.Paint.Compositing;

/// <summary>
/// Composites straight-alpha layers through <see cref="BlendMath"/>, so CSS
/// groups, SVG <c>mix-blend-mode</c> and <c>feBlend</c> share one blend.
/// </summary>
internal static class LayerComposite
{
    /// <summary>Blends <paramref name="source"/> pixels over the premultiplied
    /// <paramref name="backdrop"/> run at the same index, in place.</summary>
    public static void CompositeRow(BlendMode mode, ReadOnlySpan<Rgba32> source, Span<Vector4> backdrop)
    {
        var count = Math.Min(source.Length, backdrop.Length);
        if (count <= 0)
        {
            return;
        }

        var rented = ArrayPool<Vector4>.Shared.Rent(count);
        try
        {
            var row = rented.AsSpan(0, count);
            for (var x = 0; x < count; x++)
            {
                row[x] = Premultiply(source[x]);
            }

            BlendMath.CompositeRow(mode, row, backdrop[..count]);
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(rented);
        }
    }

    /// <summary>Blends <paramref name="source"/> over <paramref name="target"/>
    /// in place. The images have the same size.</summary>
    public static void CompositeOnto(RasterSurface target, RasterSurface source, BlendMode mode)
    {
        var width = target.Width;
        var rented = ArrayPool<Vector4>.Shared.Rent(width);
        try
        {
            var backdrop = rented.AsSpan(0, width);
            for (var y = 0; y < target.Height; y++)
            {
                var targetRow = target.Row(y);
                for (var x = 0; x < width; x++)
                {
                    backdrop[x] = Premultiply(targetRow[x]);
                }

                CompositeRow(mode, source.Row(y), backdrop);
                for (var x = 0; x < width; x++)
                {
                    targetRow[x] = Unpremultiply(backdrop[x]);
                }
            }
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(rented);
        }
    }

    internal static Vector4 Premultiply(Rgba32 pixel)
    {
        var color = pixel.ToScaledVector4();
        return (color * color.W) with { W = color.W };
    }

    internal static Rgba32 Unpremultiply(Vector4 color) => color.W > 0
        ? Rgba32.FromScaledVector4((color / color.W) with { W = color.W })
        : default;
}
