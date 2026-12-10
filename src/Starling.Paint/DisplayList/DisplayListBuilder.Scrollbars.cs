// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Scroll;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    /// <summary>
    /// The scroll store whose scroll containers, and whose document scroller, paint overlay
    /// scrollbars. Null paints none.
    /// </summary>
    internal ScrollStateStore? OverlayScrollbars { get; init; }

    /// <summary>
    /// Paints the scrollbars of the scroll container <paramref name="box"/>, which receives
    /// <paramref name="state"/>, inside its padding box and inner border radii.
    /// </summary>
    private void EmitOverflowControls(Box box, DisplayList list, PaintState state, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (OverlayScrollbars is not { } store || box.Element is not { } element
            || EffectiveStyle(box, styleOverride) is not { } style || !IsSelfVisible(box, styleOverride)
            || element.ParentNode is Document
            || !store.TryGet(element, out var scroll)
            || !ScrollbarStyle.TryResolve(style, out var bar))
        {
            return;
        }

        var frameX = state.OriginX + box.Frame.X;
        var frameY = state.OriginY + box.Frame.Y;
        var (scrollport, radii) = OverflowClipShape.Of(box, style, frameX, frameY);
        var showsX = ShowsBar(style.Get(PropertyId.OverflowX), scroll.RangeX);
        var showsY = ShowsBar(style.Get(PropertyId.OverflowY), scroll.RangeY);
        if (!showsX && !showsY)
        {
            return;
        }

        var start = list.Items.Count;
        list.Add(new PushClip(scrollport, radii));
        EmitBars(list, scrollport, scroll, showsX, showsY, bar, state.Current, state.Cull);
        if (list.Items.Count == start + 1)
        {
            list.TruncateTo(start);
            return;
        }

        list.Add(PopClip.Instance);
    }

    /// <summary>
    /// Paints the viewport's scrollbars against <paramref name="canvas"/>, the viewport in page
    /// coordinates. [Spec] CSS Overflow 3 §3.3: the viewport takes the root element's overflow,
    /// or the body's when the root's is visible, and visible there means auto. [Spec] CSS
    /// Scrollbars 1 §2 and §3: the root element's scrollbar-color and scrollbar-width apply to
    /// the viewport, and the body's do not.
    /// </summary>
    private void EmitViewportScrollbars(Box root, DisplayList list, Rect canvas, Rect? cull, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (OverlayScrollbars is not { } store || EffectiveStyle(root, styleOverride) is not { } rootStyle
            || !ScrollbarStyle.TryResolve(rootStyle, out var bar))
        {
            return;
        }

        var overflowStyle = rootStyle;
        if (IsVisible(rootStyle.Get(PropertyId.OverflowX)) && IsVisible(rootStyle.Get(PropertyId.OverflowY))
            && root.Element is { LocalName: "html" } && FindBodyBox(root) is { } body && EffectiveStyle(body, styleOverride) is { } bodyStyle)
        {
            overflowStyle = bodyStyle;
        }

        var scroll = store.Root;
        var showsX = ShowsViewportBar(overflowStyle.Get(PropertyId.OverflowX), scroll.RangeX);
        var showsY = ShowsViewportBar(overflowStyle.Get(PropertyId.OverflowY), scroll.RangeY);
        if (showsX || showsY)
        {
            EmitBars(list, canvas, scroll, showsX, showsY, bar, Matrix2D.Identity, cull);
        }
    }

    private static void EmitBars(DisplayList list, Rect scrollport, ScrollState scroll, bool showsX, bool showsY, ScrollbarStyle bar,
        Matrix2D current, Rect? cull)
    {
        var vertical = showsY ? ScrollbarGeometry.Create(ScrollAxis.Vertical, scrollport, scroll.RangeY, scroll.OffsetY, bar.ThicknessPx, showsX) : null;
        var horizontal = showsX ? ScrollbarGeometry.Create(ScrollAxis.Horizontal, scrollport, scroll.RangeX, scroll.OffsetX, bar.ThicknessPx, showsY) : null;

        // A bar takes the corner only when the other bar paints. When neither fits beside the
        // other, the vertical bar is tried alone first.
        if (showsY && horizontal is null)
        {
            vertical = ScrollbarGeometry.Create(ScrollAxis.Vertical, scrollport, scroll.RangeY, scroll.OffsetY, bar.ThicknessPx, otherAxisShown: false);
        }

        if (showsX && vertical is null)
        {
            horizontal = ScrollbarGeometry.Create(ScrollAxis.Horizontal, scrollport, scroll.RangeX, scroll.OffsetX, bar.ThicknessPx, otherAxisShown: false);
        }

        EmitBar(list, vertical, bar, current, cull);
        EmitBar(list, horizontal, bar, current, cull);
    }

    private static void EmitBar(DisplayList list, ScrollbarGeometry? geometry, ScrollbarStyle bar, Matrix2D current, Rect? cull)
    {
        if (geometry is not { } bars)
        {
            return;
        }

        var radius = bar.ThicknessPx / 2;
        var radii = CornerRadii.Uniform(radius, radius, radius, radius);
        if (bar.TrackColor is { } track)
        {
            Emit(list, new FillRoundedRect(bars.Track, radii, track), bars.Track, current, cull);
        }

        Emit(list, new FillRoundedRect(bars.Thumb, radii, bar.ThumbColor), bars.Thumb, current, cull);
    }

    // CSS Overflow 3 §3.1: auto shows the scrolling mechanism only when there is overflow, and
    // hidden and clip show none.
    private static bool ShowsBar(CssValue? overflow, ScrollRange range)
        => range.Length > 0 && overflow is CssKeyword { Name: var name }
           && (name.Equals("auto", StringComparison.OrdinalIgnoreCase) || name.Equals("scroll", StringComparison.OrdinalIgnoreCase));

    private static bool ShowsViewportBar(CssValue? overflow, ScrollRange range)
        => ShowsBar(overflow, range) || (range.Length > 0 && IsVisible(overflow));

    private static bool IsVisible(CssValue? overflow)
        => overflow is CssKeyword { Name: var name } && name.Equals("visible", StringComparison.OrdinalIgnoreCase);
}
