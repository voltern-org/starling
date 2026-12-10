// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Scroll;

namespace Starling.Paint.DisplayList;

/// <summary>Whether a frame paints scrollbars over its scroll containers and the viewport.</summary>
public enum ScrollbarMode
{
    None = 0,

    /// <summary>A thin thumb that takes no layout space and paints at rest on each axis that can scroll.</summary>
    Overlay,
}

/// <summary>The axis a scrollbar scrolls.</summary>
public enum ScrollAxis
{
    Horizontal = 0,
    Vertical,
}

/// <summary>The thickness <c>scrollbar-width</c> asks for. <c>none</c> shows no bar, so it has no case.</summary>
public enum ScrollbarThickness
{
    Auto = 0,
    Thin,
}

/// <summary>The colours <c>scrollbar-color</c> asks for.</summary>
public abstract record ScrollbarColor
{
    private ScrollbarColor()
    {
    }

    public static ScrollbarColor Auto { get; } = new AutoColor();

    /// <summary>The default thumb, visible on light and dark pages, with no track.</summary>
    private sealed record AutoColor : ScrollbarColor;

    public sealed record Custom(CssColor Thumb, CssColor Track) : ScrollbarColor;
}

/// <summary>The resolved <c>scrollbar-width</c> and <c>scrollbar-color</c> of a box that shows a bar.</summary>
public readonly record struct ScrollbarStyle
{
    /// <summary>Thumb thickness in CSS px for <see cref="ScrollbarThickness.Auto"/>.</summary>
    public const double AutoThickness = 6;

    /// <summary>Thumb thickness in CSS px for <see cref="ScrollbarThickness.Thin"/>.</summary>
    public const double ThinThickness = 4;

    private static readonly CssColor s_defaultThumb = new(128, 128, 128, 180);

    private readonly ScrollbarColor? _color;

    private ScrollbarStyle(ScrollbarThickness thickness, ScrollbarColor color)
    {
        Thickness = thickness;
        _color = color;
    }

    public ScrollbarThickness Thickness { get; }

    public ScrollbarColor Color => _color ?? ScrollbarColor.Auto;

    /// <summary>The thumb and track thickness in CSS px.</summary>
    public double ThicknessPx => Thickness is ScrollbarThickness.Thin ? ThinThickness : AutoThickness;

    public CssColor ThumbColor => Color is ScrollbarColor.Custom custom ? custom.Thumb : s_defaultThumb;

    /// <summary>The track colour, or null when the track paints nothing.</summary>
    public CssColor? TrackColor => Color is ScrollbarColor.Custom custom ? custom.Track : null;

    /// <summary>
    /// [Spec] CSS Scrollbars 1 §2 and §3: the first <c>scrollbar-color</c> colour paints the
    /// thumb and the second the track; <c>scrollbar-width: none</c> shows no bar, so this
    /// returns false for it.
    /// </summary>
    public static bool TryResolve(ComputedStyle style, out ScrollbarStyle resolved)
    {
        ArgumentNullException.ThrowIfNull(style);
        var thickness = ScrollbarThickness.Auto;
        if (style.Get(PropertyId.ScrollbarWidth) is CssKeyword { Name: var width })
        {
            if (width.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                resolved = default;
                return false;
            }

            if (width.Equals("thin", StringComparison.OrdinalIgnoreCase))
            {
                thickness = ScrollbarThickness.Thin;
            }
        }

        var color = ScrollbarColor.Auto;
        if (style.Get(PropertyId.ScrollbarColor) is CssValueList { Values: [var thumbValue, var trackValue] }
            && ColorOf(style, thumbValue) is { } thumb && ColorOf(style, trackValue) is { } track)
        {
            color = new ScrollbarColor.Custom(thumb, track);
        }

        resolved = new ScrollbarStyle(thickness, color);
        return true;
    }

    private static CssColor? ColorOf(ComputedStyle style, CssValue value) => value switch
    {
        CssColor color => color,
        CssKeyword { Name: var name } when name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase) => style.GetColor(PropertyId.Color),
        _ => null,
    };
}

/// <summary>
/// Where one overlay scrollbar paints, in CSS px, in the coordinates of its scrollport. The thumb
/// always lies inside the track.
/// </summary>
public readonly record struct ScrollbarGeometry
{
    /// <summary>Gap in CSS px between the bar and the scrollport edges.</summary>
    public const double Inset = 2;

    /// <summary>The shortest thumb in CSS px.</summary>
    public const double MinThumbLength = 16;

    private ScrollbarGeometry(ScrollAxis axis, Rect track, Rect thumb)
    {
        Axis = axis;
        Track = track;
        Thumb = thumb;
    }

    public ScrollAxis Axis { get; }

    public Rect Track { get; }

    public Rect Thumb { get; }

    /// <summary>
    /// The bar for <paramref name="axis"/> of a scroll container whose scrollport is
    /// <paramref name="scrollport"/>, with legal offsets <paramref name="range"/> and the
    /// current <paramref name="offset"/>. The vertical bar runs along the right edge and the
    /// horizontal bar along the bottom. With <paramref name="otherAxisShown"/>, the track
    /// stops short of the corner the other bar uses. Null when the axis cannot scroll or the
    /// track is shorter than <see cref="MinThumbLength"/> or an input is not finite.
    /// </summary>
    public static ScrollbarGeometry? Create(ScrollAxis axis, Rect scrollport, ScrollRange range, double offset, double thickness, bool otherAxisShown)
    {
        if (!double.IsFinite(range.Length) || !double.IsFinite(offset) || !double.IsFinite(thickness)
            || !double.IsFinite(scrollport.Width) || !double.IsFinite(scrollport.Height) || range.Length <= 0 || thickness <= 0)
        {
            return null;
        }

        var vertical = axis is ScrollAxis.Vertical;
        var portLength = vertical ? scrollport.Height : scrollport.Width;
        var crossLength = vertical ? scrollport.Width : scrollport.Height;
        var corner = otherAxisShown ? thickness + Inset : 0;
        var trackLength = portLength - (2 * Inset) - corner;
        if (trackLength < MinThumbLength || crossLength < thickness + (2 * Inset))
        {
            return null;
        }

        var thumbLength = Math.Clamp(trackLength * portLength / (portLength + range.Length), MinThumbLength, trackLength);
        var progress = Math.Clamp((offset - range.Min) / range.Length, 0, 1);
        var thumbStart = Inset + (progress * (trackLength - thumbLength));
        return vertical
            ? new ScrollbarGeometry(axis,
                new Rect(scrollport.Right - Inset - thickness, scrollport.Y + Inset, thickness, trackLength),
                new Rect(scrollport.Right - Inset - thickness, scrollport.Y + thumbStart, thickness, thumbLength))
            : new ScrollbarGeometry(axis,
                new Rect(scrollport.X + Inset, scrollport.Bottom - Inset - thickness, trackLength, thickness),
                new Rect(scrollport.X + thumbStart, scrollport.Bottom - Inset - thickness, thumbLength, thickness));
    }
}
