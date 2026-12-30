// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD
using System.Buffers;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Paint.Backend;

namespace Starling.Paint.Compositing;

internal static partial class LayerBlur
{
    private const int TileWidth = 64;
    private const int TileHeight = 1024;

    private static bool TryBloodBlur(Image<Rgba32> image, float sigma, BlurEdge edge)
    {
        var radius = (int)MathF.Ceiling(3 * sigma);
        var weights = new float[2 * radius + 1];
        var scale = 1f / (MathF.Sqrt(2 * MathF.PI) * sigma);
        var sum = 0f;
        for (var x = -radius; x <= radius; x++)
        {
            var weight = scale * MathF.Exp(-x * x / (2 * (sigma * sigma)));
            weights[x + radius] = weight;
            sum += weight;
        }

        for (var i = 0; i < weights.Length; i++)
        {
            weights[i] /= sum;
        }

        // The original must stay intact if any worker needs the ImageSharp fallback.
        using var output = image.Configuration.MemoryAllocator.Allocate2D<Rgba32>(image.Width, image.Height);
        var columns = (image.Width + TileWidth - 1) / TileWidth;
        var rows = (image.Height + TileHeight - 1) / TileHeight;
        var options = new ParallelOptions { MaxDegreeOfParallelism = image.Configuration.MaxDegreeOfParallelism };
        var result = Parallel.For(0, columns * rows, options, (i, state) =>
        {
            try
            {
                if (!BlurTile(image, output, i % columns * TileWidth, i / columns * TileHeight, weights, edge))
                {
                    state.Stop();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                state.Stop();
            }
        });
        if (!result.IsCompleted)
        {
            return false;
        }

        var destination = image.Frames.RootFrame.PixelBuffer;
        Parallel.For(0, image.Height, options, y =>
        {
            output.DangerousGetRowSpan(y).CopyTo(destination.DangerousGetRowSpan(y));
        });

        return true;
    }

    private static bool BlurTile(Image<Rgba32> source, Buffer2D<Rgba32> outputs, int x, int y, float[] weights, BlurEdge edge)
    {
        var radius = weights.Length / 2;
        var width = Math.Min(TileWidth, source.Width - x);
        var height = Math.Min(TileHeight, source.Height - y);
        // Blood processes sixteen pixels per block. Only the first width pixels reach the image.
        var stride = (width + 15) & ~15;
        var left = Math.Max(0, x - radius);
        var right = Math.Min(source.Width, x + width + radius);
        var pad = left - x + radius;
        var inputs = source.Frames.RootFrame.PixelBuffer;
        var converter = PixelOperations<Rgba32>.Instance;
        const PixelConversionModifiers conversion = PixelConversionModifiers.Scale | PixelConversionModifiers.Premultiply;
        Span<Vector4> padded = stackalloc Vector4[stride + 2 * radius];
        padded[(width + 2 * radius)..].Clear();
        Span<Vector4> row = stackalloc Vector4[stride];
        Span<Rgba32> rounded = stackalloc Rgba32[width];
        Span<int> taps = stackalloc int[weights.Length];
        for (var i = 0; i < taps.Length; i++)
        {
            taps[i] = 4 * i;
        }

        // Reuse equal scanlines only inside this tile. Always check the pixels or row offsets on a hash hit.
        Span<int> offsets = stackalloc int[height + 2 * radius];
        Span<short> matches = stackalloc short[4096];
        matches.Fill(-1);
        var scratch = ArrayPool<Vector4>.Shared.Rent(stride * offsets.Length);
        try
        {
            var used = 0;
            for (var i = 0; i < offsets.Length; i++)
            {
                var pixels = InputRow(i);
                var bytes = MemoryMarshal.AsBytes(pixels);
                var slot = (int)(XxHash3.HashToUInt64(bytes) & (uint)(matches.Length - 1));
                var previous = matches[slot];
                if (previous >= 0 && bytes.SequenceEqual(MemoryMarshal.AsBytes(InputRow(previous))))
                {
                    offsets[i] = offsets[previous];
                    continue;
                }

                matches[slot] = (short)i;
                converter.ToVector4(source.Configuration, pixels, padded.Slice(pad, pixels.Length), conversion);
                for (var j = 0; j < pad; j++)
                {
                    padded[j] = padded[pad + Sample(x + j - radius, source.Width) - left];
                }

                for (var j = pad + pixels.Length; j < width + 2 * radius; j++)
                {
                    padded[j] = padded[pad + Sample(x + j - radius, source.Width) - left];
                }

                if (!BloodResampler.Convolve(padded, taps, weights, row))
                {
                    return false;
                }

                // The reference rounds to RGBA bytes between passes. Convert that row back only once.
                converter.FromVector4Destructive(source.Configuration, row[..width], rounded, conversion);
                converter.ToVector4(source.Configuration, rounded, scratch.AsSpan(used, width), conversion);
                scratch.AsSpan(used + width, stride - width).Clear();
                offsets[i] = 4 * used;
                used += stride;
            }

            matches.Fill(-1);
            for (var i = 0; i < height; i++)
            {
                var window = offsets.Slice(i, weights.Length);
                var slot = (int)(XxHash3.HashToUInt64(MemoryMarshal.AsBytes(window)) & (uint)(matches.Length - 1));
                var previous = matches[slot];
                var target = outputs.DangerousGetRowSpan(y + i).Slice(x, width);
                if (previous >= 0 && window.SequenceEqual(offsets.Slice(previous, weights.Length)))
                {
                    outputs.DangerousGetRowSpan(y + previous).Slice(x, width).CopyTo(target);
                    continue;
                }

                matches[slot] = (short)i;
                if (!BloodResampler.Convolve(scratch.AsSpan(0, used), window, weights, row))
                {
                    return false;
                }

                converter.FromVector4Destructive(source.Configuration, row[..width], target, conversion);
            }

            return true;
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(scratch);
        }

        ReadOnlySpan<Rgba32> InputRow(int i) => inputs.DangerousGetRowSpan(Sample(y + i - radius, source.Height))[left..right];

        int Sample(int index, int length) => (uint)index < (uint)length ? index
            : edge == BlurEdge.Mirror ? Reflect(index, length) : Math.Clamp(index, 0, length - 1);
    }
}
#endif
