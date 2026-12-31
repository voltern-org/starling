// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Css.Values;

/// <summary>
/// Serializes a <see cref="CssColor"/> per CSS Color 4 §15 and CSSOM
/// "serialize a CSS component value".
/// </summary>
public static class ColorSerializer
{
    /// <summary>The computed-value form: legacy sRGB colors (hex, named,
    /// <c>rgb()</c>, <c>hsl()</c>, <c>hwb()</c>) as <c>rgb()</c> or
    /// <c>rgba()</c>, Lab-family colors in their own function, and predefined
    /// spaces as <c>color()</c>.</summary>
    public static string Serialize(CssColor color)
    {
        ArgumentNullException.ThrowIfNull(color);
        return color.Space switch
        {
            ColorSpace.Srgb when !color.IsColorFunction && !color.HasWideGamutData => Legacy(color),
            ColorSpace.Hsl or ColorSpace.Hwb when color.IsColorFunction || HasMissingChannel(color) => Polar(color),
            ColorSpace.Hsl or ColorSpace.Hwb => Legacy(color),
            ColorSpace.Lab => Function("lab", color),
            ColorSpace.Lch => Function("lch", color),
            ColorSpace.Oklab => Function("oklab", color),
            ColorSpace.Oklch => Function("oklch", color),
            _ => Predefined(color),
        };
    }

    /// <summary>CSS Color 4 §15.2: an 8-bit alpha serializes as the shortest of
    /// two or three decimals that maps back to the same byte.</summary>
    public static string SerializeAlphaByte(byte alpha)
    {
        var twoDigits = Math.Round(alpha / 255d, 2, MidpointRounding.AwayFromZero);
        var value = (byte)Math.Round(twoDigits * 255, MidpointRounding.AwayFromZero) == alpha
            ? twoDigits
            : Math.Round(alpha / 255d, 3, MidpointRounding.AwayFromZero);
        return Number(value);
    }

    private static string Legacy(CssColor color)
        => color.A == 255
            ? $"rgb({color.R}, {color.G}, {color.B})"
            : $"rgba({color.R}, {color.G}, {color.B}, {SerializeAlphaByte(color.A)})";

    private static bool HasMissingChannel(CssColor color)
        => double.IsNaN(color.C1) || double.IsNaN(color.C2) || double.IsNaN(color.C3) || double.IsNaN(color.AlphaF);

    private static string Polar(CssColor color)
    {
        if (HasMissingChannel(color))
        {
            static string Percent(double value) => double.IsNaN(value) ? "none" : Number(value * 100) + "%";
            var sb = new StringBuilder(SpaceName(color.Space)).Append('(').Append(Channel(color.C1))
                .Append(' ').Append(Percent(color.C2)).Append(' ').Append(Percent(color.C3));
            AppendAlpha(sb, color.AlphaF);
            return sb.Append(')').ToString();
        }

        var (r, g, b) = color.Space == ColorSpace.Hsl
            ? ColorConversion.ExtendedHslToSrgb(color.C1, color.C2, color.C3)
            : ColorConversion.HwbToSrgb(color.C1, color.C2, color.C3);
        return Predefined(CssColor.FromSrgb(r, g, b, color.AlphaF));
    }

    private static string Function(string name, CssColor color)
    {
        var sb = new StringBuilder(name).Append('(');
        AppendChannels(sb, color);
        return sb.Append(')').ToString();
    }

    private static string Predefined(CssColor color)
    {
        var sb = new StringBuilder("color(").Append(SpaceName(color.Space)).Append(' ');
        AppendChannels(sb, color);
        return sb.Append(')').ToString();
    }

    private static void AppendChannels(StringBuilder sb, CssColor color)
    {
        var third = color.C3;
        if (color.Space is ColorSpace.Lch or ColorSpace.Oklch && double.IsFinite(third))
        {
            // Keep six significant digits for hue, including converted angles.
            third = Math.Round(third, third >= 100 ? 3 : third >= 10 ? 4 : third >= 1 ? 5 : 6, MidpointRounding.AwayFromZero);
            if (third == 360)
            {
                third = 0;
            }
        }
        sb.Append(Channel(color.C1)).Append(' ').Append(Channel(color.C2)).Append(' ').Append(Channel(third));
        AppendAlpha(sb, color.AlphaF);
    }

    private static void AppendAlpha(StringBuilder sb, double alpha)
    {
        if (double.IsNaN(alpha))
        {
            sb.Append(" / none");
        }
        else if (alpha < 1)
        {
            sb.Append(" / ").Append(Number(Math.Clamp(alpha, 0, 1)));
        }
    }

    // CSS Values 4 §10.13: an infinite value serializes as a calculation.
    internal static string Channel(double value) => value switch
    {
        double.NaN => "none",
        double.PositiveInfinity => "calc(infinity)",
        double.NegativeInfinity => "calc(-infinity)",
        _ => Number(value),
    };

    // Six decimals keep every 8-bit and 10-bit channel distinct while hiding
    // the noise of a color space conversion.
    internal static string Number(double value)
    {
        var rounded = Math.Round(value, 6, MidpointRounding.AwayFromZero);
        return rounded == 0 ? "0" : rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }

    internal static string SpaceName(ColorSpace space) => space switch
    {
        ColorSpace.Hsl => "hsl",
        ColorSpace.Hwb => "hwb",
        ColorSpace.Lab => "lab",
        ColorSpace.Lch => "lch",
        ColorSpace.Oklab => "oklab",
        ColorSpace.Oklch => "oklch",
        ColorSpace.Srgb => "srgb",
        ColorSpace.SrgbLinear => "srgb-linear",
        ColorSpace.DisplayP3 => "display-p3",
        ColorSpace.DisplayP3Linear => "display-p3-linear",
        ColorSpace.A98Rgb => "a98-rgb",
        ColorSpace.Rec2020 => "rec2020",
        ColorSpace.ProphotoRgb => "prophoto-rgb",
        ColorSpace.XyzD50 => "xyz-d50",
        ColorSpace.XyzD65 => "xyz-d65",
        _ => throw new ArgumentOutOfRangeException(nameof(space), space, null),
    };
}
