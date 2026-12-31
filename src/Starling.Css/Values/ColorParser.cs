using System.Buffers;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

/// <summary>
/// Parses CSS Color 4 through 6 color functions.
/// Accepts both legacy comma-separated and modern whitespace-separated syntaxes.
/// </summary>
public static partial class ColorParser
{
    public static bool TryParseFunction(string name, IReadOnlyList<CssComponentValue> raw, out CssColor color)
    {
        color = CssColor.Transparent;
        var lower = name.ToLowerInvariant();

        if (lower is "color-layers" or "contrast-color")
        {
            if (TryParseComposition(lower, raw, out var composition) && composition.Compute() is CssColor result)
            {
                color = result;
                return true;
            }
            return false;
        }

        if (StartsWithFrom(raw))
        {
            if (TryParseRelative(lower, raw, out var expression) && expression.Compute() is CssColor concrete)
            {
                color = concrete;
                return true;
            }
            return false;
        }

        if (lower == "color-mix")
        {
            return TryParseColorMix(raw, out color);
        }
        if (!TryReadAbsolute(lower, raw, out var absolute) || absolute.NeedsContext)
        {
            return false;
        }

        color = absolute.Compute();
        return true;
    }

    private static bool TryColorSpace(string name, ComponentValues input, ref int position, out ColorSpace space, out string channels)
    {
        space = default;
        channels = string.Empty;
        switch (name)
        {
            case "rgb": space = ColorSpace.Srgb; channels = "rgb"; break;
            case "hsl": space = ColorSpace.Hsl; channels = "hsl"; break;
            case "hwb": space = ColorSpace.Hwb; channels = "hwb"; break;
            case "lab": space = ColorSpace.Lab; channels = "lab"; break;
            case "lch": space = ColorSpace.Lch; channels = "lch"; break;
            case "oklab": space = ColorSpace.Oklab; channels = "lab"; break;
            case "oklch": space = ColorSpace.Oklch; channels = "lch"; break;
            case "alpha": space = default; channels = string.Empty; break;
            case "color":
                if (Read(input, ref position) is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var colorSpace } }
                    || !TryParseSpace(colorSpace, out space))
                {
                    return false;
                }
                channels = space is ColorSpace.XyzD50 or ColorSpace.XyzD65 ? "xyz" : "rgb";
                break;
            default: return false;
        }
        return true;
    }

    internal static void NormalizeChannels(Span<double> values, string name, int percentages, bool absolute)
    {
        values[4] = percentages;
#if STARLING_BLOOD_ENGINE
        int operation = name switch
        {
            "rgb" => 30,
            "hsl" => 31,
            "hwb" => 32,
            "lab" => 33,
            "lch" => 34,
            "oklab" => 35,
            "oklch" => 36,
            "color" => 37,
            "alpha" => 38,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
        if (Starling.Codecs.BloodNative.TryColorMix(values, absolute ? operation + 40 : operation))
        {
            return;
        }
#endif

        static double Hue(double value)
            => double.IsNaN(value) ? value : double.IsFinite(value) ? value - 360 * Math.Floor(value / 360) : 0;
        bool first = (percentages & 1) != 0;
        bool second = (percentages & 2) != 0;
        bool third = (percentages & 4) != 0;
        switch (name)
        {
            case "rgb":
                values[0] /= first ? 100 : 255;
                values[1] /= second ? 100 : 255;
                values[2] /= third ? 100 : 255;
                if (absolute)
                {
                    values[0] = Math.Clamp(values[0], 0, 1);
                    values[1] = Math.Clamp(values[1], 0, 1);
                    values[2] = Math.Clamp(values[2], 0, 1);
                }
                break;
            case "hsl" or "hwb":
                values[0] = Hue(values[0]);
                values[1] /= 100;
                values[2] /= 100;
                if (absolute && name == "hsl")
                {
                    values[1] = Math.Max(0, values[1]);
                }
                break;
            case "lab" or "lch" or "oklab" or "oklch":
                bool ok = name is "oklab" or "oklch";
                values[0] = Math.Clamp(values[0] / (first && ok ? 100 : 1), 0, ok ? 1 : 100);
                if (name is "lch" or "oklch")
                {
                    values[1] = Math.Max(0, values[1] * (second ? ok ? 0.004 : 1.5 : 1));
                    values[2] = Hue(values[2]);
                }
                else
                {
                    double scale = ok ? 0.004 : 1.25;
                    values[1] *= second ? scale : 1;
                    values[2] *= third ? scale : 1;
                }
                break;
            case "color":
                values[0] /= first ? 100 : 1;
                values[1] /= second ? 100 : 1;
                values[2] /= third ? 100 : 1;
                break;
        }
        values[3] = Math.Clamp(values[3] / ((percentages & 8) != 0 ? 100 : 1), 0, 1);
    }

    private static bool TryParseSpace(string name, out ColorSpace space)
    {
        switch (name.ToLowerInvariant())
        {
            case "srgb": space = ColorSpace.Srgb; return true;
            case "srgb-linear": space = ColorSpace.SrgbLinear; return true;
            case "display-p3": space = ColorSpace.DisplayP3; return true;
            case "display-p3-linear": space = ColorSpace.DisplayP3Linear; return true;
            case "a98-rgb": space = ColorSpace.A98Rgb; return true;
            case "rec2020": space = ColorSpace.Rec2020; return true;
            case "prophoto-rgb": space = ColorSpace.ProphotoRgb; return true;
            case "xyz" or "xyz-d65": space = ColorSpace.XyzD65; return true;
            case "xyz-d50": space = ColorSpace.XyzD50; return true;
            default: space = ColorSpace.Srgb; return false;
        }
    }

    private static (double, double, double) XyzToSpace(ColorSpace space, double x, double y, double z)
    {
        switch (space)
        {
            case ColorSpace.Srgb:
                var (r, g, b) = ColorConversion.XyzD65ToSrgb(x, y, z);
                return (r, g, b);
            case ColorSpace.SrgbLinear:
                var (lr, lg, lb) = ColorConversion.XyzD65ToLinearSrgb(x, y, z);
                return (lr, lg, lb);
            case ColorSpace.XyzD50:
                return ColorConversion.XyzD65ToXyzD50(x, y, z);
            case ColorSpace.DisplayP3:
            case ColorSpace.DisplayP3Linear:
            case ColorSpace.A98Rgb:
            case ColorSpace.Rec2020:
            case ColorSpace.ProphotoRgb:
                return ColorConversion.XyzD65ToWideRgb(space, x, y, z);
            case ColorSpace.Oklab:
                var (oL, oa, ob) = ColorConversion.XyzD65ToOklab(x, y, z);
                return (oL, oa, ob);
            case ColorSpace.Oklch:
                var (oL2, oa2, ob2) = ColorConversion.XyzD65ToOklab(x, y, z);
                var oc = Math.Sqrt(oa2 * oa2 + ob2 * ob2);
                var oh = Math.Atan2(ob2, oa2) * 180.0 / Math.PI;
                if (oh < 0)
                {
                    oh += 360;
                }

                return (oL2, oc, oh);
            case ColorSpace.Lab:
                var (x50, y50, z50) = ColorConversion.XyzD65ToXyzD50(x, y, z);
                var (lL, la, lb2) = ColorConversion.XyzD50ToLab(x50, y50, z50);
                return (lL, la, lb2);
            case ColorSpace.Lch:
                var (x51, y51, z51) = ColorConversion.XyzD65ToXyzD50(x, y, z);
                var (lL2, la2, lb3) = ColorConversion.XyzD50ToLab(x51, y51, z51);
                var lc = Math.Sqrt(la2 * la2 + lb3 * lb3);
                var lh = Math.Atan2(lb3, la2) * 180.0 / Math.PI;
                if (lh < 0)
                {
                    lh += 360;
                }

                return (lL2, lc, lh);
            case ColorSpace.Hsl:
                var (sr, sg, sb) = ColorConversion.XyzD65ToSrgb(x, y, z);
                return ColorConversion.SrgbToHsl(sr, sg, sb);
            case ColorSpace.Hwb:
                var (rr, gg, bb) = ColorConversion.XyzD65ToSrgb(x, y, z);
                var W = Math.Min(rr, Math.Min(gg, bb));
                var B = 1 - Math.Max(rr, Math.Max(gg, bb));
                // Derive HWB hue from chromaticity. HSL rotates its hue
                // when lightness lies outside [0,1], but HWB does not.
                double range = 1 - B - W;
                var (hh, _, _) = range == 0 ? (0, 0, 0)
                    : ColorConversion.SrgbToHsl((rr - W) / range, (gg - W) / range, (bb - W) / range);
                return (hh, W, B);
            default:
                return (x, y, z);
        }
    }

    // ---------- hex parsing ----------

    public static bool TryParseHex(string text, out CssColor color)
        => TryParseHex(text.AsSpan(), out color);

    internal static bool TryParseHex(ReadOnlySpan<char> text, out CssColor color)
    {
        color = CssColor.Transparent;
        if (text.Length is not (3 or 4 or 6 or 8))
        {
            return false;
        }

        Span<byte> rgba = stackalloc byte[4];
        rgba[3] = byte.MaxValue;
        if (text.Length <= 4)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char digit = text[i];
                if (!char.IsAsciiHexDigit(digit))
                {
                    return false;
                }

                // Short notation repeats each digit in both halves of the byte.
                rgba[i] = (byte)(Uri.FromHex(digit) * 0x11);
            }
        }
        else if (Convert.FromHexString(text, rgba, out _, out _) != OperationStatus.Done)
        {
            return false;
        }

        color = new CssColor(rgba[0], rgba[1], rgba[2], rgba[3]);
        return true;
    }
}
