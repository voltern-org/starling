// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Css.Values;

/// <summary>The used colors of the CSS Color 4 §6.2 system color keywords in
/// the light color scheme. A deprecated keyword takes the color of the
/// keyword that CSS Color 4 Appendix A maps it to.</summary>
public static class SystemColors
{
    private static readonly CssColor AccentColor = new(0, 117, 255);
    private static readonly CssColor ButtonBorder = new(118, 118, 118);
    private static readonly CssColor ButtonFace = new(239, 239, 239);
    private static readonly CssColor Canvas = new(255, 255, 255);
    private static readonly CssColor CanvasText = new(0, 0, 0);
    private static readonly CssColor GrayText = new(128, 128, 128);

    private static readonly FrozenDictionary<string, CssColor> Colors = new Dictionary<string, CssColor>
    {
        ["accentcolor"] = AccentColor,
        ["accentcolortext"] = new(255, 255, 255),
        ["activetext"] = new(255, 0, 0),
        ["buttonborder"] = ButtonBorder,
        ["buttonface"] = ButtonFace,
        ["buttontext"] = CanvasText,
        ["canvas"] = Canvas,
        ["canvastext"] = CanvasText,
        ["field"] = Canvas,
        ["fieldtext"] = CanvasText,
        ["graytext"] = GrayText,
        ["highlight"] = new(181, 213, 255),
        ["highlighttext"] = CanvasText,
        ["linktext"] = new(0, 0, 238),
        ["mark"] = new(255, 255, 0),
        ["marktext"] = CanvasText,
        ["selecteditem"] = new(25, 103, 210),
        ["selecteditemtext"] = new(255, 255, 255),
        ["visitedtext"] = new(85, 26, 139),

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

    /// <summary>The used color of the system color <paramref name="keyword"/>.</summary>
    public static bool TryGet(string keyword, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CssColor? color)
        => Colors.TryGetValue(keyword, out color);
}
