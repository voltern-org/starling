// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Html.Canvas;

namespace Starling.Paint.Canvas;

/// <summary>Preserves wide RGB data through decoding. Matrix profiles with
/// simple transfer curves can be converted without clipping to sRGB first.
/// ImageSharp handles profiles with lookup tables or other color models.</summary>
internal static class CanvasProfileDecoder
{
    private static readonly DecoderOptions KeepProfile = new()
    {
        MaxFrames = 1,
        ColorProfileHandling = ColorProfileHandling.Preserve,
    };

    internal static DecodedImage? Decode(ReadOnlySpan<byte> bytes, bool sixteenBit) =>
        sixteenBit ? Decode<Rgba64>(bytes) : Decode<Rgba32>(bytes);

    private static DecodedImage? Decode<TPixel>(ReadOnlySpan<byte> bytes)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        using var image = Image.Load<TPixel>(KeepProfile, bytes);
        bool sixteenBit = typeof(TPixel) == typeof(Rgba64);
        if (image.Metadata.IccProfile is not { } profile)
        {
            return null;
        }

        var matrix = new double[12];
        if (!TryReadTransform(profile.ToByteArray(), matrix))
        {
            return null;
        }

        RgbPixelFormat format;
        bool native = IsCanvasProfile(matrix, out bool p3, out bool linear);
        if (native)
        {
            format = new RgbPixelFormat(p3, linear, sixteenBit);
            if (format == default)
            {
                return DecodedImage.CreatePooled(image.Width, image.Height, image.CopyPixelDataTo);
            }
        }
        else
        {
            format = new RgbPixelFormat(false, true, true);
        }

        int width = image.Width, height = image.Height;
        var data = new byte[checked(width * height * format.BytesPerPixel)];
        if (!format.Float16)
        {
            image.CopyPixelDataTo(data);
        }
        else
        {
            image.ProcessPixelRows(rows =>
            {
                Span<double> batch = stackalloc double[256];
                var output = MemoryMarshal.Cast<byte, Half>(data.AsSpan());
                for (int y = 0; y < rows.Height; y++)
                {
                    var row = MemoryMarshal.AsBytes(rows.GetRowSpan(y));
                    var wide = MemoryMarshal.Cast<byte, ushort>(row);
                    int stride = width * 4;
                    for (int x = 0; x < stride; x += batch.Length)
                    {
                        var pixels = batch[..Math.Min(batch.Length, stride - x)];
                        for (int i = 0; i < pixels.Length; i++)
                        {
                            pixels[i] = sixteenBit ? wide[x + i] / (double)ushort.MaxValue : row[x + i] / 255d;
                        }

                        if (!native)
                        {
                            ToLinearSrgb(pixels, matrix);
                        }

                        for (int i = 0; i < pixels.Length; i++)
                        {
                            output[y * stride + x + i] = (Half)pixels[i];
                        }
                    }
                }
            });
        }

        return CanvasColors.Snapshot(width, height, data, ImageVersion.Create(), format);
    }

    // ICC.1 §8.4.3. The first three values describe the transfer curves.
    // Each XYZ column is adapted to D65 and projected into linear sRGB.
    internal static bool TryReadTransform(ReadOnlySpan<byte> profile, Span<double> matrix)
    {
        if (profile.Length < 132 || matrix.Length != 12 || !profile[16..].StartsWith("RGB XYZ "u8)
            || !profile[36..].StartsWith("acsp"u8))
        {
            return false;
        }

        int count = Read(profile, 128);
        if (count < 6 || count > (profile.Length - 132) / 12)
        {
            return false;
        }

        int found = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = profile.Slice(132 + i * 12, 12);
            if (entry.StartsWith("A2B"u8) || entry.StartsWith("D2B"u8))
            {
                return false;
            }

            int channel = entry[0] switch
            {
                (byte)'r' => 0,
                (byte)'g' => 1,
                (byte)'b' => 2,
                _ => -1,
            };
            bool curve = entry[1..].StartsWith("TRC"u8);
            if (channel < 0 || (!curve && !entry[1..].StartsWith("XYZ"u8)))
            {
                continue;
            }

            int start = Read(entry, 4);
            int length = Read(entry, 8);
            if (start < 132 + count * 12 || length < 12 || start > profile.Length - length)
            {
                return false;
            }

            var value = profile.Slice(start, length);
            if (curve)
            {
                if (!TryCurve(value, out matrix[channel]))
                {
                    return false;
                }

                found |= 1 << channel;
            }
            else
            {
                if (length < 20 || !value.StartsWith("XYZ "u8))
                {
                    return false;
                }

                var (x, y, z) = ColorConversion.XyzD50ToXyzD65(Fixed(value, 8), Fixed(value, 12), Fixed(value, 16));
                var (r, g, b) = ColorConversion.XyzD65ToLinearSrgb(x, y, z);
                if (Math.Abs(r) > 8 || Math.Abs(g) > 8 || Math.Abs(b) > 8)
                {
                    return false;
                }

                matrix[3 + channel] = r;
                matrix[6 + channel] = g;
                matrix[9 + channel] = b;
                found |= 8 << channel;
            }
        }

        return found == 63;
    }

    // ICC.1 §10.6 and §10.18. Zero is the piecewise sRGB transfer.
    private static bool TryCurve(ReadOnlySpan<byte> value, out double gamma)
    {
        gamma = 0;
        if (value.StartsWith("curv"u8))
        {
            int count = Read(value, 8);
            if (count == 0)
            {
                gamma = 1;
                return true;
            }

            if (count == 1 && value.Length >= 14)
            {
                gamma = BinaryPrimitives.ReadUInt16BigEndian(value[12..]) / 256d;
                return gamma > 0;
            }

            return false;
        }

        if (!value.StartsWith("para"u8) || value.Length < 16)
        {
            return false;
        }

        int function = BinaryPrimitives.ReadUInt16BigEndian(value[8..]);
        if (function == 0)
        {
            gamma = Fixed(value, 12);
            return gamma > 0;
        }

        return (function == 3 && value.Length >= 32
                || function == 4 && value.Length >= 40 && Read(value, 32) == 0 && Read(value, 36) == 0)
            && Near(Fixed(value, 12), 2.4) && Near(Fixed(value, 16), 1 / 1.055)
            && Near(Fixed(value, 20), 0.055 / 1.055) && Near(Fixed(value, 24), 1 / 12.92)
            && Near(Fixed(value, 28), 0.04045);

        static bool Near(double value, double expected) => Math.Abs(value - expected) < 2d / 65536;
    }

    private static bool IsCanvasProfile(ReadOnlySpan<double> matrix, out bool p3, out bool linear)
    {
        linear = matrix[0] == 1;
        p3 = matrix[3] > 1.1;
        if (matrix[0] is not (0 or 1) || matrix[0] != matrix[1] || matrix[1] != matrix[2])
        {
            return false;
        }

        // ICC profile columns are signed 16.16 values. Allow for rounding
        // in both the column and the encoded chromatic adaptation.
        for (int c = 0; c < 3; c++)
        {
            var (x, y, z) = ColorConversion.ToXyzD65(p3 ? ColorSpace.DisplayP3Linear : ColorSpace.SrgbLinear,
                c == 0 ? 1 : 0, c == 1 ? 1 : 0, c == 2 ? 1 : 0);
            var (r, g, b) = ColorConversion.XyzD65ToLinearSrgb(x, y, z);
            if (Math.Abs(matrix[3 + c] - r) > 0.0005 || Math.Abs(matrix[6 + c] - g) > 0.0005 || Math.Abs(matrix[9 + c] - b) > 0.0005)
            {
                return false;
            }
        }

        return true;
    }

    private static void ToLinearSrgb(Span<double> values, ReadOnlySpan<double> matrix)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCanvasProfile(values, matrix))
        {
            return;
        }
#endif
        for (int i = 0; i < values.Length; i += 4)
        {
            double r = Decode(values[i], matrix[0]), g = Decode(values[i + 1], matrix[1]), b = Decode(values[i + 2], matrix[2]);
            values[i] = matrix[3] * r + matrix[4] * g + matrix[5] * b;
            values[i + 1] = matrix[6] * r + matrix[7] * g + matrix[8] * b;
            values[i + 2] = matrix[9] * r + matrix[10] * g + matrix[11] * b;
        }

        static double Decode(double value, double gamma) => gamma == 0 ? ColorConversion.SrgbToLinear(value) : Math.Pow(value, gamma);
    }

    private static int Read(ReadOnlySpan<byte> bytes, int index) => BinaryPrimitives.ReadInt32BigEndian(bytes[index..]);

    private static double Fixed(ReadOnlySpan<byte> bytes, int index) => Read(bytes, index) / 65536d;
}
