// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Css.Properties;

namespace Starling.Css.Values;

/// <summary>CSS Color 4 §6.2 system colors for each supported color
/// scheme. Deprecated keywords use their Appendix A equivalents.</summary>
public static class SystemColors
{
    private readonly record struct Palette(CssColor Light, CssColor Dark)
    {
        public Palette(CssColor both) : this(both, both) { }
    }

    private static readonly CssColor White = new(255, 255, 255);
    private static readonly Palette ButtonBorder = new(new CssColor(118, 118, 118), White);
    private static readonly Palette ButtonFace = new(new CssColor(239, 239, 239), new CssColor(107, 107, 107));
    private static readonly Palette Canvas = new(White, new CssColor(18, 18, 18));
    private static readonly Palette CanvasText = new(CssColor.Black, White);
    internal static CssColor CanvasColor(bool dark) => dark ? Canvas.Dark : Canvas.Light;
    private static readonly Palette GrayText = new(new CssColor(128, 128, 128));

    private static readonly FrozenDictionary<string, Palette> Colors = new Dictionary<string, Palette>
    {
        ["accentcolor"] = new(new CssColor(0, 117, 255)),
        ["accentcolortext"] = new(White),
        ["activetext"] = new(new CssColor(255, 0, 0)),
        ["buttonborder"] = ButtonBorder,
        ["buttonface"] = ButtonFace,
        ["buttontext"] = CanvasText,
        ["canvas"] = Canvas,
        ["canvastext"] = CanvasText,
        ["field"] = new(White, new CssColor(59, 59, 59)),
        ["fieldtext"] = CanvasText,
        ["graytext"] = GrayText,
        ["highlight"] = new(new CssColor(181, 213, 255), new CssColor(179, 215, 255, 204)),
        ["highlighttext"] = new(CssColor.Black),
        ["linktext"] = new(new CssColor(0, 0, 238), new CssColor(158, 158, 255)),
        ["mark"] = new(new CssColor(255, 255, 0)),
        ["marktext"] = new(CssColor.Black),
        ["selecteditem"] = new(new CssColor(25, 103, 210), new CssColor(153, 200, 255)),
        ["selecteditemtext"] = new(White, new CssColor(59, 59, 59)),
        ["visitedtext"] = new(new CssColor(85, 26, 139), new CssColor(208, 173, 240)),

        ["activeborder"] = ButtonBorder,
        ["activecaption"] = Canvas,
        ["appworkspace"] = Canvas,
        ["background"] = Canvas,
        ["buttonhighlight"] = ButtonFace,
        ["buttonshadow"] = ButtonFace,
        ["captiontext"] = CanvasText,
        ["inactiveborder"] = ButtonBorder,
        ["inactivecaption"] = Canvas,
        ["inactivecaptiontext"] = GrayText,
        ["infobackground"] = Canvas,
        ["infotext"] = CanvasText,
        ["menu"] = Canvas,
        ["menutext"] = CanvasText,
        ["scrollbar"] = Canvas,
        ["threeddarkshadow"] = ButtonBorder,
        ["threedface"] = ButtonFace,
        ["threedhighlight"] = ButtonBorder,
        ["threedlightshadow"] = ButtonBorder,
        ["threedshadow"] = ButtonBorder,
        ["window"] = Canvas,
        ["windowframe"] = ButtonBorder,
        ["windowtext"] = CanvasText,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The light-scheme color of the system color <paramref name="keyword"/>.</summary>
    public static bool TryGet(string keyword, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CssColor? color)
        => TryGet(keyword, dark: false, out color);

    internal static bool TryGet(string keyword, bool dark, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CssColor? color)
    {
        if (Colors.TryGetValue(keyword, out var palette))
        {
            color = dark ? palette.Dark : palette.Light;
            return true;
        }
        color = null;
        return false;
    }

    // System color names are ordinary identifiers outside color positions.
    internal static bool AppliesTo(PropertyId property) => PropertyRegistry.IsColorProperty(property)
        || property is PropertyId.Fill or PropertyId.Stroke or PropertyId.BoxShadow or PropertyId.TextShadow
            or PropertyId.BackgroundImage or PropertyId.BorderImageSource or PropertyId.MaskImage or PropertyId.ListStyleImage
            or PropertyId.Filter or PropertyId.BackdropFilter or PropertyId.ScrollbarColor;

    // CSS Color Adjustment 1 §2. The preferred scheme wins when the
    // declaration supports both of the engine's available schemes.
    internal static bool UseDarkScheme(CssValue support, bool preferDark)
    {
        if (support is not CssValueList list)
        {
            return support is CssKeyword { Name: "dark" };
        }

        bool dark = false;
        foreach (var item in list.Values)
        {
            if (item is CssKeyword { Name: "dark" })
            {
                dark = true;
            }
            else if (!preferDark && item is CssKeyword { Name: "light" })
            {
                return false;
            }
        }
        return dark;
    }
}
