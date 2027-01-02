using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Compositor;

namespace Starling.Layout.Scroll;

/// <summary>
/// Post-layout measurement pass: records every scroll container's scrollport
/// (padding box) and scrollable overflow into the <see cref="ScrollStateStore"/>,
/// plus the root entry for the document scroller.
/// </summary>
/// <remarks>
/// <para>Scrollable overflow follows CSS Overflow 3 §2.2: the union of the
/// box's own padding box with the border boxes of in-flow and positioned
/// descendants, in the container's padding-box space — deep descendants and
/// positioned boxes included, not the direct-children guess the old panel
/// code used. Two scope cuts, both per the spec's shape:</para>
/// <list type="bullet">
///   <item>A descendant that establishes its own scroll container or
///   otherwise clips (<c>hidden</c>/<c>clip</c>) owns its inner overflow:
///   only its border box and the out-of-flow boxes whose containing block
///   is outside it leak out.</item>
///   <item>Top/left overhang (negative margins) is dropped: the scroll
///   origin is the padding-box corner, so content above/left of it is
///   unreachable in a left-to-right, top-to-bottom box and must not widen the scrolling area (CSSOM View
///   scrolling-area definition).</item>
/// </list>
/// <para>End padding goes around in-flow and floated content, including
/// its end margins. A positioned box or a deeper descendant can extend
/// the scrolling area farther with its own border edge.</para>
/// <para>A <c>position: fixed</c> descendant anchored to the viewport contributes
/// to no scrolling area. An out-of-flow descendant counts only in the
/// scrolling areas of the boxes on its containing-block chain: its parents
/// pass it up as an escapee until its containing block adds it, so a box
/// whose containing block sits outside a scroller adds nothing to it and
/// passes through the scroller to that containing block.</para>
/// <para>Runs after the position pass — positioned boxes get their frames
/// there, and the doc's overflow definition includes them, so measuring when
/// the block pass finishes a box would under-report.</para>
/// <para><b>Cost model.</b> Per-box classification is memoized on the box
/// (<see cref="Classify"/>), and each box caches its subtree extent relative
/// to its own frame origin (<see cref="Box.Box.ScrollExtentRight"/>). The
/// layout seams clear those caches chain-to-root for every box they actually
/// re-lay, so <see cref="MeasureScoped"/> — the incremental-relayout path —
/// recomputes only relaid subtrees and re-records only relaid scroll
/// containers. An animation tick that moves nothing scroll-relevant costs
/// O(1) here instead of the full O(n) style-resolving walk it used to. The
/// full <see cref="Measure"/> distrusts and rewrites every cache, so a full
/// layout stays the always-correct reference.</para>
/// <para>Caching is restricted to block-level containers reached by the
/// stamped layout seams (<c>BlockLayout.Stamp</c>/<c>LayoutItem</c>, the
/// float and positioned-box hooks). Inline formatting content — including
/// atomic inline-blocks and everything under them — is re-laid by throwaway
/// sub-passes that never stamp, so it is never cached and is recomputed
/// whenever its (always-stamped) enclosing block is.</para>
/// </remarks>
internal static class ScrollOverflowMeasurer
{
    // ---- Entry points --------------------------------------------------------

    /// <summary>Full measure: record <paramref name="root"/>'s laid-out tree
    /// into <paramref name="store"/>. Distrusts and rewrites every extent
    /// cache, so it is correct regardless of what earlier passes did. Used by
    /// full rebuilds and the one-shot <c>LayoutEngine</c> path.</summary>
    internal static void Measure(Box.Box root, Size viewport, ScrollStateStore store)
    {
        RecordRoot(root, viewport, store, trustCaches: false, LayoutStyles);
        Visit(root, store, cacheable: true);
    }

    /// <summary>
    /// Scoped measure for an incremental relayout: re-record the document
    /// extent (from the extent caches, which the relayout invalidated exactly
    /// where it re-laid) and re-measure only <paramref name="relaidScrollers"/>
    /// — the scroll containers the pass actually laid out, collected by the
    /// layout seams. Untouched scrollers keep their last-recorded geometry,
    /// which is still exact because a subtree the pass did not lay out (and
    /// did not move internally) measures the same.
    /// </summary>
    internal static void MeasureScoped(
        Box.Box root, Size viewport, ScrollStateStore store, List<Box.Box> relaidScrollers)
    {
        RecordRoot(root, viewport, store, trustCaches: true, LayoutStyles);
        foreach (var box in relaidScrollers)
        {
            box.ScrollMeasureQueued = false;
            MeasureContainer(box, store, trustCaches: true,
                cacheableInterior: box.Kind == BoxKind.BlockContainer, LayoutStyles);
        }
    }

    /// <summary>
    /// Re-measures the document and the nearest scroll container around each
    /// of <paramref name="moved"/>, whose transforms <paramref name="transforms"/>
    /// gives for a frame that did not lay them out again. Their ancestors'
    /// extent caches then hold the frame's transforms.
    /// </summary>
    internal static void MeasureMoved(
        Box.Box root, Size viewport, ScrollStateStore store, IReadOnlyList<Box.Box> moved,
        Compositor.TransformInputs transforms, HashSet<Box.Box> containers)
    {
        containers.Clear();
        foreach (var box in moved)
        {
            InvalidateExtentsToRoot(box);
            for (var b = box.Parent; b is not null; b = b.Parent)
            {
                if (b.Element is not null && (Classify(b) & ScrollBoxFlags.ScrollContainer) != 0)
                {
                    containers.Add(b);
                    break;
                }
            }
        }

        RecordRoot(root, viewport, store, trustCaches: true, transforms);
        foreach (var container in containers)
        {
            MeasureContainer(container, store, trustCaches: true,
                cacheableInterior: container.Kind == BoxKind.BlockContainer, transforms);
        }
    }

    private static Compositor.TransformInputs LayoutStyles => Compositor.TransformInputs.LayoutStyles;

    /// <summary>Re-measure one scroll container without touching the extent
    /// caches — for containers the stamp seams cannot see
    /// (<see cref="IsStampReachable"/> false), re-measured every scoped pass.</summary>
    internal static void MeasureContainerUncached(Box.Box box, ScrollStateStore store)
        => MeasureContainer(box, store, trustCaches: true, cacheableInterior: false, LayoutStyles);

    // ---- Classification (memoized per box) -----------------------------------

    /// <summary>This box's overflow/position classification, computed from its
    /// style once and memoized on the box (the style is immutable for the
    /// box's lifetime — style changes rebuild the box).</summary>
    internal static ScrollBoxFlags Classify(Box.Box box)
    {
        var f = box.ScrollFlags;
        if ((f & ScrollBoxFlags.Computed) != 0)
        {
            return f;
        }

        f = ScrollBoxFlags.Computed;
        if (box.Style is { } style)
        {
            var ox = style.Get(PropertyId.OverflowX);
            var oy = style.Get(PropertyId.OverflowY);
            if (IsScrollKeyword(ox) || IsScrollKeyword(oy) || box.ScrollsInput)
            {
                f |= ScrollBoxFlags.ScrollContainer | ScrollBoxFlags.ClipsOverflow;
            }
            else if (IsClipKeyword(ox) || IsClipKeyword(oy) || box.HasPaintContainment(style))
            {
                f |= ScrollBoxFlags.ClipsOverflow;
            }

            if (style.Get(PropertyId.Position) is CssKeyword { Name: var p }
                && p.Equals("fixed", StringComparison.OrdinalIgnoreCase))
            {
                f |= ScrollBoxFlags.FixedPosition;
            }
        }
        box.ScrollFlags = f;
        return f;
    }

    /// <summary>
    /// True when every re-lay of <paramref name="box"/>'s subtree is visible
    /// to the stamped layout seams — i.e. its scoped re-measurement can rely
    /// on the relaid-scroller queue. False for scroll containers living in
    /// inline formatting content (an inline-block scroller, or a block
    /// scroller nested inside one): those are re-laid by throwaway
    /// non-incremental sub-passes that never stamp, so the session re-measures
    /// them on every scoped pass instead.
    /// </summary>
    internal static bool IsStampReachable(Box.Box box)
    {
        if (box.Kind != BoxKind.BlockContainer)
        {
            return false;
        }

        for (var b = box.Parent; b is not null; b = b.Parent)
        {
            if (b.Kind == BoxKind.Inline)
            {
                return false;
            }
        }

        return true;
    }

    // ---- Cache invalidation (called from the layout seams) -------------------

    /// <summary>
    /// Clear the cached subtree extents from <paramref name="box"/> up to the
    /// root, so the next measure recomputes exactly the chain this re-lay
    /// dirtied. The climb stops early at an already-invalid ancestor: within a
    /// pass every invalidation runs through here, so an invalid ancestor's own
    /// ancestors are already invalid. (The one at-rest exception — a box that
    /// was never measured because it sits under a non-scroller clip root —
    /// only ever causes a harmless extra climb to the root, never a missed
    /// invalidation, because a measured box's ancestors are always measured.)
    /// </summary>
    internal static void InvalidateExtentsToRoot(Box.Box box)
    {
        for (var b = box; b is not null; b = b.Parent)
        {
            if (!b.ScrollExtentValid && !ReferenceEquals(b, box))
            {
                break;
            }

            b.ScrollExtentValid = false;
        }
    }

    // ---- Internals -----------------------------------------------------------

    // Whether the control that holds a value run is a scroll container. A blockified control wraps
    // its run in anonymous blocks.
    private static bool ValueScrollsInControl(TextBox run)
    {
        var holder = run.Parent;
        while (holder is { Element: null, Kind: BoxKind.AnonymousBlock })
        {
            holder = holder.Parent;
        }

        return holder is not null && (Classify(holder) & ScrollBoxFlags.ScrollContainer) != 0;
    }

    /// <summary>Full-measure dispatch walk: re-record every scroll container.
    /// <paramref name="cacheable"/> turns false for inline subtrees and stays
    /// false below them (their layout is invisible to the stamp seams).</summary>
    private static void Visit(Box.Box box, ScrollStateStore store, bool cacheable)
    {
        cacheable = cacheable && box.Kind is BoxKind.BlockContainer or BoxKind.AnonymousBlock;

        if (box.Element is not null && (Classify(box) & ScrollBoxFlags.ScrollContainer) != 0)
        {
            MeasureContainer(box, store, trustCaches: false,
                cacheableInterior: cacheable && box.Kind == BoxKind.BlockContainer, LayoutStyles);
        }

        foreach (var child in box.Children)
        {
            Visit(child, store, cacheable);
        }
    }

    /// <summary>Document scroller: scrollport = viewport, scrollable overflow
    /// = the page extent (the root border box plus anything poking past it).</summary>
    private static void RecordRoot(
        Box.Box root, Size viewport, ScrollStateStore store, bool trustCaches, Compositor.TransformInputs transforms)
    {
        var (reverseX, reverseY) = ReversedAxes(root, viewport: true);
        double left = 0, top = 0, right = 0, bottom = 0;
        if ((Classify(root) & ScrollBoxFlags.FixedPosition) == 0)
        {
            var (r, b) = SubtreeExtent(root, cacheable: true, trustCaches, transforms);
            if (reverseX || reverseY)
            {
                var (l, t) = ChildStart(root, transforms);
                left = root.Frame.X + l;
                top = root.Frame.Y + t;
            }

            // Escapees still pending at the root belong to the initial
            // containing block, whose scrolling area is the document's.
            var pending = root.ScrollEscapees;
            while (pending is not null)
            {
                List<Box.Box>? nested = null;
                foreach (var escapee in pending)
                {
                    if (reverseX || reverseY)
                    {
                        var (x, y) = BoxCoordinates.LayoutOrigin(escapee);
                        var (l, t) = ChildStart(escapee, transforms);
                        left = Math.Min(left, x + l);
                        top = Math.Min(top, y + t);
                    }
                    AddEscapee(escapee, root, root.Border.Left + root.Padding.Left, root.Border.Top + root.Padding.Top,
                        cacheable: true, trustCaches, transforms, ref r, ref b, ref nested);
                }

                pending = nested;
            }

            right = root.Frame.X + r;
            bottom = root.Frame.Y + b;
        }
        // Responsive frames can shrink below the viewport. Keep the extent
        // before scroll ranges clamp negative overflow to zero.
        store.DocumentExtent = new Size(right - left, bottom - top);
        store.RecordRootGeometry(
            viewport.Width, viewport.Height,
            reverseX ? ScrollRange.Of(left, 0) : ScrollRange.Of(0, right - viewport.Width),
            reverseY ? ScrollRange.Of(top, 0) : ScrollRange.Of(0, bottom - viewport.Height),
            root is BlockBox block ? block.OverflowPropagation.Overflow : default);
        ScrollSnap.MeasureFor(root, isRoot: true, store, transforms);
    }

    /// <summary>Record one scroll container's scrollport + scrollable overflow.
    /// Scrollport = padding box = border box minus borders; overlay scrollbars
    /// by decision (zero thickness), so no scrollbar inset.</summary>
    private static void MeasureContainer(
        Box.Box box, ScrollStateStore store, bool trustCaches, bool cacheableInterior, Compositor.TransformInputs transforms)
    {
        var portW = Math.Max(0, box.Frame.Width - box.Border.Horizontal);
        var portH = Math.Max(0, box.Frame.Height - box.Border.Vertical);

        // CSSOM View §6. The single-line editing area excludes inline padding. Its text,
        // without the insertion caret, sets the scroll extent only in the inline axis.
        if (box.ScrollsInput && box.TextControl is { } control)
        {
            var vertical = box.VerticalInput;
            if (vertical)
            {
                portH = Math.Max(0, portH - box.Padding.Vertical);
            }
            else
            {
                portW = Math.Max(0, portW - box.Padding.Horizontal);
            }
            var range = InputTextGeometry.For(box, control).Range;
            store.RecordGeometry(box.Element!, portW, portH, vertical ? ScrollRange.None : range,
                vertical ? range : ScrollRange.None, ScrollbarAxes.None);
            return;
        }

        var (rangeX, rangeY) = MeasureRanges(box, portW, portH, cacheableInterior, trustCaches, transforms);
        store.RecordGeometry(box.Element!, portW, portH, rangeX, rangeY, BarAxes(box));
        ScrollSnap.MeasureFor(box, isRoot: false, store, transforms);
    }

    internal static Size OverflowSize(Box.Box box, double width, double height)
    {
        var (x, y) = MeasureRanges(box, width, height, false, false, LayoutStyles);
        return new Size(width + x.Length, height + y.Length);
    }

    private static (ScrollRange X, ScrollRange Y) MeasureRanges(Box.Box box, double portW, double portH,
        bool cacheableInterior, bool trustCaches, Compositor.TransformInputs transforms)
    {
        // Children frames are in the container's content-box space; the
        // overflow rect is measured from the padding-box origin, which is
        // (Padding.Left, Padding.Top) above/left of the content origin.
        double right = 0, bottom = 0;
        var cdx = box.Padding.Left;
        var cdy = box.Padding.Top;
        List<Box.Box>? outside = null;
        foreach (var child in box.Children)
        {
            // An escapee whose containing block is outside the scroller is
            // not part of its scrolling area. SubtreeExtent passes it up.
            AddChild(box, child, cdx, cdy, cacheableInterior, trustCaches, transforms, ref right, ref bottom, ref outside);

            // CSS Overflow 3 §2.2. Include enough padding for end alignment,
            // without adding it a second time to descendant overflow.
            if (!child.VisuallySuppressed && child is not TextBox && !Block.BlockLayout.IsOutOfFlow(child.Style))
            {
                var end = BottomMargin(child);
                right = Math.Max(right, child.Frame.Right + child.Margin.Right + box.Padding.Horizontal);
                bottom = Math.Max(bottom, child.Frame.Bottom + end + box.Padding.Vertical);
            }
        }

        if (box.Style?.Get(PropertyId.Perspective) is CssLength)
        {
            AddPerspectiveOverhang(box, portW, portH, transforms, ref right, ref bottom);
        }

        // CSS Overflow 3 §2.2: the scrollable overflow rectangle always
        // contains the padding box, so it never measures under the scrollport.
        // Overflow before the scroll origin is unreachable.
        var (reverseX, reverseY) = ReversedAxes(box);
        var rangeX = ScrollRange.Of(0, right - portW);
        var rangeY = ScrollRange.Of(0, bottom - portH);
        if (reverseX || reverseY)
        {
            var (left, top) = StartExtent(box, transforms);
            rangeX = reverseX ? ScrollRange.Of(left, 0) : rangeX;
            rangeY = reverseY ? ScrollRange.Of(top, 0) : rangeY;
        }

        // A scroll container may still clip its other axis. No scroll offset
        // can be applied to that axis, including through scrollTo().
        if (box.Style?.Get(PropertyId.OverflowX) is CssKeyword { Name: "clip" })
        {
            rangeX = ScrollRange.None;
        }
        if (box.Style?.Get(PropertyId.OverflowY) is CssKeyword { Name: "clip" })
        {
            rangeY = ScrollRange.None;
        }
        return (rangeX, rangeY);
    }

    private static ScrollbarAxes BarAxes(Box.Box box)
        => box.Style is { } style ? ScrollbarAxes.Of(style.Get(PropertyId.OverflowX), style.Get(PropertyId.OverflowY)) : ScrollbarAxes.None;

    /// <summary>
    /// The axes whose start side is the right or bottom edge. Flex reversal
    /// acts on the logical axes before they map to physical scroll offsets.
    /// </summary>
    internal static (bool X, bool Y) ReversedAxes(Box.Box box, bool viewport = false)
    {
        if (box.Style is not { } style)
        {
            return (false, false);
        }

        var mode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
        var inline = (style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr");
        var block = mode is "vertical-rl" or "sideways-rl";
        if (!viewport && style.Get(PropertyId.Display) is CssKeyword { Name: "flex" or "inline-flex" })
        {
            var direction = (style.Get(PropertyId.FlexDirection) as CssKeyword)?.Name;
            var column = direction is "column" or "column-reverse";
            var reverseMain = direction is "row-reverse" or "column-reverse";
            var reverseCross = style.Get(PropertyId.FlexWrap) is CssKeyword { Name: "wrap-reverse" }
                or CssValueList { Values: [CssKeyword { Name: "wrap-reverse" }, _] };
            inline ^= column ? reverseCross : reverseMain;
            block ^= column ? reverseMain : reverseCross;
        }

        return mode == "horizontal-tb" ? (inline, block) : (block, inline);
    }

    /// <summary>
    /// The left and top of <paramref name="box"/>'s scrollable overflow,
    /// relative to its padding box, at most 0. Only reversed axes
    /// need it, so it is walked on demand rather than cached.
    /// </summary>
    private static (double Left, double Top) StartExtent(Box.Box box, Compositor.TransformInputs transforms)
    {
        double left = 0, top = 0;
        foreach (var child in box.Children)
        {
            if (IsOutsideScrollArea(box, child))
            {
                continue;
            }

            var (l, t) = ChildStart(child, transforms);
            left = Math.Min(left, box.Padding.Left + child.Frame.X + l);
            top = Math.Min(top, box.Padding.Top + child.Frame.Y + t);
            if (child is not TextBox && !Block.BlockLayout.IsOutOfFlow(child.Style))
            {
                left = Math.Min(left, child.Frame.X - LeftMargin(box, child));
                top = Math.Min(top, child.Frame.Y - child.Margin.Top);
            }
        }

        return (left, top);
    }

    internal static double BottomMargin(Box.Box child)
        => child.CollapsedMarginBottom == default ? child.Margin.Bottom : child.CollapsedMarginBottom.Collapsed;

    internal static double LeftMargin(Box.Box box, Box.Box child)
    {
        var margin = child.Margin.Left;
        if (margin < 0 && box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
        {
            // Over-constrained RTL blocks absorb inline overflow in
            // their used left margin. Count the declared margin here.
            var basis = box.Frame.Width - box.Border.Horizontal - box.Padding.Horizontal;
            margin = Block.BlockLayout.ResolveLength(child.Style, PropertyId.MarginLeft, basis) ?? 0;
        }
        return margin;
    }

    // The smallest left and top of a subtree relative to its frame origin,
    // after its transform.
    private static (double Left, double Top) ChildStart(Box.Box box, Compositor.TransformInputs transforms)
    {
        double left, top;
        if (box is TextBox text)
        {
            left = double.PositiveInfinity;
            top = double.PositiveInfinity;
            foreach (var f in text.Fragments)
            {
                left = Math.Min(left, f.X);
                top = Math.Min(top, f.Y);
            }

            return (left, top);
        }

        left = 0;
        top = 0;
        if ((Classify(box) & ScrollBoxFlags.ClipsOverflow) == 0)
        {
            foreach (var child in box.Children)
            {
                if (IsOutsideScrollArea(box, child))
                {
                    continue;
                }

                var (l, t) = ChildStart(child, transforms);
                left = Math.Min(left, box.Border.Left + box.Padding.Left + child.Frame.X + l);
                top = Math.Min(top, box.Border.Top + box.Padding.Top + child.Frame.Y + t);
            }
        }

        if (Compositor.BoxTransform.TryGetLocalMatrix(box, transforms) is not { } matrix)
        {
            return (left, top);
        }

        var (right, bottom) = SubtreeExtent(box, cacheable: false, trustCaches: false, transforms);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        for (var corner = 0; corner < 4; corner++)
        {
            var (x, y, w) = matrix.ProjectPoint((corner & 1) == 0 ? left : right, (corner & 2) == 0 ? top : bottom);
            if (w <= 0)
            {
                return (left, top);
            }

            minX = Math.Min(minX, x / w);
            minY = Math.Min(minY, y / w);
        }

        return (minX, minY);
    }

    // A viewport-fixed box, or an out-of-flow box placed by a containing
    // block other than its parent, is not in the parent's scrollable overflow.
    private static bool IsOutsideScrollArea(Box.Box parent, Box.Box child)
        => ((Classify(child) & ScrollBoxFlags.FixedPosition) != 0 && child.FixedToViewport)
           || !ReferenceEquals(child.ContainingBlockBox, parent);

    /// <summary>
    /// The scrollable extent of <paramref name="box"/>'s subtree — its border
    /// box (or line fragments, for a text run) unioned with every non-clipped,
    /// non-fixed descendant's — relative to the box's own frame origin. Served
    /// from the per-box cache when <paramref name="trustCaches"/> and the box
    /// is cache-eligible; recomputed (and re-cached) otherwise. Text runs can
    /// have fragments past every box frame (long unbreakable text); the
    /// painter draws them at frame + fragment offset, so measure the same way.
    /// A fragmentless text run contributes negative infinity, i.e. nothing.
    /// </summary>
    private static (double Right, double Bottom) SubtreeExtent(
        Box.Box box, bool cacheable, bool trustCaches, Compositor.TransformInputs transforms)
    {
        cacheable = cacheable && box.Kind is BoxKind.BlockContainer or BoxKind.AnonymousBlock;
        if (cacheable && trustCaches && box.ScrollExtentValid)
        {
            return (box.ScrollExtentRight, box.ScrollExtentBottom);
        }

        double right, bottom;
        List<Box.Box>? escapees = null;
        if (box is TextBox text)
        {
            right = double.NegativeInfinity;
            bottom = double.NegativeInfinity;
            // The painter clips a control's value to the box that holds it. Only a control that is
            // itself a scroll container, such as a textarea, scrolls to the rest.
            var fragments = text.IsControlValue && !ValueScrollsInControl(text) ? [] : text.Fragments;
            foreach (var f in fragments)
            {
                // The insertion caret follows the last glyph and must fit at the maximum offset.
                var fr = f.X + f.Width - f.HangingWhitespace + (text.IsControlValue ? TextControlLayout.CaretWidth : 0);
                var fb = f.Y + f.Height;
                if (fr > right)
                {
                    right = fr;
                }

                if (fb > bottom)
                {
                    bottom = fb;
                }
            }
        }
        else
        {
            right = box.Frame.Width;
            bottom = box.Frame.Height;

            // A descendant that clips (its own scroll container, or
            // hidden/clip) owns its inner overflow: only its border box and
            // the escapees whose containing block is outside it contribute.
            var clips = (Classify(box) & ScrollBoxFlags.ClipsOverflow) != 0;
            var clipEdge = clips && box.Style is { } clipStyle ? OverflowClipEdge.Of(box, clipStyle, 0, 0) : null;
            double innerRight = 0, innerBottom = 0;
            var cdx = box.Border.Left + box.Padding.Left;
            var cdy = box.Border.Top + box.Padding.Top;
            foreach (var child in box.Children)
            {
                if (clips)
                {
                    AddChild(box, child, cdx, cdy, cacheable, trustCaches, transforms, ref innerRight, ref innerBottom, ref escapees);
                }
                else
                {
                    AddChild(box, child, cdx, cdy, cacheable, trustCaches, transforms, ref right, ref bottom, ref escapees);
                }
            }

            // overflow: clip passes on its content's overflow up to its clip
            // edge, and all of it along an axis that does not clip.
            if (clipEdge is { } edge)
            {
                right = Math.Max(right, edge.ClipsX ? Math.Min(innerRight, edge.Right) : innerRight);
                bottom = Math.Max(bottom, edge.ClipsY ? Math.Min(innerBottom, edge.Bottom) : innerBottom);
            }
        }

        box.ScrollEscapees = escapees;
        if (cacheable)
        {
            box.ScrollExtentRight = right;
            box.ScrollExtentBottom = bottom;
            box.ScrollExtentValid = true;
        }
        return (right, bottom);
    }

    /// <summary>
    /// Adds <paramref name="child"/> of <paramref name="parent"/> to the
    /// extent, whose origin is <paramref name="cdx"/>, <paramref name="cdy"/>
    /// above and left of the parent's content box. A child whose containing
    /// block is an ancestor of the parent, and the child's own escapees, go
    /// to <paramref name="escapees"/>, or are dropped when it is null.
    /// </summary>
    private static void AddChild(
        Box.Box parent, Box.Box child, double cdx, double cdy, bool cacheable, bool trustCaches,
        Compositor.TransformInputs transforms, ref double right, ref double bottom, ref List<Box.Box>? escapees)
    {
        // A fixed box anchored to the viewport is in no box's scrolling area.
        if (child.VisuallySuppressed || ((Classify(child) & ScrollBoxFlags.FixedPosition) != 0 && child.FixedToViewport))
        {
            return;
        }

        if (!ReferenceEquals(child.ContainingBlockBox, parent))
        {
            (escapees ??= []).Add(child);
            return;
        }

        var (cr, cb) = TransformedExtent(child, SubtreeExtent(child, cacheable, trustCaches, transforms), transforms);
        Extend(cdx + child.Frame.X + cr, cdy + child.Frame.Y + cb, ref right, ref bottom);
        if (child.ScrollEscapees is not { } pending)
        {
            return;
        }

        AddEscapees(pending, parent, cdx, cdy, cacheable, trustCaches, transforms, ref right, ref bottom, ref escapees);
    }

    /// <summary>Adds each of <paramref name="pending"/> whose containing block
    /// is <paramref name="block"/>, and passes the rest on in <paramref name="escapees"/>.</summary>
    private static void AddEscapees(
        List<Box.Box> pending, Box.Box block, double cdx, double cdy, bool cacheable, bool trustCaches,
        Compositor.TransformInputs transforms, ref double right, ref double bottom, ref List<Box.Box>? escapees)
    {
        foreach (var escapee in pending)
        {
            if (ReferenceEquals(escapee.ContainingBlockBox, block))
            {
                AddEscapee(escapee, block, cdx, cdy, cacheable, trustCaches, transforms, ref right, ref bottom, ref escapees);
            }
            else
            {
                (escapees ??= []).Add(escapee);
            }
        }
    }

    /// <summary>Adds an out-of-flow <paramref name="escapee"/> to the extent of
    /// its containing block <paramref name="block"/>. The boxes between them
    /// have no transform, since a transform would make a containing block.</summary>
    private static void AddEscapee(
        Box.Box escapee, Box.Box block, double cdx, double cdy, bool cacheable, bool trustCaches,
        Compositor.TransformInputs transforms, ref double right, ref double bottom, ref List<Box.Box>? escapees)
    {
        double x = cdx, y = cdy;
        for (var b = escapee.Parent; b is not null && !ReferenceEquals(b, block); b = b.Parent)
        {
            x += b.Frame.X + b.Border.Left + b.Padding.Left;
            y += b.Frame.Y + b.Border.Top + b.Padding.Top;
        }

        var (er, eb) = TransformedExtent(escapee, SubtreeExtent(escapee, cacheable, trustCaches, transforms), transforms);
        Extend(x + escapee.Frame.X + er, y + escapee.Frame.Y + eb, ref right, ref bottom);
        if (escapee.ScrollEscapees is { } pending)
        {
            AddEscapees(pending, block, cdx, cdy, cacheable, trustCaches, transforms, ref right, ref bottom, ref escapees);
        }
    }

    private static void Extend(double r, double b, ref double right, ref double bottom)
    {
        if (r > right)
        {
            right = r;
        }

        if (b > bottom)
        {
            bottom = b;
        }
    }

    /// <summary>
    /// A perspective-projected child whose scroll rate is negative moves in
    /// the opposite direction to scrolling, so its overhang before the scroll
    /// origin is reached from the opposite end. The rate of a point is
    /// negative when its homogeneous weight before and after the parent's
    /// perspective has opposite signs.
    /// </summary>
    private static void AddPerspectiveOverhang(
        Box.Box box, double portW, double portH, Compositor.TransformInputs transforms,
        ref double right, ref double bottom)
    {
        var cdx = box.Padding.Left;
        var cdy = box.Padding.Top;
        foreach (var child in box.Children)
        {
            if (Compositor.BoxTransform.TryGetPerspectiveProjection(child, transforms, out var own, out var projected) is false)
            {
                continue;
            }

            var (extentRight, extentBottom) = SubtreeExtent(child, cacheable: false, trustCaches: false, transforms);
            if (double.IsNegativeInfinity(extentRight))
            {
                continue;
            }

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            for (var corner = 0; corner < 4; corner++)
            {
                var cx = (corner & 1) == 0 ? 0 : extentRight;
                var cy = (corner & 2) == 0 ? 0 : extentBottom;
                var (x, y, w) = projected.ProjectPoint(cx, cy);
                if (w == 0 || !double.IsFinite(x) || !double.IsFinite(y))
                {
                    minX = double.PositiveInfinity;
                    break;
                }

                var ownW = (own.M14 * cx) + (own.M24 * cy) + own.M44;
                if (!(ownW * w < 0))
                {
                    continue;
                }

                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
            }

            if (double.IsPositiveInfinity(minX))
            {
                continue;
            }

            var left = cdx + child.Frame.X + minX;
            var top = cdy + child.Frame.Y + minY;
            if (top < 0)
            {
                bottom = Math.Max(bottom, portH - top);
            }

            if (left < 0)
            {
                right = Math.Max(right, portW - left);
            }
        }
    }

    /// <summary>
    /// CSS Overflow 3 §2.2: a transformed box adds its extent after its
    /// transform, as the bounding box of the transformed corners. A corner
    /// behind the viewer has no finite position, so the box then counts
    /// untransformed.
    /// </summary>
    private static (double Right, double Bottom) TransformedExtent(
        Box.Box box, (double Right, double Bottom) extent, Compositor.TransformInputs transforms)
    {
        if (double.IsNegativeInfinity(extent.Right)
            || Compositor.BoxTransform.TryGetLocalMatrix(box, transforms) is not { } matrix)
        {
            return extent;
        }

        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        for (var corner = 0; corner < 4; corner++)
        {
            var (x, y, w) = matrix.ProjectPoint((corner & 1) == 0 ? 0 : extent.Right, (corner & 2) == 0 ? 0 : extent.Bottom);
            if (w <= 0)
            {
                return extent;
            }

            right = Math.Max(right, x / w);
            bottom = Math.Max(bottom, y / w);
        }

        return (right, bottom);
    }

    private static bool IsScrollKeyword(CssValue? value)
        => value is CssKeyword { Name: var n }
           && (n.Equals("auto", StringComparison.OrdinalIgnoreCase)
               || n.Equals("scroll", StringComparison.OrdinalIgnoreCase)
               || n.Equals("hidden", StringComparison.OrdinalIgnoreCase));

    private static bool IsClipKeyword(CssValue? value)
        => value is CssKeyword { Name: var n }
           && (n.Equals("auto", StringComparison.OrdinalIgnoreCase)
               || n.Equals("scroll", StringComparison.OrdinalIgnoreCase)
               || n.Equals("hidden", StringComparison.OrdinalIgnoreCase)
               || n.Equals("clip", StringComparison.OrdinalIgnoreCase));
}
