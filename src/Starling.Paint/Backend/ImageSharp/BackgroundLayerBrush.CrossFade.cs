// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class BackgroundLayerBrush
{
    private TileSource CrossFade(BackgroundTileImage.CrossFade fade, int width, int height, double scale)
    {
        var parts = fade.Parts;
        var images = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Weight > 0 && parts[i].Image is not BackgroundTileImage.Solid)
            {
                images++;
            }
        }

        // All source tiles coexist while the output is being computed. Share
        // the tile budget across them and cap the width of the row buffer.
        if (images == 0)
        {
            width = height = 1;
        }
        else
        {
            var limit = (int)Math.Max(1, MaxGradientTilePixels / images);
            var reduction = Math.Min(1, Math.Sqrt(limit / ((double)width * height)));
            width = Math.Clamp((int)(width * reduction), 1, Math.Min(16384, limit));
            height = Math.Clamp((int)(height * reduction), 1, limit / width);
        }

        var sources = new TileSource[parts.Count];
        for (var i = 0; i < sources.Length; i++)
        {
            sources[i] = parts[i].Weight > 0 ? SourceFor(parts[i].Image, width, height, scale) : TileSource.Empty;
        }

        var pixels = new Rgba32[width * height];
        var buffer = ArrayPool<double>.Shared.Rent(width * 4);
        try
        {
            var sums = buffer.AsSpan(0, width * 4);
            for (var y = 0; y < height; y++)
            {
                sums.Clear();
                var fy = (y + 0.5) / height;
                var output = pixels.AsSpan(y * width, width);
                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Weight > 0)
                    {
                        var row = SourceRow(sources[i], output, fy);
                        Accumulate(sums, row, parts[i].Weight);
                    }
                }
                for (var x = 0; x < width; x++)
                {
                    var p = x * 4;
                    var alpha = sums[p + 3];
                    output[x] = alpha <= 0 ? default : new Rgba32(
                        Channel(sums[p] / alpha), Channel(sums[p + 1] / alpha),
                        Channel(sums[p + 2] / alpha), Channel(alpha));
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }

        return TileSource.FromPixels(pixels, width, height);

        static byte Channel(double value) => (byte)Math.Clamp(value + 0.5, 0, 255);
    }

    private static ReadOnlySpan<Rgba32> SourceRow(TileSource source, Span<Rgba32> scratch, double fy)
    {
        if (source.IsRaster)
        {
            var row = source.Row(fy);
            if (row.Length == scratch.Length)
            {
                return row;
            }
            if (row.Length == 1)
            {
                scratch.Fill(row[0]);
                return scratch;
            }
        }

        for (var x = 0; x < scratch.Length; x++)
        {
            scratch[x] = source.Sample((x + 0.5) / scratch.Length, fy);
        }
        return scratch;
    }

    private static void Accumulate(Span<double> sums, ReadOnlySpan<Rgba32> pixels, double weight)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCrossFade(sums, System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels), weight))
        {
            return;
        }
#endif
        for (var x = 0; x < pixels.Length; x++)
        {
            var pixel = pixels[x];
            var alpha = weight * pixel.A;
            var p = x * 4;
            sums[p] += alpha * pixel.R;
            sums[p + 1] += alpha * pixel.G;
            sums[p + 2] += alpha * pixel.B;
            sums[p + 3] += alpha;
        }
    }
}
