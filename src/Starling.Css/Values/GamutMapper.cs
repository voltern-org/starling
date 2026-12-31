namespace Starling.Css.Values;

/// <summary>
/// CSS Color 4 §14.2 — gamut mapping by chroma reduction in Oklch.
/// Binary-searches the largest Oklch chroma such that the clipped sRGB result
/// is within the JND (just-noticeable-difference) in Oklab from the
/// reduced-chroma target.
/// </summary>
public static class GamutMapper
{
    private const double JustNoticeableDifference = 0.02;
    private const double Epsilon = 0.0001;
    // Near a gamut edge, a small change in chroma can move a channel
    // across the half-byte rounding threshold.
    private const double ChromaTolerance = 0.000001;

    /// <summary>Map an arbitrary-space color to in-gamut sRGB components 0..1.</summary>
    public static (double R, double G, double B) MapToSrgb(ColorSpace sourceSpace, double c1, double c2, double c3)
    {
        // Skip work if the source is already in sRGB and obviously in gamut.
        if (sourceSpace == ColorSpace.Srgb && InUnitRange(c1, c2, c3))
        {
            return (c1, c2, c3);
        }

        var (x, y, z) = ColorConversion.ToXyzD65(sourceSpace, c1, c2, c3);
        var (r, g, b) = ColorConversion.XyzD65ToSrgb(x, y, z);
        if (InUnitRange(r, g, b))
        {
            return (r, g, b);
        }

        // Convert origin to Oklch for chroma reduction.
        var (oL, oA, oB) = ColorConversion.XyzD65ToOklab(x, y, z);
#if STARLING_BLOOD_ENGINE
        Span<double> channels = stackalloc double[] { oL, oA, oB };
        if (Starling.Codecs.BloodNative.TryColorMix(channels, 20))
        {
            return (channels[0], channels[1], channels[2]);
        }
#endif
        if (oL >= 1 - Epsilon)
        {
            return (1, 1, 1);
        }
        if (oL <= Epsilon)
        {
            return (0, 0, 0);
        }
        double chroma = double.Hypot(oA, oB);
        if (!double.IsFinite(chroma) || !double.IsFinite(oL))
        {
            return (Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
        }

        // CSS Color 4 §14.2.2. Scale the a,b vector at fixed hue. Work
        // in linear sRGB until the final transfer to the output channels.
        double minimum = 0;
        double maximum = chroma;
        double sample = chroma;
        bool inside = true;
        bool initial = true;
        (double R, double G, double B) clipped = default;
        while (initial || maximum - minimum > ChromaTolerance)
        {
            double ratio = initial ? 1 : sample / chroma;
            double a = oA * ratio;
            double bChannel = oB * ratio;
            var (sx, sy, sz) = ColorConversion.OklabToXyzD65(oL, a, bChannel);
            var (lr, lg, lb) = ColorConversion.XyzD65ToLinearSrgb(sx, sy, sz);
            bool inGamut = lr is >= 0 and <= 1 && lg is >= 0 and <= 1 && lb is >= 0 and <= 1;
            if (!initial && inside && inGamut)
            {
                minimum = sample;
            }
            else
            {
                clipped = (Math.Clamp(lr, 0, 1), Math.Clamp(lg, 0, 1), Math.Clamp(lb, 0, 1));
                if (inGamut)
                {
                    break;
                }
                var (xc, yc, zc) = ColorConversion.LinearSrgbToXyzD65(clipped.R, clipped.G, clipped.B);
                var (lc, ac, bc) = ColorConversion.XyzD65ToOklab(xc, yc, zc);
                double dl = lc - oL;
                double da = ac - a;
                double db = bc - bChannel;
                double difference = Math.Sqrt(dl * dl + da * da + db * db);
                if (difference < JustNoticeableDifference)
                {
                    if (initial || JustNoticeableDifference - difference < ChromaTolerance)
                    {
                        break;
                    }
                    minimum = sample;
                    inside = false;
                }
                else
                {
                    maximum = sample;
                }
            }
            initial = false;
            sample = minimum + (maximum - minimum) / 2;
        }

        return (ColorConversion.LinearToSrgb(clipped.R),
            ColorConversion.LinearToSrgb(clipped.G),
            ColorConversion.LinearToSrgb(clipped.B));
    }

    private static bool InUnitRange(double a, double b, double c)
        => a >= 0.0 - Epsilon && a <= 1.0 + Epsilon
        && b >= 0.0 - Epsilon && b <= 1.0 + Epsilon
        && c >= 0.0 - Epsilon && c <= 1.0 + Epsilon;
}
