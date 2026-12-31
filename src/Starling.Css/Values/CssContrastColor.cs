// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

internal sealed record CssContrastColor(CssValue Background, CssComponentValue ColorToken) : CssColorExpression
{
    private static readonly CssColor White = new(255, 255, 255);

    internal override CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null)
    {
        var resolved = ResolveColor(Background, context, currentColor);
        if (resolved is not CssColor color)
        {
            return ReferenceEquals(resolved, Background) ? this : this with { Background = resolved };
        }

        var (r, g, b) = SolidSrgb(color);
#if STARLING_BLOOD_ENGINE
        Span<double> channels = stackalloc double[] { r, g, b };
        if (Starling.Codecs.BloodNative.TryColorMix(channels, 60))
        {
            return channels[0] == 0 ? CssColor.Black : White;
        }
#endif

        // CSS Color 5 allows the UA to choose the contrast algorithm.
        // Compare WCAG relative-luminance contrast against black and white.
        double luminance = 0.2126 * ColorConversion.SrgbToLinear(r)
            + 0.7152 * ColorConversion.SrgbToLinear(g) + 0.0722 * ColorConversion.SrgbToLinear(b);
        return (luminance + 0.05) * (luminance + 0.05) > 0.0525 ? CssColor.Black : White;
    }
}
