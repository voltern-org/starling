// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Scroll;

namespace Starling.Paint.DisplayList;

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

    /// <summary>The default thumb, visible on light and dark pages, with a faint track only on an axis whose overflow is <c>scroll</c>.</summary>
    private sealed record AutoColor : ScrollbarColor;

    public sealed record Custom(CssColor Thumb, CssColor Track) : ScrollbarColor;
}

/// <summary>The physical side of a scroller that its vertical bar runs along.</summary>
internal enum ScrollbarSide
{
    Right = 0,
    Left,
}

/// <summary>
/// How one scroller shows its overlay scrollbars: the <c>scrollbar-width</c> and
/// <c>scrollbar-color</c> it resolves, when each axis shows a bar, and the side of the vertical bar.
/// </summary>
public sealed record ScrollbarStyle
{
    /// <summary>Thumb thickness in CSS px for <see cref="ScrollbarThickness.Auto"/>.</summary>
    public const double AutoThickness = 6;

    /// <summary>Thumb thickness in CSS px for <see cref="ScrollbarThickness.Thin"/>.</summary>
    public const double ThinThickness = 4;

    private static readonly CssColor s_defaultThumb = new(128, 128, 128, 180);

    // Fainter than the thumb, so a thumb over it stays visible.
    private static readonly CssColor s_defaultTrack = new(128, 128, 128, 48);
    private static readonly CssColor s_darkThumb = new(218, 218, 218, 180);
    private static readonly CssColor s_darkTrack = new(218, 218, 218, 48);
    private readonly bool _dark;

    private ScrollbarStyle(ScrollbarThickness thickness, ScrollbarColor color, ScrollbarAxes axes, ScrollbarSide verticalSide, bool dark)
    {
        Thickness = thickness;
        Color = color;
        Axes = axes;
        VerticalSide = verticalSide;
        _dark = dark;
    }

    public ScrollbarThickness Thickness { get; }

    public ScrollbarColor Color { get; }

    internal ScrollbarAxes Axes { get; }

    internal ScrollbarSide VerticalSide { get; }

    /// <summary>The thumb and track thickness in CSS px.</summary>
    public double ThicknessPx => Thickness is ScrollbarThickness.Thin ? ThinThickness : AutoThickness;

    public CssColor ThumbColor => Color is ScrollbarColor.Custom custom ? custom.Thumb : _dark ? s_darkThumb : s_defaultThumb;

    /// <summary>Whether the track of the horizontal bar paints, when that bar shows.</summary>
    public bool PaintsHorizontalTrack => TrackColor(Axes.Horizontal) is not null;

    /// <summary>Whether the track of the vertical bar paints, when that bar shows.</summary>
    public bool PaintsVerticalTrack => TrackColor(Axes.Vertical) is not null;

    /// <summary>
    /// The bars of the scroll container whose style is <paramref name="style"/>. Null when it shows
    /// none. [Spec] CSS Overflow 3 §4.2 leaves the side of a scrollbar to the user agent; the
    /// vertical bar of a box with <c>direction: rtl</c> in a horizontal writing mode runs along
    /// its left edge.
    /// </summary>
    public static ScrollbarStyle? ForElement(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        var rtl = style.Get(PropertyId.Direction) is CssKeyword { Name: var direction }
            && direction.Equals("rtl", StringComparison.OrdinalIgnoreCase);
        var horizontal = style.Get(PropertyId.WritingMode) is not CssKeyword { Name: var mode }
            || mode.Equals("horizontal-tb", StringComparison.OrdinalIgnoreCase);
        var axes = ScrollbarAxes.Of(style.Get(PropertyId.OverflowX), style.Get(PropertyId.OverflowY));
        return Resolve(style, axes, rtl && horizontal ? ScrollbarSide.Left : ScrollbarSide.Right);
    }

    /// <summary>
    /// The bars of the viewport, whose <c>scrollbar-width</c> and <c>scrollbar-color</c> come from
    /// <paramref name="rootStyle"/> and whose overflow is <paramref name="overflow"/>, the value layout
    /// resolved for the viewport. Null when it shows none.
    /// </summary>
    public static ScrollbarStyle? ForViewport(ComputedStyle rootStyle, ViewportOverflow overflow)
    {
        ArgumentNullException.ThrowIfNull(rootStyle);
        return Resolve(rootStyle, new ScrollbarAxes(ViewportVisibility(overflow.X), ViewportVisibility(overflow.Y)), ScrollbarSide.Right);
    }

    /// <summary>The track colour of an axis that shows its bar as <paramref name="visibility"/> says,
    /// or null when the track paints nothing.</summary>
    internal CssColor? TrackColor(ScrollbarVisibility visibility) => Color switch
    {
        ScrollbarColor.Custom custom => custom.Track,
        _ when visibility is ScrollbarVisibility.Always => _dark ? s_darkTrack : s_defaultTrack,
        _ => null,
    };

    private static ScrollbarVisibility ViewportVisibility(ViewportOverflowValue overflow) => overflow switch
    {
        ViewportOverflowValue.Scroll => ScrollbarVisibility.Always,
        ViewportOverflowValue.Hidden => ScrollbarVisibility.Never,
        _ => ScrollbarVisibility.WhenScrollable,
    };

    // [Spec] CSS Scrollbars 1 §2 and §3: the first scrollbar-color colour paints the thumb and the
    // second the track; scrollbar-width: none shows no bar.
    private static ScrollbarStyle? Resolve(ComputedStyle style, ScrollbarAxes axes, ScrollbarSide verticalSide)
    {
        if (axes == ScrollbarAxes.None)
        {
            return null;
        }

        var thickness = ScrollbarThickness.Auto;
        if (style.Get(PropertyId.ScrollbarWidth) is CssKeyword { Name: var width })
        {
            if (width.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return null;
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

        return new ScrollbarStyle(thickness, color, axes, verticalSide, style.UsesDarkColorScheme);
    }

    private static CssColor? ColorOf(ComputedStyle style, CssValue value) => value switch
    {
        CssColor color => color,
        CssKeyword { Name: var name } when name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase) => style.GetColor(PropertyId.Color),
        _ => null,
    };
}

/// <summary>
/// Where the overlay scrollbars of one scroller paint, in CSS px, in the coordinates its scrollport
/// is given in: viewport coordinates before transforms for a hit test, page coordinates for paint.
/// The horizontal bar runs along the bottom edge and the vertical bar along the side
/// <see cref="ScrollbarStyle"/> resolves. When both show, neither track enters the corner between them.
/// </summary>
public readonly record struct ScrollbarGeometry
{
    /// <summary>Gap in CSS px between a bar and the scrollport edges.</summary>
    public const double Inset = 2;

    /// <summary>The shortest thumb, and the shortest track, in CSS px.</summary>
    public const double MinThumbLength = 16;

    private ScrollbarGeometry(Bar? horizontal, Bar? vertical)
    {
        Horizontal = horizontal;
        Vertical = vertical;
    }

    /// <summary>The bar that scrolls the x axis, or null when none shows.</summary>
    public Bar? Horizontal { get; }

    /// <summary>The bar that scrolls the y axis, or null when none shows.</summary>
    public Bar? Vertical { get; }

    /// <summary>
    /// The bars of a scroller whose scrollport is <paramref name="scrollport"/>, with the ranges and
    /// offsets of <paramref name="scroll"/>, shown as <paramref name="style"/> says. An axis shows a
    /// bar when its overflow shows one at its range and its track is at least
    /// <see cref="MinThumbLength"/> long; its thumb shows only when its range is greater than 0. No
    /// bar shows when an input is not finite.
    /// </summary>
    public static ScrollbarGeometry Of(Rect scrollport, ScrollState scroll, ScrollbarStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (!double.IsFinite(scrollport.X) || !double.IsFinite(scrollport.Y) || !double.IsFinite(scrollport.Width)
            || !double.IsFinite(scrollport.Height) || !double.IsFinite(scroll.RangeX.Length) || !double.IsFinite(scroll.RangeY.Length)
            || !double.IsFinite(scroll.OffsetX) || !double.IsFinite(scroll.OffsetY))
        {
            return default;
        }

        var showsX = style.Axes.PaintsX(scroll.RangeX);
        var showsY = style.Axes.PaintsY(scroll.RangeY);
        var vertical = showsY ? VerticalBar(scrollport, scroll, style, corner: showsX) : null;
        var horizontal = showsX ? HorizontalBar(scrollport, scroll, style, corner: showsY) : null;

        // A bar leaves the corner only when the other bar shows. When neither fits beside the
        // other, the vertical bar is tried alone first.
        if (showsY && horizontal is null)
        {
            vertical = VerticalBar(scrollport, scroll, style, corner: false);
        }

        if (showsX && vertical is null)
        {
            horizontal = HorizontalBar(scrollport, scroll, style, corner: false);
        }

        return new ScrollbarGeometry(horizontal, vertical);
    }

    private static Bar? VerticalBar(Rect scrollport, ScrollState scroll, ScrollbarStyle style, bool corner)
    {
        var thickness = style.ThicknessPx;
        var left = style.VerticalSide is ScrollbarSide.Left;
        var x = left ? scrollport.X + Inset : scrollport.Right - Inset - thickness;
        var stripX = left ? scrollport.X : scrollport.Right - StripThickness(thickness);
        return Span(scrollport.Height, scrollport.Width, thickness, corner, scroll.RangeY, scroll.OffsetY) is (var trackStart, var trackLength, var thumb)
            ? new Bar(new Rect(x, scrollport.Y + trackStart, thickness, trackLength),
                thumb is (var thumbStart, var thumbLength) ? new Rect(x, scrollport.Y + thumbStart, thickness, thumbLength) : null,
                new Rect(stripX, scrollport.Y + trackStart, StripThickness(thickness), trackLength))
            : null;
    }

    private static Bar? HorizontalBar(Rect scrollport, ScrollState scroll, ScrollbarStyle style, bool corner)
    {
        var thickness = style.ThicknessPx;
        var y = scrollport.Bottom - Inset - thickness;
        var cornerAtStart = corner && style.VerticalSide is ScrollbarSide.Left;
        var shift = cornerAtStart ? thickness + Inset : 0;
        return Span(scrollport.Width, scrollport.Height, thickness, corner, scroll.RangeX, scroll.OffsetX) is (var trackStart, var trackLength, var thumb)
            ? new Bar(new Rect(scrollport.X + shift + trackStart, y, trackLength, thickness),
                thumb is (var thumbStart, var thumbLength) ? new Rect(scrollport.X + shift + thumbStart, y, thumbLength, thickness) : null,
                new Rect(scrollport.X + shift + trackStart, scrollport.Bottom - StripThickness(thickness), trackLength, StripThickness(thickness)))
            : null;
    }

    // From the scrollport edge to the inner edge of the track, so a pointer can hit a thin thumb.
    private static double StripThickness(double thickness) => thickness + (2 * Inset);

    // The track and thumb along one axis, from the scrollport's start edge before any corner shift.
    private static (double TrackStart, double TrackLength, (double Start, double Length)? Thumb)? Span(
        double portLength, double crossLength, double thickness, bool corner, ScrollRange range, double offset)
    {
        var trackLength = portLength - (2 * Inset) - (corner ? thickness + Inset : 0);
        if (trackLength < MinThumbLength || crossLength < thickness + (2 * Inset))
        {
            return null;
        }

        if (range.Length <= 0)
        {
            return (Inset, trackLength, null);
        }

        var thumbLength = Math.Clamp(trackLength * portLength / (portLength + range.Length), MinThumbLength, trackLength);
        var progress = Math.Clamp((offset - range.Min) / range.Length, 0, 1);
        return (Inset, trackLength, (Inset + (progress * (trackLength - thumbLength)), thumbLength));
    }

    /// <summary>One bar. The thumb, when present, lies inside the track.</summary>
    public readonly record struct Bar
    {
        internal Bar(Rect track, Rect? thumb, Rect hitArea)
        {
            Track = track;
            Thumb = thumb;
            HitArea = hitArea;
        }

        public Rect Track { get; }

        /// <summary>Null when the axis has no scroll range.</summary>
        public Rect? Thumb { get; }

        /// <summary>Where a pointer hits the bar: the track's extent along the axis, and across it the strip from
        /// the scrollport edge to the inner edge of the track, both insets included.</summary>
        public Rect HitArea { get; }
    }
}
