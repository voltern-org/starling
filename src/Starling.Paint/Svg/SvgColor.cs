// SPDX-License-Identifier: Apache-2.0
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Css.Parser;
using Starling.Css.Values;

namespace Starling.Paint.Svg;

internal static class SvgColor
{
    public static bool TryParse(string? value, Color currentColor, out Color color, out bool isNone)
    {
        color = default;
        var text = value?.Trim();
        isNone = string.Equals(text, "none", StringComparison.OrdinalIgnoreCase);
        if (isNone || string.IsNullOrEmpty(text))
        {
            return isNone;
        }

        if (text.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
        {
            color = currentColor;
            return true;
        }

        // SVG 2 §13.2 uses the same <color> syntax as CSS, including paint server fallbacks.
        if (!NamedColors.TryGet(text, out var parsed)
            && !(text.StartsWith('#') && ColorParser.TryParseHex(text[1..], out parsed)))
        {
            if (CssValueParser.Parse(new CssParser(text).ParseComponentValueList()) is not CssColor function)
            {
                return false;
            }

            parsed = function;
        }

        color = Color.FromPixel(new Rgba32(parsed.R, parsed.G, parsed.B, parsed.A));
        return true;
    }
}
