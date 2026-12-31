// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Values;
using Starling.Html.Canvas;

namespace Starling.Html;

/// <summary>HTML §4.10.5.1.14, serialization of a color well control color.</summary>
public static class HtmlColorWell
{
    public static string Serialize(string value, bool alpha, bool displayP3)
    {
        CanvasCssSyntax.TryParsePaintColor(value, null, out var color);
        Span<double> rgba = stackalloc double[4];
        CanvasColors.ConvertColor(color, displayP3 ? PredefinedColorSpace.DisplayP3 : PredefinedColorSpace.Srgb, rgba);
        Normalize(rgba, alpha, displayP3);
        if (!displayP3 && !alpha)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"#{(byte)(rgba[0] * 255):x2}{(byte)(rgba[1] * 255):x2}{(byte)(rgba[2] * 255):x2}");
        }

        return ColorSerializer.Serialize(CssColor.FromComponents(displayP3 ? ColorSpace.DisplayP3 : ColorSpace.Srgb,
            rgba[0], rgba[1], rgba[2], rgba[3]));
    }

    private static void Normalize(Span<double> rgba, bool alpha, bool displayP3)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryHtmlInputColor(rgba, (alpha ? 1 : 0) | (displayP3 ? 2 : 0)))
        {
            return;
        }
#endif

        for (int i = 0; i < rgba.Length; i++)
        {
            double channel = double.IsFinite(rgba[i]) ? rgba[i] : 0;
            if (i == 3)
            {
                channel = alpha ? Math.Clamp(channel, 0, 1) : 1;
            }

            rgba[i] = displayP3 ? channel : Math.Floor(Math.Clamp(channel, 0, 1) * 255 + 0.5) / 255;
        }
    }
}
