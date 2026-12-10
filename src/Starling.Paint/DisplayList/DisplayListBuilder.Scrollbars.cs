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
            || ScrollbarStyle.ForElement(style) is not { } bar)
        {
            return;
        }

        var frameX = state.OriginX + box.Frame.X;
        var frameY = state.OriginY + box.Frame.Y;
        var (scrollport, radii) = OverflowClipShape.Of(box, style, frameX, frameY);
        var geometry = ScrollbarGeometry.Of(scrollport, scroll, bar);
        if (geometry is { Horizontal: null, Vertical: null })
        {
            return;
        }

        var start = list.Items.Count;
        list.Add(new PushClip(scrollport, radii));
        EmitBars(list, geometry, bar, state.Current, state.Cull);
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
    /// or the body's when the root's is visible. [Spec] CSS
    /// Scrollbars 1 §2 and §3: the root element's scrollbar-color and scrollbar-width apply to
    /// the viewport, and the body's do not.
    /// </summary>
    private void EmitViewportScrollbars(Box root, DisplayList list, Rect canvas, Rect? cull, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (OverlayScrollbars is not { } store || EffectiveStyle(root, styleOverride) is not { } rootStyle)
        {
            return;
        }

        var overflowStyle = rootStyle;
        if (IsVisible(rootStyle.Get(PropertyId.OverflowX)) && IsVisible(rootStyle.Get(PropertyId.OverflowY))
            && root.Element is { LocalName: "html" } && FindBodyBox(root) is { } body && EffectiveStyle(body, styleOverride) is { } bodyStyle)
        {
            overflowStyle = bodyStyle;
        }

        if (ScrollbarStyle.ForViewport(rootStyle, overflowStyle) is { } bar)
        {
            EmitBars(list, ScrollbarGeometry.Of(canvas, store.Root, bar), bar, Matrix2D.Identity, cull);
        }
    }

    private static void EmitBars(DisplayList list, ScrollbarGeometry geometry, ScrollbarStyle bar, Matrix2D current, Rect? cull)
    {
        EmitBar(list, geometry.Vertical, bar.TrackColor(bar.Axes.Vertical), bar, current, cull);
        EmitBar(list, geometry.Horizontal, bar.TrackColor(bar.Axes.Horizontal), bar, current, cull);
    }

    private static void EmitBar(DisplayList list, ScrollbarGeometry.Bar? geometry, CssColor? track, ScrollbarStyle bar, Matrix2D current, Rect? cull)
    {
        if (geometry is not { } bars)
        {
            return;
        }

        var radius = bar.ThicknessPx / 2;
        var radii = CornerRadii.Uniform(radius, radius, radius, radius);
        if (track is { } trackColor)
        {
            Emit(list, new FillRoundedRect(bars.Track, radii, trackColor), bars.Track, current, cull);
        }

        if (bars.Thumb is { } thumb)
        {
            Emit(list, new FillRoundedRect(thumb, radii, bar.ThumbColor), thumb, current, cull);
        }
    }

    private static bool IsVisible(CssValue? overflow)
        => overflow is CssKeyword { Name: var name } && name.Equals("visible", StringComparison.OrdinalIgnoreCase);
}
