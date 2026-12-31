// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD_ENGINE
using System.Runtime.InteropServices;
#endif
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Css.Values;

namespace Starling.Paint.Backend;

/// <summary>CSS Images 3 §5.2. Keep the source grid for pixel art and sharp edges.</summary>
internal static class PixelScaling
{
    public static bool TryScale(ReadOnlySpan<Rgba32> source, int stride, int rows, Rectangle crop,
        Span<Rgba32> target, int width, int height, ImageRendering rendering)
    {
        if (rendering == ImageRendering.CrispEdges)
        {
            Nearest(source, stride, rows, crop, target, width, height);
            return true;
        }
        if (rendering != ImageRendering.Pixelated)
        {
            return false;
        }

        // Each axis has its own closest positive integer multiple. The
        // second pass only smooths the difference from the fitted size.
        var intermediateWidth = NearestMultiple(width, crop.Width);
        var intermediateHeight = NearestMultiple(height, crop.Height);
        if (intermediateWidth == width && intermediateHeight == height)
        {
            Nearest(source, stride, rows, crop, target, width, height);
            return true;
        }
        if ((intermediateWidth == crop.Width && intermediateHeight == crop.Height) ||
            intermediateWidth > BackgroundLayerBrush.MaxRasterTilePixels / intermediateHeight)
        {
            // A large enlargement on one axis paired with a reduction on
            // the other can exceed the tile limit. Smooth the source directly.
            return false;
        }

        var intermediate = new Rgba32[intermediateWidth * intermediateHeight];
        Nearest(source, stride, rows, crop, intermediate, (int)intermediateWidth, (int)intermediateHeight);
        using var pixels = Image.WrapMemory<Rgba32>(intermediate, (int)intermediateWidth, (int)intermediateHeight);
        using var scaled = pixels.Clone(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new Size(width, height),
            Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.Triangle,
            PremultiplyAlpha = true,
        }));
        scaled.CopyPixelDataTo(target);
        return true;
    }

    private static long NearestMultiple(int target, int natural) => Math.Max(1L, (target + natural / 2L) / natural) * natural;

    private static void Nearest(ReadOnlySpan<Rgba32> source, int stride, int rows, Rectangle crop,
        Span<Rgba32> target, int width, int height)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.NearestPixels(MemoryMarshal.Cast<Rgba32, uint>(source),
            MemoryMarshal.Cast<Rgba32, uint>(target), [stride, rows, crop.X, crop.Y, crop.Width, crop.Height, width, height]) is true)
        {
            return;
        }
#endif

        for (var y = 0; y < height; y++)
        {
            var row = crop.Y + (int)((2L * y + 1) * crop.Height / (2L * height));
            var line = source.Slice(row * stride + crop.X, crop.Width);
            for (var x = 0; x < width; x++)
            {
                target[y * width + x] = line[(int)((2L * x + 1) * crop.Width / (2L * width))];
            }
        }
    }
}
