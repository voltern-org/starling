// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Css.Values;

namespace Starling.Html.Canvas;

/// <summary>Color conversion for the canvas backing store. CSS colors use
/// chroma reduction. Pixel transfers use relative colorimetry.</summary>
public static class CanvasColors
{
    internal static CanvasColor Paint(CssColor color, RgbPixelFormat format)
    {
        if (format == default)
        {
            return new CanvasColor(color.R, color.G, color.B, color.A / 255d);
        }

        bool precise = color.IsColorFunction || color.HasWideGamutData;
        double a = precise ? Component(color.AlphaF) : color.A / 255d;
        double c1 = precise ? Component(color.C1) : color.R / 255d;
        double c2 = precise ? Component(color.C2) : color.G / 255d;
        double c3 = precise ? Component(color.C3) : color.B / 255d;
        var destination = Space(format);
        if (format.Float16)
        {
            // A floating-point canvas can retain colors outside the target gamut.
            var components = color.Space == ColorSpace.Srgb
                ? (c1, c2, c3)
                : ColorConversion.ToSrgb(color.Space, c1, c2, c3);
            Span<double> channels = stackalloc double[] { components.Item1, components.Item2, components.Item3, a };
            if (destination != PredefinedColorSpace.Srgb)
            {
                Convert(channels, PredefinedColorSpace.Srgb, destination);
            }

            return CanvasColor.FromComponents(channels[0], channels[1], channels[2], a);
        }

        var (r, g, b) = destination == PredefinedColorSpace.SrgbLinear
            ? GamutMapper.MapToSrgb(color.Space, c1, c2, c3)
            : GamutMapper.MapToDisplayP3(color.Space, c1, c2, c3);
        if (destination is PredefinedColorSpace.SrgbLinear or PredefinedColorSpace.DisplayP3Linear)
        {
            r = ColorConversion.SrgbToLinear(r);
            g = ColorConversion.SrgbToLinear(g);
            b = ColorConversion.SrgbToLinear(b);
        }

        return new CanvasColor(ToByte(r), ToByte(g), ToByte(b), a);
    }

    private static double Component(double value) => double.IsNaN(value) ? 0 : value;

    private static byte ToByte(double value) => (byte)Math.Round(255 * Math.Clamp(value, 0, 1));

    internal static RgbPixelFormat Format(PredefinedColorSpace space, bool floatingPoint = false) =>
        new(space is PredefinedColorSpace.DisplayP3 or PredefinedColorSpace.DisplayP3Linear,
            space is PredefinedColorSpace.SrgbLinear or PredefinedColorSpace.DisplayP3Linear, floatingPoint);

    /// <summary>The canvas color space of a stored pixel format.</summary>
    public static PredefinedColorSpace Space(RgbPixelFormat format) => (format.DisplayP3, format.Linear) switch
    {
        (true, true) => PredefinedColorSpace.DisplayP3Linear,
        (true, false) => PredefinedColorSpace.DisplayP3,
        (false, true) => PredefinedColorSpace.SrgbLinear,
        _ => PredefinedColorSpace.Srgb,
    };

    /// <summary>Transfers the source pixels to an immutable snapshot.
    /// Only wide or high-precision pixels need a separate display buffer.</summary>
    public static DecodedImage Snapshot(int width, int height, byte[] pixels, ImageVersion version, RgbPixelFormat format)
    {
        if (format == default)
        {
            return DecodedImage.FromSnapshot(width, height, pixels, version);
        }

        var presentation = new byte[checked(width * height * 4)];
        ConvertPixels(pixels, format, presentation, default);
        return DecodedImage.FromSnapshot(width, height, presentation, version, pixels, format);
    }

    /// <summary>Converts packed, straight RGBA pixels between color spaces.</summary>
    public static void ConvertPixels(ReadOnlySpan<byte> pixels, RgbPixelFormat source,
        Span<byte> destination, RgbPixelFormat target)
    {
        if (source == target)
        {
            pixels.CopyTo(destination);
            return;
        }

        int srcSize = source.Float16 ? 2 : 1;
        int dstSize = target.Float16 ? 2 : 1;
        if (pixels.Length % source.BytesPerPixel != 0 || pixels.Length / srcSize > destination.Length / dstSize)
        {
            throw new ArgumentException("Each input pixel must have space for four output components.", nameof(destination));
        }

        // Keep the scratch space bounded, including for whole-canvas readback.
        Span<double> batch = stackalloc double[256];
        var sourceSpace = Space(source);
        var targetSpace = Space(target);
        while (!pixels.IsEmpty)
        {
            int count = Math.Min(batch.Length, pixels.Length / srcSize);
            var values = batch[..count];
            if (source.Float16)
            {
                var half = MemoryMarshal.Cast<byte, Half>(pixels);
                for (int i = 0; i < count; i++)
                {
                    values[i] = Half.IsFinite(half[i]) ? (double)half[i] : 0;
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    values[i] = pixels[i] / 255d;
                }
            }

            if (sourceSpace != targetSpace)
            {
                Convert(values, sourceSpace, targetSpace);
            }

            if (target.Float16)
            {
                var half = MemoryMarshal.Cast<byte, Half>(destination);
                for (int i = 0; i < count; i++)
                {
                    half[i] = (Half)values[i];
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    destination[i] = ToByte(values[i]);
                }
            }

            pixels = pixels[(count * srcSize)..];
            destination = destination[(count * dstSize)..];
        }
    }

    // HTML §4.12.5.4. The primaries matrices combine each pair of D65
    // matrices from ColorConversion. A neutral stays neutral in either space.
    private static void Convert(Span<double> values, PredefinedColorSpace source, PredefinedColorSpace target)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCanvasColor(values, (int)source, (int)target))
        {
            return;
        }
#endif
        bool sourceP3 = source is PredefinedColorSpace.DisplayP3 or PredefinedColorSpace.DisplayP3Linear;
        bool targetP3 = target is PredefinedColorSpace.DisplayP3 or PredefinedColorSpace.DisplayP3Linear;
        for (int i = 0; i < values.Length; i += 4)
        {
            double r = values[i], g = values[i + 1], b = values[i + 2];
            if (source is PredefinedColorSpace.Srgb or PredefinedColorSpace.DisplayP3)
            {
                r = ColorConversion.SrgbToLinear(r);
                g = ColorConversion.SrgbToLinear(g);
                b = ColorConversion.SrgbToLinear(b);
            }

            if (sourceP3 != targetP3)
            {
                double rg = r - g, bg = b - g;
                if (targetP3)
                {
                    r = g + 0.8224619687143621 * rg;
                    b = g + 0.017082630721120002 * rg + 0.9105199286149165 * bg;
                    g += 0.033194198850961525 * rg;
                }
                else
                {
                    r = g + 1.22494017628056 * rg;
                    b = g - 0.01963755459033439 * rg + 1.0982736001409665 * bg;
                    g -= 0.04205695470968818 * rg;
                }
            }

            if (target is PredefinedColorSpace.Srgb or PredefinedColorSpace.DisplayP3)
            {
                r = ColorConversion.LinearToSrgb(r);
                g = ColorConversion.LinearToSrgb(g);
                b = ColorConversion.LinearToSrgb(b);
            }

            values[i] = r;
            values[i + 1] = g;
            values[i + 2] = b;
        }
    }
}
