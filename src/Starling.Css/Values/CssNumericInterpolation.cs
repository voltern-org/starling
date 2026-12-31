// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>Interpolation shared by property-specific CSS values and the animation engine.</summary>
internal static class CssNumericInterpolation
{
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    public static double Blend(double from, double to, double progress, double min, double max, bool integer = false)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> sample = stackalloc double[] { progress, from, to, min, max, integer ? 1 : 0 };
        if (Starling.Codecs.BloodNative.TryAnimationSample(sample, 0))
        {
            return sample[0];
        }
#endif
        var value = Lerp(from, to, progress);
        if (integer)
        {
            // CSS Values §5 rounds ties toward positive infinity.
            var lower = Math.Floor(value);
            value = value - lower >= 0.5 ? lower + 1 : lower;
        }

        return Math.Clamp(value, min, max);
    }

    public static (double Px, double Percent) CombineComponents(
        (double Px, double Percent) from, (double Px, double Percent) to, double? progress)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> sample = stackalloc double[] { progress ?? double.NaN, from.Px, from.Percent, to.Px, to.Percent };
        if (Starling.Codecs.BloodNative.TryAnimationSample(sample, 3))
        {
            return (sample[0], sample[1]);
        }
#endif
        return progress is { } fraction
            ? (Lerp(from.Px, to.Px, fraction), Lerp(from.Percent, to.Percent, fraction))
            : (from.Px + to.Px, from.Percent + to.Percent);
    }

    // A null progress adds both components, as required for additive keyframes.
    public static LinearLengthPercentage CombineLengthPercentage(
        LinearLengthPercentage from, LinearLengthPercentage to, double? progress, bool signed)
    {
        var (pixels, percent) = CombineComponents((from.Px, from.Percent), (to.Px, to.Percent), progress);
        if (from.IsLength && to.IsLength)
        {
            return LinearLengthPercentage.Length(signed ? pixels : Math.Max(0, pixels));
        }

        return pixels == 0
            ? LinearLengthPercentage.Percentage(signed ? percent : Math.Max(0, percent))
            : LinearLengthPercentage.Sum(pixels, percent);
    }
}
