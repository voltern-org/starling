// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Inline;
using Starling.Layout.Scroll;

namespace Starling.Engine;

/// <summary>
/// A point in the unscrolled layout, in CSS px from the initial containing
/// block: every scroll offset is zero and sticky shifts apply. The offset
/// metrics measure in this space because scrolling does not change them.
/// </summary>
internal readonly record struct LayoutPoint(double X, double Y);

/// <summary>What a held layout read besides the DOM: the script animation change count, the frame time while
/// anything animates, and the versions of the page's images and web fonts. An image that loads or fails, or a font
/// that arrives, changes the boxes without a DOM mutation. <paramref name="Frame"/> is the default for a page.</summary>
internal readonly record struct HeldLayoutInputs(int ScriptChangeVersion, double? TimeMs, int ImageVersion, int FontVersion, FrameLayoutInputs Frame = default);

/// <summary>What the held layout of a frame's document read besides the DOM, its images and its fonts: the
/// frame's viewport, its preferred color scheme and the style sheets that have arrived.</summary>
internal readonly record struct FrameLayoutInputs(int Width, int Height, int StyleSheetVersion, int LoadedCount, bool PrefersDark);

/// <summary>
/// Maps boxes of the laid-out tree to the coordinate spaces script reads:
/// <see cref="ViewportRect"/> for client rects and <see cref="LayoutPoint"/>
/// for offset metrics. Viewport maps go through
/// <see cref="BoxCoordinates.Map(Box, Box?, TransformInputs, ScrollStateStore?, bool)"/>, the rules paint and hit testing share,
/// with each box's current style, which is the one paint uses. The walks are
/// proportional to the box's depth and allocate nothing.
/// </summary>
/// <param name="scrollState">The scroll offsets and sticky shifts; null maps unscrolled.</param>
/// <param name="ignoreSticky">When true, sticky shifts do not move the mapped box.</param>
/// <param name="styleOf">The style each box's transforms are read from in
/// place of its own; null from it, or no function, reads the box's own.</param>
internal sealed class BoxGeometry(ScrollStateStore? scrollState, bool ignoreSticky,
    Func<Box, Starling.Css.Cascade.ComputedStyle?>? styleOf = null)
{
    private readonly TransformInputs _inputs = new(styleOf is null ? static b => b.Style : b => styleOf(b) ?? b.Style,
        scrollState is null ? null : scrollState.GetOffset);

    /// <summary>The map from <paramref name="box"/>'s border-box space to the
    /// viewport, through every transform, sticky shift and scroll offset that
    /// moves its painted pixels. Overflow does not clip.</summary>
    public BoxMap ToViewport(Box box) => BoxCoordinates.Map(box, ancestor: null, _inputs, scrollState, ignoreSticky);

    /// <summary>The map from <paramref name="box"/>'s border-box space to
    /// <paramref name="ancestor"/>'s, including the ancestor's scroll offset
    /// when it is in the box's containing block chain.</summary>
    public BoxMap ToAncestor(Box box, Box ancestor) => BoxCoordinates.Map(box, ancestor, _inputs, scrollState, ignoreSticky);

    /// <summary>The bounding box in the viewport of <paramref name="local"/>,
    /// a rect relative to the border-box origin of <paramref name="box"/>.</summary>
    public ViewportRect ToViewport(Box box, Rect local) => ToViewportRect(ToViewport(box).MapBounds(local));

    public static ViewportRect ToViewportRect(Rect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>The point at <paramref name="localX"/>, <paramref name="localY"/>
    /// from the border-box origin of <paramref name="box"/>, in the unscrolled
    /// and untransformed layout, with sticky shifts.</summary>
    public LayoutPoint ToLayout(Box box, double localX, double localY)
    {
        var sticky = scrollState is { HasStickyEntries: true } ? scrollState : null;
        for (var current = box; ;)
        {
            localX += current.Frame.X;
            localY += current.Frame.Y;
            if (sticky is not null && current.Element is { } element && BoxCoordinates.IsSticky(current.Style))
            {
                var (sx, sy) = sticky.GetStickyShift(element);
                localX += sx;
                localY += sy;
            }

            if (current.Parent is not { } parent)
            {
                return new LayoutPoint(localX, localY);
            }

            localX += parent.Border.Left + parent.Padding.Left;
            localY += parent.Border.Top + parent.Padding.Top;
            current = parent;
        }
    }

    /// <summary>
    /// Appends the border box of each fragment of <paramref name="box"/>,
    /// relative to its border-box origin: one per line for a
    /// <c>display: inline</c> box, else one per block fragment or the frame. An inline box with no
    /// rendered content appends one empty rect at its frame origin.
    /// </summary>
    public static void AppendFragments(Box box, List<Rect> fragments)
    {
        if (box is InlineBox inline && InlineBoxFragments.IsFragmented(inline, out var metrics))
        {
            var count = fragments.Count;
            InlineBoxFragments.CollectBorderBoxes(inline, metrics, fragments);
            if (fragments.Count == count)
            {
                fragments.Add(default);
            }

            return;
        }

        if (box.BlockFragments is { } blockFragments)
        {
            foreach (var fragment in blockFragments)
            {
                fragments.Add(fragment.BorderBox);
            }

            return;
        }

        fragments.Add(new Rect(0, 0, box.Frame.Width, box.Frame.Height));
    }
}
