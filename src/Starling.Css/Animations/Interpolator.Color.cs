// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    // CSS Color §13 uses Oklab unless both colors serialize as legacy sRGB.
    internal static CssColor InterpolateColor(CssColor a, CssColor b, double progress)
    {
        var legacy = Legacy(a) && Legacy(b);
        var (x1, y1, z1) = legacy ? (a.R, a.G, a.B) : Oklab(a);
        var (x2, y2, z2) = legacy ? (b.R, b.G, b.B) : Oklab(b);
        // The legacy representation has 8-bit channels, including alpha.
        // Use the same premultiplied endpoints for rgb() and equivalent hex.
        var alpha1 = legacy ? a.A / 255d : Alpha(a);
        var alpha2 = legacy ? b.A / 255d : Alpha(b);
#if STARLING_BLOOD_ENGINE
        Span<double> sample = stackalloc double[] { progress, x1, y1, z1, alpha1, x2, y2, z2, alpha2, legacy ? 1 : 0 };
        if (Starling.Codecs.BloodNative.TryAnimationSample(sample, 4))
        {
            return legacy
                ? new CssColor((byte)sample[0], (byte)sample[1], (byte)sample[2], (byte)sample[3])
                : CssColor.FromComponents(ColorSpace.Oklab, sample[0], sample[1], sample[2], sample[3]);
        }
#endif
        // Missing alpha carries forward before premultiplication. When
        // neither endpoint supplies it, the coordinates interpolate directly.
        CarryForward(ref alpha1, ref alpha2);
        var missingAlpha = double.IsNaN(alpha1);
        if (missingAlpha)
        {
            alpha1 = alpha2 = 1;
        }
        var alpha = Math.Clamp(Lerp(alpha1, alpha2, progress), 0, 1);
        var x = Channel(x1, x2);
        var y = Channel(y1, y2);
        var z = Channel(z1, z2);
        return legacy
            ? new CssColor(ToByte(x), ToByte(y), ToByte(z), ToByte(alpha * 255))
            : CssColor.FromComponents(ColorSpace.Oklab, Math.Clamp(x, 0, 1), y, z,
                missingAlpha ? double.NaN : alpha);

        double Channel(double start, double end)
        {
            CarryForward(ref start, ref end);
            var premultiplied = Lerp(start * alpha1, end * alpha2, progress);
            return alpha == 0 ? double.IsNaN(premultiplied) ? double.NaN : 0 : premultiplied / alpha;
        }

        static void CarryForward(ref double first, ref double second)
        {
            if (double.IsNaN(first))
            {
                first = second;
            }
            if (double.IsNaN(second))
            {
                second = first;
            }
        }

        static byte ToByte(double channel) => (byte)Math.Floor(Math.Clamp(channel, 0, 255) + 0.5);

        // Named and hexadecimal colors can carry only the byte view.
        static double Alpha(CssColor color)
            => color.AlphaF == 1 && color.A != 255 ? color.A / 255d : color.AlphaF;

        static bool Legacy(CssColor color)
            => color.Space is ColorSpace.Srgb or ColorSpace.Hsl or ColorSpace.Hwb
                && !color.IsColorFunction && !double.IsNaN(color.C1) && !double.IsNaN(color.C2)
                && !double.IsNaN(color.C3) && !double.IsNaN(color.AlphaF);
    }

    private static (double L, double A, double B) Oklab(CssColor color)
    {
        if (color.Space == ColorSpace.Oklab)
        {
            return (color.C1, color.C2, color.C3);
        }

        var (x, y, z) = color.HasWideGamutData || color.IsColorFunction
            ? ColorConversion.ToXyzD65(color.Space, Zero(color.C1), Zero(color.C2), Zero(color.C3))
            : ColorConversion.ToXyzD65(ColorSpace.Srgb, color.R / 255d, color.G / 255d, color.B / 255d);
        var (l, a, b) = ColorConversion.XyzD65ToOklab(x, y, z);

        // Missing analogous components survive conversion to Oklab.
        var missingPair = double.IsNaN(color.C2) && double.IsNaN(color.C3);
        if (color.Space == ColorSpace.Lab)
        {
            return (Missing(color.C1, l), Missing(color.C2, a), Missing(color.C3, b));
        }
        if (color.Space is ColorSpace.Lch or ColorSpace.Oklch)
        {
            return (Missing(color.C1, l), missingPair ? double.NaN : a, missingPair ? double.NaN : b);
        }

        return double.IsNaN(color.C1) && missingPair ? (double.NaN, double.NaN, double.NaN) : (l, a, b);

        static double Zero(double channel) => double.IsNaN(channel) ? 0 : channel;
        static double Missing(double channel, double converted) => double.IsNaN(channel) ? double.NaN : converted;
    }
}
