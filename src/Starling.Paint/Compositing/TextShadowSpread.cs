// SPDX-License-Identifier: Apache-2.0
using System.Buffers;

namespace Starling.Paint.Compositing;

/// <summary>CSS Text Decoration 4 §5.1. A circular spread follows glyph
/// contours. Inner shadows spread the complement of the glyph mask.</summary>
internal static class TextShadowSpread
{
    internal static void Apply(Span<byte> alpha, int width, int spread)
    {
        if (spread == 0)
        {
            return;
        }

        var height = alpha.Length / width;
        var size = checked(alpha.Length + 2 * height);
        var rented = ArrayPool<int>.Shared.Rent(size);
        try
        {
            var work = rented.AsSpan(0, size);
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.CssShadowSpread(alpha, width, spread, work))
            {
                return;
            }
#endif
            Transform(alpha, width, height, spread, work);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static void Transform(Span<byte> alpha, int width, int height, int spread, Span<int> work)
    {
        bool erode = spread < 0;
        int radius = Math.Abs(spread);
        var samples = work[..alpha.Length];
        var rows = work.Slice(alpha.Length, height);
        var cuts = work[(alpha.Length + height)..];
        for (int row = 0; row < alpha.Length; row += width)
        {
            Horizontal(alpha.Slice(row, width), samples.Slice(row, width), radius, erode);
        }

        for (var x = 0; x < width; x++)
        {
            var count = Envelope(samples, width, x, rows, cuts);
            var active = 0;
            for (var y = 0; y < height; y++)
            {
                while (active + 1 < count && cuts[active + 1] <= y)
                {
                    active++;
                }

                int coverage = 0;
                if (erode && (x < radius || y < radius || width - x <= radius || height - y <= radius))
                {
                    coverage = 255;
                }
                else if (count > 0)
                {
                    var source = rows[active];
                    var code = samples[source * width + x];
                    double dx = code >> 8, dy = y - source;
                    var delta = radius - Math.Sqrt(dx * dx + dy * dy);
                    coverage = (int)(Math.Clamp(255 - (code & 255) + 255 * delta, 0, 255) + .5);
                }
                alpha[y * width + x] = (byte)(erode ? 255 - coverage : coverage);
            }
        }
    }

    // Store each nearest source's distance and inverse coverage. Equal
    // distances prefer the larger alpha. A negative value means no source.
    private static void Horizontal(ReadOnlySpan<byte> alpha, Span<int> samples, int radius, bool erode)
    {
        int sample = -1;
        for (int x = 0; x < alpha.Length; x++)
        {
            int inverse = erode ? alpha[x] : 255 - alpha[x];
            sample = inverse < 255 ? inverse : sample >= 0 && sample >> 8 < radius ? sample + 256 : -1;
            samples[x] = sample;
        }

        sample = -1;
        for (int x = alpha.Length - 1; x >= 0; x--)
        {
            var known = samples[x];
            if (known is >= 0 and < 256)
            {
                sample = known;
            }
            else if (sample >= 0)
            {
                sample = sample >> 8 < radius ? sample + 256 : -1;
                if (sample >= 0 && (known < 0 || sample < known))
                {
                    samples[x] = sample;
                }
            }
        }
    }

    // The lower envelope of the rows' squared distances gives the nearest
    // source for every pixel in this column in linear time.
    private static int Envelope(ReadOnlySpan<int> samples, int width, int x, Span<int> rows, Span<int> cuts)
    {
        int count = 0;
        for (int y = 0; y < rows.Length; y++)
        {
            int code = samples[y * width + x];
            if (code < 0)
            {
                continue;
            }

            int start = 0;
            while (count > 0)
            {
                int previous = rows[count - 1];
                var difference = Cost(code) - Cost(samples[previous * width + x]);
                var cut = (y + previous) * .5 + difference / (2d * (y - previous));
                start = (int)Math.Clamp(Math.Floor(cut) + 1, 0, rows.Length);
                if (start > cuts[count - 1])
                {
                    break;
                }
                count--;
            }
            if (count == 0 || start < rows.Length)
            {
                rows[count] = y;
                cuts[count] = count == 0 ? 0 : start;
                count++;
            }
        }
        return count;

        static double Cost(int code)
        {
            double distance = code >> 8;
            return distance * distance + (code & 255) / 256d;
        }
    }
}
