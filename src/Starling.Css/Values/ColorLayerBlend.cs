// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

// The mode order matches operations 40..55 in color_composition.blood.
internal enum ColorLayerMode
{
    Normal, Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn,
    HardLight, SoftLight, Difference, Exclusion, Hue, Saturation, Color, Luminosity,
}

internal static class ColorLayerBlend
{
    internal static ColorLayerMode? Parse(string name) => name switch
    {
        "normal" => ColorLayerMode.Normal,
        "multiply" => ColorLayerMode.Multiply,
        "screen" => ColorLayerMode.Screen,
        "overlay" => ColorLayerMode.Overlay,
        "darken" => ColorLayerMode.Darken,
        "lighten" => ColorLayerMode.Lighten,
        "color-dodge" => ColorLayerMode.ColorDodge,
        "color-burn" => ColorLayerMode.ColorBurn,
        "hard-light" => ColorLayerMode.HardLight,
        "soft-light" => ColorLayerMode.SoftLight,
        "difference" => ColorLayerMode.Difference,
        "exclusion" => ColorLayerMode.Exclusion,
        "hue" => ColorLayerMode.Hue,
        "saturation" => ColorLayerMode.Saturation,
        "color" => ColorLayerMode.Color,
        "luminosity" => ColorLayerMode.Luminosity,
        _ => null,
    };

    // CSS Color needs unrounded sRGB components. Keep doubles through
    // the entire stack, including transparent intermediate layers.
    internal static CssColor Compose(Span<double> items, ColorLayerMode mode)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryColorMix(items, 40 + (int)mode))
        {
            return CssColor.FromSrgb(items[0], items[1], items[2], items[3]);
        }
#endif

        Rgb backdrop = default;
        double alpha = 0;
        for (int i = items.Length - 4; i >= 0; i -= 4)
        {
            double a = items[i + 3];
            if (a == 0)
            {
                continue;
            }
            var source = new Rgb(items[i], items[i + 1], items[i + 2]);
            if (alpha == 0)
            {
                backdrop = source;
                alpha = a;
                continue;
            }

            var mix = Blend(mode, source, backdrop);
            double covered = alpha;
            double back = alpha * (1 - a);
            alpha = a + back;
            backdrop = new Rgb(
                Math.Clamp((a * (source.R * (1 - covered) + mix.R * covered) + backdrop.R * back) / alpha, 0, 1),
                Math.Clamp((a * (source.G * (1 - covered) + mix.G * covered) + backdrop.G * back) / alpha, 0, 1),
                Math.Clamp((a * (source.B * (1 - covered) + mix.B * covered) + backdrop.B * back) / alpha, 0, 1));
        }
        return CssColor.FromSrgb(backdrop.R, backdrop.G, backdrop.B, alpha);
    }

    // Compositing and Blending 1 §10.
    private static Rgb Blend(ColorLayerMode mode, Rgb source, Rgb backdrop) => mode switch
    {
        ColorLayerMode.Hue => source.SetSaturation(backdrop.Saturation).SetLuminosity(backdrop.Luminosity),
        ColorLayerMode.Saturation => backdrop.SetSaturation(source.Saturation).SetLuminosity(backdrop.Luminosity),
        ColorLayerMode.Color => source.SetLuminosity(backdrop.Luminosity),
        ColorLayerMode.Luminosity => backdrop.SetLuminosity(source.Luminosity),
        _ => new(Blend(mode, source.R, backdrop.R), Blend(mode, source.G, backdrop.G), Blend(mode, source.B, backdrop.B)),
    };

    private static double Blend(ColorLayerMode mode, double s, double d) => mode switch
    {
        ColorLayerMode.Normal => s,
        ColorLayerMode.Multiply => s * d,
        ColorLayerMode.Screen => s + d - s * d,
        ColorLayerMode.Overlay => d <= 0.5 ? 2 * s * d : 1 - 2 * (1 - s) * (1 - d),
        ColorLayerMode.Darken => Math.Min(s, d),
        ColorLayerMode.Lighten => Math.Max(s, d),
        ColorLayerMode.ColorDodge => d == 0 ? 0 : s == 1 ? 1 : Math.Min(1, d / (1 - s)),
        ColorLayerMode.ColorBurn => d == 1 ? 1 : s == 0 ? 0 : 1 - Math.Min(1, (1 - d) / s),
        ColorLayerMode.HardLight => s <= 0.5 ? 2 * s * d : 1 - 2 * (1 - s) * (1 - d),
        ColorLayerMode.SoftLight => s <= 0.5 ? d - (1 - 2 * s) * d * (1 - d)
            : d + (2 * s - 1) * ((d <= 0.25 ? ((16 * d - 12) * d + 4) * d : Math.Sqrt(d)) - d),
        ColorLayerMode.Difference => Math.Abs(s - d),
        ColorLayerMode.Exclusion => s + d - 2 * s * d,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    private readonly record struct Rgb(double R, double G, double B)
    {
        private double Min => Math.Min(R, Math.Min(G, B));
        private double Max => Math.Max(R, Math.Max(G, B));
        internal double Saturation => Max - Min;
        internal double Luminosity => 0.30 * R + 0.59 * G + 0.11 * B;

        internal Rgb SetSaturation(double target)
        {
            double low = Min;
            double span = Max - low;
            return span == 0 ? default : new(
                (R - low) / span * target, (G - low) / span * target, (B - low) / span * target);
        }

        internal Rgb SetLuminosity(double target)
        {
            double shift = target - Luminosity;
            var moved = new Rgb(R + shift, G + shift, B + shift);
            double low = moved.Min;
            double high = moved.Max;
            double scale = low < 0 ? target / (target - low) : high > 1 ? (1 - target) / (high - target) : 1;
            return new(target + (moved.R - target) * scale, target + (moved.G - target) * scale,
                target + (moved.B - target) * scale);
        }
    }
}
