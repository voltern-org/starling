using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Compositor;

namespace Starling.Layout.Position;

/// <summary>
/// Second-pass positioning for elements with <c>position: absolute</c> or
/// <c>position: fixed</c>. Runs after normal in-flow layout has set every
/// box's <c>Frame</c>. For each out-of-flow box, this pass:
/// <list type="number">
///   <item>Finds the containing block — the nearest positioned ancestor's
///   padding box, or the initial containing block (the viewport) when no
///   positioned ancestor exists. For <c>fixed</c> only an ancestor with a
///   transform, filter or containment counts, else the viewport.</item>
///   <item>Resolves <c>top</c>/<c>right</c>/<c>bottom</c>/<c>left</c>
///   (with percentages against the containing block's content-box size).</item>
///   <item>Determines the box's used width/height per CSS 2.1 §10.3.7 +
///   §10.6.4 (simplified — see <see cref="ResolveAxis"/>).</item>
///   <item>Lays out the box's subtree at the resolved width (so descendants
///   stay scoped inside the positioned box, establishing a BFC).</item>
///   <item>Translates the resulting document-space rect back into the
///   element's parent's content-box coordinates and writes
///   <see cref="Box.Box.Frame"/>.</item>
/// </list>
/// Simplifications relative to spec:
/// <list type="bullet">
///   <item>Static-position fallback when both insets of an axis are
///   <c>auto</c> uses the hypothetical position the flow pass recorded on
///   the box (<see cref="Box.Box.StaticX"/>/<c>StaticY</c> — CSS 2.1
///   §10.3.7/§10.6.4), approximated as the stack cursor at the parent's
///   left content edge; sibling margin collapse is not replayed.</item>
///   <item>Margin auto on positioned elements: not yet centered against the
///   containing block; margins resolve to their computed value (zero by
///   default).</item>
///   <item>z-index is parsed into <see cref="PositionedProps.ZIndex"/> but
///   does not affect paint order — the painter still walks tree order.</item>
/// </list>
/// </summary>
internal sealed partial class PositionLayout
{
    private readonly BlockLayout _block;
    private readonly Size _viewport;
    private readonly Rect _initialContainingBlock;

    /// <summary>The document's scroll store, when a scroll model is attached
    /// to the layout. With a store, every sticky element
    /// keeps its natural in-flow frame and the pass records
    /// <see cref="Scroll.StickyConstraints"/> instead — the shift is applied
    /// at paint/hit-test/rect time from the bound scroller's live offset.
    /// Without a store (no scroller exists), sticky stays on the
    /// clamped-relative layout shift, keeping static renders pixel-identical.</summary>
    private readonly Scroll.ScrollStateStore? _scroll;

    private readonly StyleEngine? _style;

    public PositionLayout(BlockLayout block, Size viewport, Scroll.ScrollStateStore? scrollStore = null, StyleEngine? style = null)
    {
        _block = block;
        _viewport = viewport;
        _scroll = scrollStore;
        _style = style;
        _initialContainingBlock = new Rect(0, 0, viewport.Width, viewport.Height);
    }

    /// <summary>
    /// Walk the box tree rooted at <paramref name="root"/>, applying the
    /// positioning pass to every out-of-flow descendant. The root itself is
    /// always treated as in-flow (it's the layout document root).
    /// </summary>
    public void LayoutPositioned(Box.Box root)
    {
        // First, apply the cheap "relative" post-translation everywhere so
        // that any positioned ancestor's padding-box rect we read later
        // reflects the shifted position.
        ApplyRelativeOffset(root);
        ApplyRelativeOffsetsToDescendants(root);

        // Then place out-of-flow descendants. We do this as a second pass
        // because resolving a containing block needs ancestors with final
        // frames already written.
        // Bound repeated work on long chains of forward anchor references.
        for (var pass = 0; pass < 16; pass++)
        {
            PositionOutOfFlow(root);
            if (_anchors?.LateGeometryChanged(_scroll) != true)
            {
                break;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Pass 1: position: relative — shift the element's frame by (left, top).
    // ---------------------------------------------------------------------

    /// <summary>
    /// Apply <c>position: relative</c> offsets in-place. Siblings are not
    /// re-flowed; only this element's painted box shifts.
    /// </summary>
    private void ApplyRelativeOffsetsToDescendants(Box.Box root)
    {
        var previousInlineShifts = PushRelativeInlineShifts();
        List<Box.Box>? deferred = null;
        try
        {
            Stack<(Box.Box Parent, int NextChild)>? pending = null;
            var parent = root;
            var index = 0;
            while (true)
            {
                if (index == parent.Children.Count)
                {
                    if (pending is null || !pending.TryPop(out var frame))
                    {
                        break;
                    }

                    (parent, index) = frame;
                }

                var child = parent.Children[index++];
                if (child.VisuallySuppressed)
                {
                    continue;
                }

                if (child.IsBlockInInline)
                {
                    (deferred ??= []).Add(child);
                }
                else
                {
                    ApplyRelativeOffset(child);
                }

                if (child.Children.Count == 0)
                {
                    continue;
                }

                if (index < parent.Children.Count)
                {
                    (pending ??= new()).Push((parent, index));
                }

                parent = child;
                index = 0;
            }

            if (deferred is not null)
            {
                foreach (var child in deferred)
                {
                    ApplyRelativeOffset(child, includeInlineAncestors: true);
                }
            }
        }
        finally
        {
            PopRelativeInlineShifts(previousInlineShifts);
        }
    }

    private void ApplyRelativeOffset(Box.Box box)
        => ApplyRelativeOffset(box, includeInlineAncestors: false);

    private void ApplyRelativeOffset(Box.Box box, bool includeInlineAncestors)
    {
        if (box.VisuallySuppressed)
        {
            return;
        }

        var props = PropsOf(box);
        if (props.Kind is PositionKind.Relative)
        {
            var (dx, dy) = RelativeOffsetOf(box, props);
            if (box.Kind is BoxKind.Inline)
            {
                RecordInlineRelativeShift(box, dx, dy);
            }

            if (includeInlineAncestors)
            {
                var (ancestorX, ancestorY) = InlineAncestorRelativeShift(box);
                dx += ancestorX;
                dy += ancestorY;
            }

            var natural = NaturalFrameOf(box);
            CommitShift(box, natural, natural.Translate(dx, dy));
        }
        else if (props.Kind is PositionKind.Sticky && _scroll is null)
        {
            // No scroll model attached: sticky degrades to clamped-relative —
            // the natural frame only shifts if an inset is violated relative
            // to the containing block's content rect. The CB-local space
            // is `(0, 0, cbWidth, cbHeight)` because `box.Frame` is in
            // parent-content-box coordinates already. With a store, the box
            // keeps its natural frame here and the positioning walk records
            // StickyConstraints instead; the shift is paint-time arithmetic.
            // Layout frames must not depend on scroll offsets, or a scroll
            // would invalidate the incremental reuse keys.
            var (cbWidth, cbHeight) = ContainingBlockContentSizeOf(box.Parent);
            var cbLocal = new Rect(0, 0, cbWidth, cbHeight);
            var natural = NaturalFrameOf(box);
            var basis = StickyLayout.PercentageBasis(StickyLayout.ScrollContainerOf(box), _viewport);
            CommitShift(box, natural, StickyLayout.ResolveOffset(natural, cbLocal, props, basis));
        }
        else if (includeInlineAncestors)
        {
            var (ancestorX, ancestorY) = InlineAncestorRelativeShift(box);
            if (ancestorX != 0 || ancestorY != 0)
            {
                var natural = NaturalFrameOf(box);
                CommitShift(box, natural, natural.Translate(ancestorX, ancestorY));
            }
        }
    }

    /// <summary>
    /// The box's natural (pre-shift) frame. Normally that is the current
    /// <see cref="Box.Box.Frame"/> — every layout seam that places a box
    /// writes its natural position. But a box deeper than one level inside a
    /// clean reused subtree is NOT re-placed by an incremental pass: its frame
    /// still carries the shift this pass applied last time, and translating it
    /// again would compound (the y=100 -> 150 -> 200 drift). The position pass
    /// records the exact frame it writes (<see cref="Box.Box.RelShiftedFrame"/>).
    /// Every re-lay seam clears <see cref="Box.Box.RelShiftValid"/>
    /// (<c>BlockLayout.NoteRelaid</c>), so a valid flag means no seam
    /// re-placed the box and the recorded natural origin is the basis. The
    /// frame-equality check stays as defense for frame writes outside the
    /// instrumented seams (e.g. flex container repositioning of clean items):
    /// a moved frame resets the basis to the live frame.
    /// </summary>
    private static Rect NaturalFrameOf(Box.Box box)
        => box.RelShiftValid && box.Frame == box.RelShiftedFrame
            ? new Rect(box.RelNaturalX, box.RelNaturalY, box.Frame.Width, box.Frame.Height)
            : box.Frame;

    /// <summary>Write the shifted frame and the idempotency bookkeeping for
    /// <see cref="NaturalFrameOf"/>. Frames that did not move still record,
    /// so a later pass can tell "unshifted" from "never visited".</summary>
    private void CommitShift(Box.Box box, Rect natural, Rect shifted)
    {
        // Frame write + scroll bookkeeping first, idempotency bookkeeping
        // last — re-lay seams clear RelShiftValid, so the valid flag must be
        // the final write of the commit.
        if (shifted != box.Frame)
        {
            box.Frame = shifted;
            _block.NoteFrameMoved(box); // ancestors' cached scroll extents now include a moved rect
        }
        box.RelNaturalX = natural.X;
        box.RelNaturalY = natural.Y;
        box.RelShiftedFrame = shifted;
        box.RelShiftValid = true;
    }

    // ---------------------------------------------------------------------
    // Pass 2: position: absolute / fixed.
    // ---------------------------------------------------------------------

    private void PositionOutOfFlow(Box.Box root)
    {
        _anchors = null;
        _anchorVersion = null;
        var ancestors = new Stack<ContainingBlock>();
        var pending = new Stack<(Box.Box Parent, int NextChild, Origins Origins, int Depth)>();
        var rootOrigins = PositionBox(root, default, ancestors, root.Style);
        pending.Push((root, 0, rootOrigins, ancestors.Count));
        while (pending.TryPop(out var frame))
        {
            var children = frame.Parent.Children;
            for (var i = frame.NextChild; i < children.Count; i++)
            {
                // Restore the parent's containing blocks before each sibling.
                while (ancestors.Count > frame.Depth)
                {
                    ancestors.Pop();
                }

                var child = children[i];
                if (child.VisuallySuppressed)
                {
                    continue;
                }

                var origins = PositionBox(child, frame.Origins, ancestors, root.Style);
                if (child.Children.Count != 0)
                {
                    if (i + 1 < children.Count)
                    {
                        pending.Push((frame.Parent, i + 1, frame.Origins, frame.Depth));
                    }

                    pending.Push((child, 0, origins, ancestors.Count));
                    break;
                }
            }
        }
        if (root is BlockBox block)
        {
            block.AnchorLayoutVersion = _anchorVersion;
        }
    }

    // scroller / scrollerPadX / scrollerPadY: the nearest scrolling-ancestor
    // element for sticky descendants of this subtree (null = the root
    // document scroller) and the document-space origin of its padding box —
    // the scrollport origin every sticky constraint is expressed against.
    // Only meaningful when a scroll store is attached.
    private readonly record struct Origins(double ContentX, double ContentY, Box.Box? Scroller, double ScrollerPadX, double ScrollerPadY);

    private Origins PositionBox(Box.Box box, Origins parentOrigins, Stack<ContainingBlock> ancestorStack, ComputedStyle? initialStyle)
    {
        var (parentContentOriginX, parentContentOriginY, scroller, scrollerPadX, scrollerPadY) = parentOrigins;
        // box.Frame is the *border-box* rect in parent's content-box coords.
        var borderBoxDocX = parentContentOriginX + box.Frame.X;
        var borderBoxDocY = parentContentOriginY + box.Frame.Y;

        // Padding-box rect (= border-box inset by border edges).
        var paddingBoxRect = new Rect(
            borderBoxDocX + box.Border.Left,
            borderBoxDocY + box.Border.Top,
            box.Frame.Width - box.Border.Horizontal,
            box.Frame.Height - box.Border.Vertical);

        // Content-box origin in document space (for descendants' frames).
        var contentOriginX = paddingBoxRect.X + box.Padding.Left;
        var contentOriginY = paddingBoxRect.Y + box.Padding.Top;

        // CSS Position 3 §2.1: an inline ancestor's containing block spans
        // its line fragments rather than a border box of its own.
        List<Rect>? containingBlockFragments = null;
        if (TryInlineContainingBlock(box, out var inlineContainingBlock))
        {
            paddingBoxRect = inlineContainingBlock.Bounds;
            containingBlockFragments = inlineContainingBlock.Columns;
        }

        var props = PropsOf(box);

        // Sticky constraints at layout time: natural frame, containing block,
        // resolved insets and each axis's own nearest scroll container, in that
        // scroller's content-box space. Recorded every pass; the store sweeps
        // entries the pass did not re-record.
        if (_scroll is { } scrollStore && props.Kind == PositionKind.Sticky && box.Element is { } stickyEl)
        {
            var naturalDocX = borderBoxDocX;
            var naturalDocY = borderBoxDocY;
            var naturalWidth = box.Frame.Width;
            var naturalHeight = box.Frame.Height;
            if (box is InlineBox inline && inline.Metrics is { } inlineMetrics)
            {
                var fragments = new List<Rect>();
                Inline.InlineBoxFragments.CollectBorderBoxes(inline, inlineMetrics, fragments);
                if (fragments.Count > 0)
                {
                    double left = double.PositiveInfinity, top = double.PositiveInfinity;
                    double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
                    foreach (var fragment in fragments)
                    {
                        left = System.Math.Min(left, fragment.X);
                        top = System.Math.Min(top, fragment.Y);
                        right = System.Math.Max(right, fragment.Right);
                        bottom = System.Math.Max(bottom, fragment.Bottom);
                    }

                    naturalDocX = parentContentOriginX + left;
                    naturalDocY = parentContentOriginY + top;
                    naturalWidth = right - left;
                    naturalHeight = bottom - top;
                }
            }

            Box.Box? cbBox = box.Parent;
            var boxDisplay = box.Style?.Get(PropertyId.Display) is CssKeyword displayKeyword ? displayKeyword.Name : null;
            if (cbBox is not null && Tree.TableBoxes.IsTableInternal(boxDisplay))
            {
                for (var ancestor = box.Parent; ancestor is not null; ancestor = ancestor.Parent)
                {
                    if (Table.TableLayout.IsTable(ancestor))
                    {
                        cbBox = ancestor;
                        break;
                    }
                }
            }
            else if (cbBox is not null)
            {
                while (cbBox.Parent is not null && (cbBox is AnonymousBlockBox || cbBox is InlineBox { Metrics: not null }))
                {
                    cbBox = cbBox.Parent;
                }
            }

            var cbRect = cbBox is null
                ? (X: 0d, Y: 0d, Width: _viewport.Width, Height: _viewport.Height)
                : StickyLayout.ContentRect(cbBox);
            var cbW = cbRect.Width;
            var cbH = cbRect.Height;
            var containingStyle = cbBox?.Style ?? box.Style;
            var (revX, revY) = ReversedAxes(ModeOf(containingStyle), containingStyle);
            var (scrollerXBox, fixedX) = StickyLayout.AxisScrollContainerOf(box, horizontal: true);
            var (scrollerYBox, fixedY) = StickyLayout.AxisScrollContainerOf(box, horizontal: false);
            var scrollX = StickyLayout.ContentBox(scrollerXBox, _viewport);
            var scrollY = ReferenceEquals(scrollerYBox, scrollerXBox)
                ? scrollX
                : StickyLayout.ContentBox(scrollerYBox, _viewport);
            var portX = scrollX.Width;
            var portY = scrollY.Height;
            var naturalPhysX = naturalDocX - scrollX.OriginX;
            var naturalPhysY = naturalDocY - scrollY.OriginY;
            var cbPhysX0 = cbRect.X - scrollX.OriginX;
            var cbPhysY0 = cbRect.Y - scrollY.OriginY;
            var logicalNaturalX = revX ? portX - (naturalPhysX + naturalWidth) : naturalPhysX;
            var logicalNaturalY = revY ? portY - (naturalPhysY + naturalHeight) : naturalPhysY;
            var cbLogicalX0 = revX ? portX - (cbPhysX0 + cbW) : cbPhysX0;
            var cbLogicalX1 = revX ? portX - cbPhysX0 : cbPhysX0 + cbW;
            var cbLogicalY0 = revY ? portY - (cbPhysY0 + cbH) : cbPhysY0;
            var cbLogicalY1 = revY ? portY - cbPhysY0 : cbPhysY0 + cbH;
            var leftPx = props.Left.Resolve(portX);
            var rightPx = props.Right.Resolve(portX);
            var topPx = props.Top.Resolve(portY);
            var bottomPx = props.Bottom.Resolve(portY);
            Starling.Dom.Element? stickyParent = null;
            for (var ancestor = box.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (ancestor.Element is not null && PropsOf(ancestor).Kind == PositionKind.Sticky)
                {
                    stickyParent = ancestor.Element;
                    break;
                }
            }

            Starling.Dom.Element? stickyCbParent = null;
            for (var ancestor = cbBox; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (ancestor.Element is not null && PropsOf(ancestor).Kind == PositionKind.Sticky)
                {
                    stickyCbParent = ancestor.Element;
                    break;
                }
            }

            scrollStore.RecordSticky(stickyEl, new Scroll.StickyPlacement
            {
                X = new Scroll.StickyAxisConstraints
                {
                    Natural = logicalNaturalX,
                    Size = naturalWidth,
                    CbStart = cbLogicalX0,
                    CbEnd = cbLogicalX1,
                    CbAfterScrollerOverflow = scrollerXBox is not null && ReferenceEquals(cbBox, scrollerXBox),
                    PortExtent = portX,
                    MarginStart = revX ? box.Margin.Right : box.Margin.Left,
                    MarginEnd = revX ? box.Margin.Left : box.Margin.Right,
                    StartInset = revX ? rightPx : leftPx,
                    EndInset = revX ? leftPx : rightPx,
                    Scroller = scrollerXBox?.Element,
                    Reversed = revX,
                    FixedToViewport = fixedX,
                    ScrollerPaddingStart = scrollX.PadLeft,
                    ScrollerPaddingEnd = scrollerXBox?.Padding.Right ?? 0,
                },
                Y = new Scroll.StickyAxisConstraints
                {
                    Natural = logicalNaturalY,
                    Size = naturalHeight,
                    CbStart = cbLogicalY0,
                    CbEnd = cbLogicalY1,
                    CbAfterScrollerOverflow = scrollerYBox is not null && ReferenceEquals(cbBox, scrollerYBox),
                    PortExtent = portY,
                    MarginStart = revY ? box.Margin.Bottom : box.Margin.Top,
                    MarginEnd = revY ? box.Margin.Top : box.Margin.Bottom,
                    StartInset = revY ? bottomPx : topPx,
                    EndInset = revY ? topPx : bottomPx,
                    Scroller = scrollerYBox?.Element,
                    Reversed = revY,
                    FixedToViewport = fixedY,
                    ScrollerPaddingStart = scrollY.PadTop,
                    ScrollerPaddingEnd = scrollerYBox?.Padding.Bottom ?? 0,
                },
                StickyParent = stickyParent,
                StickyCbParent = stickyCbParent,
            });
        }

        // If this box is out-of-flow, position it now. The containing block
        // is the top-of-stack ancestor for absolute. For fixed it is the
        // nearest ancestor that contains fixed descendants, else the viewport.
        box.FixedToViewport = false;
        box.SetContainingBlock(outOfFlow: false, containingBlock: null);
        if (props.IsOutOfFlow)
        {
            ContainingBlock? found = null;
            foreach (var ancestor in ancestorStack)
            {
                if (box.InTopLayer)
                {
                    break;
                }
                if (props.Kind != PositionKind.Fixed || ancestor.ContainsFixed)
                {
                    found = ancestor;
                    break;
                }
            }

            box.FixedToViewport = props.Kind == PositionKind.Fixed && found is null;
            box.SetContainingBlock(outOfFlow: true, found?.Box);
            var cb = found?.PaddingBox ?? _initialContainingBlock;
            var containingStyle = found?.Box.Style ?? initialStyle;
            if (found?.Fragments is { Count: > 1 } fragments
                && SelectContainingFragment(props, fragments, ModeOf(containingStyle), containingStyle) is { } selected)
            {
                cb = selected;
            }
            List<Rect>? containingFragments = null;
            if (found is { } foundInline && TryInlineContainingBlock(foundInline.Box, out var inlineBlock) && inlineBlock.Columns is { } inlineColumns)
            {
                containingFragments = inlineColumns;
            }
            if (found is { Box.GridPositioningTracks: { } grid } gridBlock)
            {
                cb = grid.ContainingArea(box.Style, cb, gridBlock.Box.Padding);
            }
            if (box.Parent is { GridPositioningTracks: { } parentGrid } gridParent)
            {
                var fromRight = parentGrid.Horizontal.Reversed;
                var fromBottom = parentGrid.Vertical.Reversed;
                var width = gridParent.Frame.Width - gridParent.Border.Horizontal - gridParent.Padding.Horizontal;
                var height = gridParent.Frame.Height - gridParent.Border.Vertical - gridParent.Padding.Vertical;
                var x = fromRight ? width : 0;
                var y = fromBottom ? height : 0;
                if (ReferenceEquals(found?.Box, gridParent))
                {
                    x = fromRight ? Math.Min(x, cb.Right - parentContentOriginX) : cb.X - parentContentOriginX;
                    y = fromBottom ? Math.Min(y, cb.Bottom - parentContentOriginY) : cb.Y - parentContentOriginY;
                }

                box.SetStaticPosition(x, y, fromRight, fromBottom);
            }

            var originalStyle = box.Style;
            try
            {
                var context = new PlacementContext(cb, parentContentOriginX, parentContentOriginY, initialStyle, containingStyle);
                if (originalStyle?.Get(PropertyId.PositionTryFallbacks) is CssValueList options)
                {
                    (props, cb) = TryOptions(box, context, originalStyle, options.Values);
                }
                else
                {
                    var placement = ResolveAnchors(box, containingStyle, ref props, ref cb);
                    PlaceCandidate(box, context, props, cb, placement);
                }
                ResolveAnchorVisibility(box, context, props, cb);
            }
            finally
            {
                // Keep the queries for subsequent layouts with new anchor dimensions.
                box.Style = originalStyle;
            }

            if (box.Parent is { Kind: not BoxKind.AnonymousBlock } parent && BlockLayout.IsFlexContainer(parent.Style))
            {
                var staticX = props.Left.Resolve(cb.Width) is null && props.Right.Resolve(cb.Width) is null;
                var staticY = props.Top.Resolve(cb.Height) is null && props.Bottom.Resolve(cb.Height) is null;
                if (staticX || staticY)
                {
                    var (x, y) = Flex.FlexLayout.StaticPosition(parent, box, _viewport);
                    box.Frame = box.Frame with
                    {
                        X = staticX ? x + box.Margin.Left : box.Frame.X,
                        Y = staticY ? y + box.Margin.Top : box.Frame.Y,
                    };
                }
            }

            if (containingFragments is { Count: > 1 })
            {
                FragmentInlineColumns(box, containingFragments, parentContentOriginX, parentContentOriginY);
            }

            // The placement re-laid this box wholesale (out-of-flow boxes have
            // no reuse key), so its scroll-extent chain is stale and an
            // out-of-flow scroller owes a scoped re-measure. Conservative on
            // purpose: when nothing changed, the re-measure overwrites
            // identical geometry.
            _block.NoteRelaid(box);

            // The placement laid the contents out again at their natural positions, after pass 1 shifted them.
            ApplyRelativeOffsetsToDescendants(box);

            // After placing, the box's frame is in *parent content* coords,
            // and we want to recurse into its children using its NEW
            // padding-box as their containing block. Recompute.
            borderBoxDocX = parentContentOriginX + box.Frame.X;
            borderBoxDocY = parentContentOriginY + box.Frame.Y;
            paddingBoxRect = new Rect(
                borderBoxDocX + box.Border.Left,
                borderBoxDocY + box.Border.Top,
                box.Frame.Width - box.Border.Horizontal,
                box.Frame.Height - box.Border.Vertical);
            contentOriginX = paddingBoxRect.X + box.Padding.Left;
            contentOriginY = paddingBoxRect.Y + box.Padding.Top;
        }

        if (box.IsBlockInInline)
        {
            PushInlineAncestors(box, parentContentOriginX, parentContentOriginY, ancestorStack);
        }

        // Push the padding-box rect for *this* box if it establishes a
        // containing block for absolute or fixed descendants.
        var containsFixed = ContainsFixedDescendants(box, box.Style);
        if (props.IsContainingBlockForAbsolute || containsFixed)
        {
            var fragments = containingBlockFragments;
            if (box is not InlineBox && box.BlockFragments is { Count: > 1 } blockFragments)
            {
                var list = new List<Rect>(blockFragments.Count);
                foreach (var fragment in blockFragments)
                {
                    var edges = fragment.SliceEdges(box.Border);
                    list.Add(new Rect(
                        borderBoxDocX + fragment.BorderBox.X + edges.Left,
                        borderBoxDocY + fragment.BorderBox.Y + edges.Top,
                        fragment.BorderBox.Width - edges.Horizontal,
                        fragment.BorderBox.Height - edges.Vertical));
                }

                fragments = list;
            }

            ancestorStack.Push(new ContainingBlock(box, paddingBoxRect, containsFixed, fragments));
        }

        // A scroll container rebinds sticky descendants to itself: they stick
        // against the FIRST scroller up the chain, and outer scrollers move
        // this whole subtree (constraints included) for free.
        if (_scroll is not null && StickyLayout.IsScrollContainer(box))
        {
            scroller = box;
            scrollerPadX = paddingBoxRect.X;
            scrollerPadY = paddingBoxRect.Y;
        }

        return new Origins(contentOriginX, contentOriginY, scroller, scrollerPadX, scrollerPadY);
    }

    /// <summary>
    /// Compute the used frame for a <c>position: absolute</c> or <c>fixed</c>
    /// element, lay out its descendants at the resolved width, and write the
    /// final <see cref="Box.Box.Frame"/> in parent-content-box coordinates.
    /// </summary>
    private void PlaceAbsoluteOrFixed(
        Box.Box box,
        PositionedProps props,
        Rect cbDocRect,
        double parentContentOriginX,
        double parentContentOriginY,
        StaticAxis staticX,
        StaticAxis staticY,
        ComputedStyle? containingStyle,
        AnchorPlacement? placement)
    {
        var containingMode = ModeOf(containingStyle);
        ResolveBoxModel(box, containingMode is WritingMode.HorizontalTb ? cbDocRect.Width : cbDocRect.Height);

        var (xAxis, yAxis) = PositionedAlignment(box, props.Kind, containingMode, containingStyle);
        if (placement is { } p)
        {
            xAxis = p.Apply(xAxis, horizontal: true);
            yAxis = p.Apply(yAxis, horizontal: false);
        }
        (staticX, staticY) = RefineInlineStaticPosition(box, cbDocRect, parentContentOriginY, staticX, staticY);
        (staticX, staticY) = RefineFlexStaticPosition(box, cbDocRect, parentContentOriginX, parentContentOriginY, staticX, staticY);
        var ratioSize = PreferredRatioSize(box, props, cbDocRect, xAxis, yAxis);
        if (ModeOf(box.Style) is not WritingMode.HorizontalTb)
        {
            PlaceVertical(box, props, cbDocRect, parentContentOriginX, parentContentOriginY, staticX, staticY,
                xAxis, yAxis, ratioSize);
            return;
        }

        var horizontalEdges = box.Padding.Horizontal + box.Border.Horizontal;
        var verticalEdges = box.Padding.Vertical + box.Border.Vertical;
        var (leftInset, rightInset) = ResolveInsets(props.Left, props.Right, cbDocRect.Width, xAxis.Reversed);
        var (topInset, bottomInset) = ResolveInsets(props.Top, props.Bottom, cbDocRect.Height, yAxis.Reversed);

        // A definite block size can determine a descendant's intrinsic
        // contribution through a percentage height and preferred ratio.
        // css-sizing-3 §4.2: stretch resolves against the space the insets and
        // static position leave; a stretch() height fills its own argument.
        var stretchSpaceX = staticX.Available(leftInset, rightInset, cbDocRect.Width);
        var stretchSpaceY = staticY.Available(topInset, bottomInset, cbDocRect.Height);
        var stretchWidth = Math.Max(0, stretchSpaceX - box.Margin.Horizontal - horizontalEdges);
        var heightValue = box.Style?.Get(PropertyId.Height);
        var contentHeight = ratioSize?.Height
            ?? BlockLayout.StretchInlineHeight(box, Math.Max(0, stretchSpaceY), cbDocRect.Height, _viewport)
            ?? BlockLayout.ContentBoxSize(box, BlockLayout.ResolveLength(box.Style, PropertyId.Height, cbDocRect.Height, _viewport, allowAuto: true), horizontal: false);
        if (contentHeight is null && yAxis.Stretch && topInset is { } t && bottomInset is { } b
            && !IsIntrinsicKeyword(heightValue))
        {
            contentHeight = Math.Max(0, cbDocRect.Height - t - b - box.Margin.Vertical - verticalEdges);
        }
        if (contentHeight is { } definite)
        {
            contentHeight = _block.ClampHeight(box, definite, cbDocRect.Height, Math.Max(0, stretchSpaceY));
        }

        var availableWidth = Math.Max(0, cbDocRect.Width - (leftInset ?? 0) - (rightInset ?? 0)
            - box.Margin.Horizontal - horizontalEdges);
        var width = ratioSize?.Width
            ?? BlockLayout.StretchInlineWidth(box, Math.Max(0, stretchSpaceX), cbDocRect.Width, _viewport)
            ?? BlockLayout.ContentBoxSize(box, BlockLayout.ResolveLength(box.Style, PropertyId.Width, cbDocRect.Width, _viewport, allowAuto: true), horizontal: true)
            ?? IntrinsicWidth(box, cbDocRect, availableWidth);
        if (width is null)
        {
            // A ratio alone fills the available width. Clamp it below against
            // the original containing block, before transferring the ratio.
            if ((xAxis.Stretch && leftInset is not null && rightInset is not null)
                || (box is ImageBox { Natural: NaturalDimensions.RatioOnly } && contentHeight is null))
            {
                width = availableWidth;
            }
            else if (box is ImageBox image)
            {
                width = _block.PositionedReplacedSize(image, cbDocRect.Width, cbDocRect.Height).Width;
            }
            else
            {
                width = Math.Max(ShrinkToFitWidth(box, stretchWidth, cbDocRect.Width, contentHeight), _block.InputContentWidth(box));
            }
        }

        var contentWidth = _block.ClampWidth(box, width.Value, availableWidth, cbDocRect.Width, stretchWidth);
        var isTable = Table.TableLayout.IsTable(box);
        if (isTable)
        {
            contentWidth = Math.Max(contentWidth, _block.MinContentWidth(box, cbDocRect.Width));
        }
        var (left, usedWidth, marginLeft, marginRight) = ResolveAxis(
            props.Left, props.Right, cbDocRect.X, cbDocRect.Width, contentWidth + horizontalEdges,
            box.Margin.Left, box.Margin.Right,
            IsAutoMargin(box, PropertyId.MarginLeft), IsAutoMargin(box, PropertyId.MarginRight),
            staticX, xAxis);

        var naturalHeight = _block.LayoutItem(box, contentWidth, contentHeight, subgrid: default);

        // CSS 2.1 §10.6.5 — a replaced element (e.g. <img>) with height:auto takes
        // its height from the intrinsic ratio at the used width, NOT from the
        // content height or the insets. Without this, an absolutely-positioned
        // image (e.g. the hero's decorative "echo" birds) collapsed to h=0.
        if (box is Box.ImageBox img && contentHeight is null)
        {
            var iw = img.IntrinsicWidth > 0 ? img.IntrinsicWidth : 1;
            var ih = img.IntrinsicHeight > 0 ? img.IntrinsicHeight : 1;
            var replacedContentW = System.Math.Max(0, usedWidth - box.Padding.Horizontal - box.Border.Horizontal);
            naturalHeight = img.Natural == Box.NaturalDimensions.None ? img.IntrinsicHeight : replacedContentW * (ih / iw);
        }

        // CSS 2.1 §10.7. Resolve anchoring and auto margins at the constrained
        // height, including when the insets supplied the tentative height.
        var constrainedHeight = contentHeight ?? _block.ClampHeight(box, naturalHeight, cbDocRect.Height, Math.Max(0, stretchSpaceY));
        if (isTable)
        {
            constrainedHeight = Math.Max(constrainedHeight, naturalHeight);
        }
        constrainedHeight = ClampIntrinsicHeight(box, constrainedHeight, naturalHeight);
        if ((contentHeight is null ? constrainedHeight != naturalHeight : constrainedHeight != contentHeight)
            && (BlockLayout.IsFlexContainer(box.Style) || BlockLayout.IsGridContainer(box.Style)))
        {
            _block.LayoutItem(box, contentWidth, constrainedHeight, subgrid: default);
        }

        var (top, usedHeight, marginTop, marginBottom) = ResolveAxis(
            startInset: props.Top,
            endInset: props.Bottom,
            cbStart: cbDocRect.Y,
            cbExtent: cbDocRect.Height,
            explicitSize: constrainedHeight + verticalEdges,
            startMargin: box.Margin.Top,
            endMargin: box.Margin.Bottom,
            startMarginAuto: IsAutoMargin(box, PropertyId.MarginTop),
            endMarginAuto: IsAutoMargin(box, PropertyId.MarginBottom),
            fallback: staticY, alignment: yAxis);
        box.Margin = new Edges(marginTop, marginRight, marginBottom, marginLeft);

        // Document-space top-left of the element's *border box*.
        var docX = left + box.Margin.Left;
        var docY = top + box.Margin.Top;

        // Translate into parent-content-box coordinates.
        box.Frame = new Rect(
            docX - parentContentOriginX,
            docY - parentContentOriginY,
            usedWidth,
            usedHeight);
    }

    private void PlaceVertical(
        Box.Box box,
        PositionedProps props,
        Rect containingRect,
        double parentContentOriginX,
        double parentContentOriginY,
        StaticAxis staticX,
        StaticAxis staticY,
        AxisAlignment xAxis,
        AxisAlignment yAxis,
        Size? ratioSize)
    {
        var (widthBasis, heightBasis) = (containingRect.Width, containingRect.Height);
        var (left, right) = ResolveInsets(props.Left, props.Right, widthBasis, xAxis.Reversed);
        var (top, bottom) = ResolveInsets(props.Top, props.Bottom, heightBasis, yAxis.Reversed);
        var horizontalEdges = box.Padding.Horizontal + box.Border.Horizontal;
        var verticalEdges = box.Padding.Vertical + box.Border.Vertical;
        var availableWidth = Math.Max(0, staticX.Available(left, right, widthBasis) - box.Margin.Horizontal - horizontalEdges);
        var availableHeight = Math.Max(0, staticY.Available(top, bottom, heightBasis) - box.Margin.Vertical - verticalEdges);

        double contentWidth, contentHeight;
        if (box is Box.ImageBox image)
        {
            var (width, height) = _block.PositionedReplacedSize(image, widthBasis, heightBasis);
            if (ratioSize is { } specified)
            {
                (width, height) = (specified.Width, specified.Height);
            }
            else
            {
                if (xAxis.Stretch && left.HasValue && right.HasValue && image.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" })
                {
                    width = availableWidth;
                }
                if (yAxis.Stretch && top.HasValue && bottom.HasValue && image.Style?.Get(PropertyId.Height) is CssKeyword { Name: "auto" })
                {
                    height = availableHeight;
                }
            }
            contentWidth = ClampSize(box, width, widthBasis, horizontal: true);
            contentHeight = ClampSize(box, height, heightBasis, horizontal: false);
        }
        else
        {
            // In vertical writing modes the inline size is physical height. It determines
            // the number of columns and therefore the natural block size (physical width).
            var height = ratioSize?.Height
                ?? BlockLayout.StretchInlineHeight(box, staticY.Available(top, bottom, heightBasis), heightBasis, _viewport)
                ?? BlockLayout.ContentBoxSize(box,
                BlockLayout.ResolveLength(box.Style, PropertyId.Height, heightBasis, _viewport, allowAuto: true),
                horizontal: false);
            var heightValue = box.Style?.Get(PropertyId.Height);
            var width = ratioSize?.Width
                ?? BlockLayout.StretchInlineWidth(box, staticX.Available(left, right, widthBasis), widthBasis, _viewport)
                ?? BlockLayout.ContentBoxSize(box,
                BlockLayout.ResolveLength(box.Style, PropertyId.Width, widthBasis, _viewport, allowAuto: true),
                horizontal: true);
            if (width is null && xAxis.Stretch && left.HasValue && right.HasValue && !IsIntrinsicKeyword(box.Style?.Get(PropertyId.Width)))
            {
                width = availableWidth;
            }

            var usesVerticalBlockFlow = !BlockLayout.IsFlexContainer(box.Style) && !BlockLayout.IsGridContainer(box.Style)
                && !Table.TableLayout.IsTable(box);
            (double Min, double Max)? intrinsic = null;

            double ResolveIntrinsic(CssValue? value, double stretch)
            {
                if (!usesVerticalBlockFlow)
                {
                    return _block.LayoutItem(box, width ?? availableWidth, null, subgrid: default, measure: true);
                }

                var (min, max) = intrinsic ??= _block.VerticalIntrinsicInlineSizes(box, availableWidth, width);
                return value switch
                {
                    CssKeyword { Name: "min-content" } => min,
                    CssKeyword { Name: "max-content" } => max,
                    CssFunctionValue { Name: "fit-content", Arguments: [CssLength length] }
                        => System.Math.Min(max, System.Math.Max(min, BlockLayout.ToPx(length, _viewport))),
                    CssFunctionValue { Name: "fit-content", Arguments: [CssPercentage percent] }
                        => System.Math.Min(max, System.Math.Max(min, heightBasis * percent.Value / 100d)),
                    _ => System.Math.Min(max, System.Math.Max(min, stretch)),
                };
            }

            var minHeightValue = box.Style?.Get(PropertyId.MinHeight);
            var maxHeightValue = box.Style?.Get(PropertyId.MaxHeight);
            contentHeight = height ?? (yAxis.Stretch && top.HasValue && bottom.HasValue && !IsIntrinsicKeyword(heightValue)
                ? availableHeight
                : ResolveIntrinsic(heightValue, availableHeight));
            contentHeight = ClampSize(box, contentHeight, heightBasis, horizontal: false,
                min: IsIntrinsicKeyword(minHeightValue) ? ResolveIntrinsic(minHeightValue, availableHeight) : null,
                max: IsIntrinsicKeyword(maxHeightValue) ? ResolveIntrinsic(maxHeightValue, availableHeight) : null);

            var naturalWidth = width ?? (usesVerticalBlockFlow
                ? _block.LayoutVerticalItem(box, contentHeight, null, availableWidth, measure: true)
                : _block.FitContentWidth(box, availableWidth, widthBasis, contentHeight));
            contentWidth = ClampSize(box, naturalWidth, widthBasis, horizontal: true);
            if (Table.TableLayout.IsTable(box))
            {
                contentWidth = Math.Max(contentWidth, _block.MinContentWidth(box, widthBasis));
            }
            if (usesVerticalBlockFlow)
            {
                _block.LayoutVerticalItem(box, contentHeight, contentWidth, availableWidth, measure: false);
            }
            else
            {
                var naturalHeight = _block.LayoutItem(box, contentWidth, contentHeight, subgrid: default);
                if (Table.TableLayout.IsTable(box))
                {
                    contentHeight = Math.Max(contentHeight, naturalHeight);
                }
            }
        }

        var (x, usedWidth, marginLeft, marginRight) = ResolveAxis(
            props.Left, props.Right, containingRect.X, widthBasis, contentWidth + horizontalEdges,
            box.Margin.Left, box.Margin.Right,
            IsAutoMargin(box, PropertyId.MarginLeft), IsAutoMargin(box, PropertyId.MarginRight),
            staticX, xAxis);
        var (y, usedHeight, marginTop, marginBottom) = ResolveAxis(
            props.Top, props.Bottom, containingRect.Y, heightBasis, contentHeight + verticalEdges,
            box.Margin.Top, box.Margin.Bottom,
            IsAutoMargin(box, PropertyId.MarginTop), IsAutoMargin(box, PropertyId.MarginBottom),
            staticY, yAxis);
        box.Margin = new Edges(marginTop, marginRight, marginBottom, marginLeft);
        box.Frame = new Rect(x + marginLeft - parentContentOriginX, y + marginTop - parentContentOriginY,
            usedWidth, usedHeight);
    }

    private double ClampSize(Box.Box box, double size, double basis, bool horizontal, double? min = null, double? max = null)
    {
        var minProp = horizontal ? PropertyId.MinWidth : PropertyId.MinHeight;
        var maxProp = horizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight;
        min ??= BlockLayout.ContentBoxSize(box, BlockLayout.ResolveLength(box.Style, minProp, basis, _viewport), horizontal);
        max ??= BlockLayout.ContentBoxSize(box, BlockLayout.ResolveMaxLength(box.Style, maxProp, basis, _viewport), horizontal);
        return System.Math.Max(min ?? 0, System.Math.Min(max ?? double.PositiveInfinity, size));
    }

    private static (bool X, bool Y) ReversedAxes(WritingMode mode, ComputedStyle? style)
    {
        var rtl = style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        return mode is WritingMode.HorizontalTb ? (rtl, false)
            : (mode is WritingMode.VerticalRl or WritingMode.SidewaysRl, rtl ^ (mode is WritingMode.SidewaysLr));
    }

    private static WritingMode ModeOf(ComputedStyle? style) => (style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name switch
    {
        "vertical-rl" => WritingMode.VerticalRl,
        "vertical-lr" => WritingMode.VerticalLr,
        "sideways-rl" => WritingMode.SidewaysRl,
        "sideways-lr" => WritingMode.SidewaysLr,
        _ => WritingMode.HorizontalTb,
    };

    /// <summary>
    /// True when <paramref name="box"/> is the containing block for fixed
    /// descendants as well as absolute ones: a transform, perspective,
    /// preserve-3d, filter or backdrop filter (css-transforms-1 §2,
    /// css-transforms-2 §5 and §6, filter-effects-1 §5, filter-effects-2 §3),
    /// layout or paint containment (css-contain-2 §3.2, §3.4), or a
    /// <c>will-change</c> naming one of these properties (css-will-change-1 §2).
    /// Non-atomic inline boxes do not take transforms or containment.
    /// </summary>
    internal static bool ContainsFixedDescendants(Box.Box box, ComputedStyle? style)
    {
        if (box.Kind is BoxKind.Text or BoxKind.AnonymousBlock || box.Element is null || style is null)
        {
            return false;
        }

        if (box.Kind == BoxKind.Inline && style.Get(PropertyId.Display) is CssKeyword { Name: "inline" })
        {
            // CSS Filter Effects 1 §5 applies to every element, including
            // non-atomic inlines; transforms and containment do not.
            return !IsKeyword(style.Get(PropertyId.Filter), "none")
                || !IsKeyword(style.Get(PropertyId.BackdropFilter), "none");
        }

        return !IsKeyword(style.Get(PropertyId.Transform), "none")
            || !IsKeyword(style.Get(PropertyId.Translate), "none")
            || !IsKeyword(style.Get(PropertyId.Scale), "none")
            || !IsKeyword(style.Get(PropertyId.Rotate), "none")
            || !IsKeyword(style.Get(PropertyId.Perspective), "none")
            || IsKeyword(style.Get(PropertyId.TransformStyle), "preserve-3d")
            || (BoxTransform.HidesBackface(style) && BoxTransform.ThreeDContextParent(box, TransformInputs.LayoutStyles) is not null)
            || !IsKeyword(style.Get(PropertyId.Filter), "none")
            || !IsKeyword(style.Get(PropertyId.BackdropFilter), "none")
            || box.HasLayoutOrPaintContainment(style)
            || style.WillChange(WillChangeKeywords);

        static bool IsKeyword(CssValue? value, string name)
            => value is null || value is CssKeyword k && k.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase);
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> WillChangeKeywords =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(
            ["transform", "translate", "scale", "rotate", "perspective", "transform-style", "filter", "backdrop-filter", "contain"],
            System.StringComparer.OrdinalIgnoreCase);

    /// <summary>An ancestor's padding box that positioned descendants resolve
    /// against, and whether fixed descendants use it too.</summary>
    private readonly record struct ContainingBlock(Box.Box Box, Rect PaddingBox, bool ContainsFixed,
        IReadOnlyList<Rect>? Fragments = null);

    // A fragmented containing block has one padding box per fragment. The
    // block-axis inset selects the fragment at that edge of the block flow.
    private static Rect? SelectContainingFragment(PositionedProps props, IReadOnlyList<Rect> fragments,
        WritingMode mode, ComputedStyle? style)
    {
        Inset start, end;
        if (mode is WritingMode.HorizontalTb)
        {
            start = props.Top;
            end = props.Bottom;
        }
        else
        {
            var (reverseX, _) = ReversedAxes(mode, style);
            start = reverseX ? props.Right : props.Left;
            end = reverseX ? props.Left : props.Right;
        }

        var startSet = start.Resolve(1) is not null;
        var endSet = end.Resolve(1) is not null;
        if (startSet && !endSet)
        {
            return fragments[0];
        }

        if (endSet && !startSet)
        {
            return fragments[^1];
        }

        return null;
    }

    /// <summary>
    /// A text box shares the style of the element box that holds it, and that
    /// box is positioned itself, so the text box is never positioned again.
    /// </summary>
    private PositionedProps PropsOf(Box.Box box)
        => box is Box.TextBox || box.Style is not { PositionScheme: not Css.Values.PositionScheme.Static } style
            ? PositionedProps.Static
            : PositionParser.Parse(style, _viewport);

    // CSS 2.1 §9.2.1.1 splits an inline around an in-flow block. The pieces
    // stay the DOM ancestor's boxes, so a block-in-inline subtree still
    // resolves positioned inline ancestors through the sibling pieces.
    private void PushInlineAncestors(Box.Box box, double parentContentX, double parentContentY, Stack<ContainingBlock> ancestorStack)
    {
        if (box.Element is not { } element || box.Parent is not { } parent)
        {
            return;
        }

        List<ContainingBlock>? found = null;
        for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            List<InlineBox>? pieces = null;
            foreach (var sibling in parent.Children)
            {
                if (sibling is AnonymousBlockBox or InlineBox)
                {
                    CollectSplitInlinePieces(sibling, ancestor, ref pieces);
                }
            }

            if (pieces is null)
            {
                continue;
            }

            Rect? bounds = null;
            Box.Box? representative = null;
            var containsFixed = false;
            foreach (var piece in pieces)
            {
                var x = parentContentX + piece.Frame.X + piece.Border.Left;
                var y = parentContentY + piece.Frame.Y + piece.Border.Top;
                var rect = new Rect(x, y, piece.Frame.Width - piece.Border.Horizontal,
                    piece.Frame.Height - piece.Border.Vertical);
                if (bounds is { } existing)
                {
                    var left = System.Math.Min(existing.X, rect.X);
                    var top = System.Math.Min(existing.Y, rect.Y);
                    rect = new Rect(left, top, System.Math.Max(existing.Right, rect.Right) - left,
                        System.Math.Max(existing.Bottom, rect.Bottom) - top);
                }

                bounds = rect;
                representative ??= piece;
                containsFixed |= ContainsFixedDescendants(piece, piece.Style);
            }

            if (bounds is not { } paddingBox || representative is null
                || (!PropsOf(representative).IsContainingBlockForAbsolute && !containsFixed))
            {
                continue;
            }

            (found ??= []).Add(new ContainingBlock(representative, paddingBox, containsFixed));
        }

        if (found is null)
        {
            return;
        }

        for (var i = found.Count - 1; i >= 0; i--)
        {
            ancestorStack.Push(found[i]);
        }
    }

    private static void CollectSplitInlinePieces(Box.Box node, Starling.Dom.Element element, ref List<InlineBox>? pieces)
    {
        if (node is InlineBox inline && inline.IsInlineSplitPiece && ReferenceEquals(inline.Element, element))
        {
            (pieces ??= []).Add(inline);
        }

        foreach (var child in node.Children)
        {
            if (child is AnonymousBlockBox or InlineBox)
            {
                CollectSplitInlinePieces(child, element, ref pieces);
            }
        }
    }

    // A block-level out-of-flow box in an inline formatting context sits
    // below the line boxes before it (CSS 2.1 §10.3.7).
    private static (StaticAxis X, StaticAxis Y) RefineInlineStaticPosition(
        Box.Box box, Rect cb, double parentY, StaticAxis x, StaticAxis y)
    {
        if (box.Parent is not { Kind: BoxKind.AnonymousBlock } parent
            || BlockLayout.IsInlineLevelOutOfFlow(box) || ModeOf(parent.Style) is not WritingMode.HorizontalTb)
        {
            return (x, y);
        }

        var bottom = 0d;
        foreach (var child in parent.Children)
        {
            if (ReferenceEquals(child, box))
            {
                break;
            }

            if (child is TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    bottom = System.Math.Max(bottom, fragment.Y + fragment.Height);
                }
            }
            else if (child.Kind == BoxKind.Inline && !BlockLayout.IsOutOfFlow(child.Style))
            {
                bottom = System.Math.Max(bottom, child.Frame.Y + child.Frame.Height);
            }
        }

        return bottom > 0
            ? (x, StaticAxis.AtEdge(parentY + bottom, false, cb.Y, cb.Height))
            : (x, y);
    }

    // CSS Flexbox §4.1 aligns the static position of an abspos child of a
    // flex container as the hypothetical sole item. The alignment picks the
    // static-position rectangle's anchor, which sets the available space for
    // automatic sizing through CSS Align 3.
    private (StaticAxis X, StaticAxis Y) RefineFlexStaticPosition(
        Box.Box box, Rect cb, double parentX, double parentY, StaticAxis x, StaticAxis y)
    {
        if (box.InTopLayer || box.Parent is not { } parent || parent.Kind == BoxKind.AnonymousBlock
            || parent.Style is not { } parentStyle || !BlockLayout.IsFlexContainer(parentStyle))
        {
            return (x, y);
        }

        var width = System.Math.Max(0, parent.Frame.Width - parent.Border.Horizontal - parent.Padding.Horizontal);
        var height = System.Math.Max(0, parent.Frame.Height - parent.Border.Vertical - parent.Padding.Vertical);
        var props = Flex.FlexParser.ParseContainer(parentStyle, width, height, _viewport);
        var align = Flex.FlexParser.ParseItem(box.Style).AlignSelf ?? props.Align;
        var main = MainFraction(props.Justify.Value, props.Axes.MainIsReversed);
        var cross = CrossFraction(align.Value, props.Axes, box.Style);
        return props.Axes.MainIsHorizontal
            ? (Axis(parentX, width, cb.X, cb.Width, main), Axis(parentY, height, cb.Y, cb.Height, cross))
            : (Axis(parentX, width, cb.X, cb.Width, cross), Axis(parentY, height, cb.Y, cb.Height, main));

        static double MainFraction(Flex.JustifyContent justify, bool reversed) => justify switch
        {
            Flex.JustifyContent.FlexEnd => reversed ? 0 : 1,
            Flex.JustifyContent.Center or Flex.JustifyContent.SpaceAround or Flex.JustifyContent.SpaceEvenly => 0.5,
            _ => reversed ? 1 : 0,
        };

        static double CrossFraction(Flex.AlignItems align, Flex.FlexAxes axes, ComputedStyle? style) => align switch
        {
            Flex.AlignItems.Center => 0.5,
            Flex.AlignItems.FlexEnd or Flex.AlignItems.End or Flex.AlignItems.LastBaseline => axes.CrossIsReversed ? 0 : 1,
            Flex.AlignItems.SelfStart => Flex.FlexParser.SelfStartIsCrossEnd(style, axes) ? 1 : 0,
            Flex.AlignItems.SelfEnd => Flex.FlexParser.SelfStartIsCrossEnd(style, axes) ? 0 : 1,
            _ => axes.CrossIsReversed ? 1 : 0,
        };

        static StaticAxis Axis(double low, double span, double cbStart, double cbExtent, double fraction)
        {
            var anchor = low + fraction * span;
            var before = anchor - cbStart;
            var after = cbStart + cbExtent - anchor;
            var available = fraction switch
            {
                0 => after,
                1 => before,
                _ => 2 * System.Math.Min(before, after),
            };
            return new StaticAxis(anchor, fraction, System.Math.Max(0, available));
        }
    }

    // CSS Position 3 §4.3: a negative inset-modified containing block is
    // floored at zero by adjusting the weaker inset — the logical end edge.
    private static (double? Start, double? End) ResolveInsets(
        Inset startInset, Inset endInset, double cbExtent, bool reversed)
    {
        var start = startInset.Resolve(cbExtent);
        var end = endInset.Resolve(cbExtent);
        if (start is { } s && end is { } e && s + e > cbExtent)
        {
            if (reversed)
            {
                start = cbExtent - e;
            }
            else
            {
                end = cbExtent - s;
            }
        }

        return (start, end);
    }

    // CSS Position 3 §§4.2–4.3. Both definite insets allow alignment.
    // Otherwise the single stronger inset or the static edge wins.
    private static (double Start, double UsedSize, double StartMargin, double EndMargin) ResolveAxis(
        Inset startInset, Inset endInset, double cbStart, double cbExtent, double explicitSize,
        double startMargin, double endMargin, bool startMarginAuto, bool endMarginAuto,
        StaticAxis fallback, AxisAlignment alignment)
    {
        var (s, e) = ResolveInsets(startInset, endInset, cbExtent, alignment.Reversed);
        var size = Math.Max(0, explicitSize);
        var marginBox = startMargin + size + endMargin;
        double start;
        if (s is null && e is null)
        {
            start = fallback.Anchor - fallback.Fraction * marginBox;
        }
        else if (s is null)
        {
            start = cbStart + cbExtent - e!.Value - marginBox;
        }
        else if (e is null)
        {
            start = cbStart + s.Value;
        }
        else if ((startMarginAuto || endMarginAuto) && !alignment.IgnoreAutoMargins)
        {
            start = cbStart + s.Value;
            var free = cbExtent - s.Value - e.Value - marginBox;
            if (startMarginAuto && endMarginAuto && (free >= 0 || !alignment.Inline))
            {
                startMargin += free / 2;
                endMargin += free / 2;
            }
            else if (startMarginAuto && (!endMarginAuto || alignment.Reversed))
            {
                startMargin += free;
            }
            else
            {
                endMargin += free;
            }
        }
        else
        {
            start = cbStart + alignment.Coordinate(cbExtent, s.Value, e.Value, marginBox);
        }

        return (start, size, startMargin, endMargin);
    }

    private static bool IsAutoMargin(Box.Box box, PropertyId margin)
        => box.Style?.Get(margin) is CssKeyword { Name: var name } && name.Equals("auto", System.StringComparison.OrdinalIgnoreCase);

    private static bool IsIntrinsicKeyword(CssValue? value)
        => value is CssKeyword { Name: "min-content" or "max-content" or "fit-content" } or CssFunctionValue { Name: "fit-content" };

    /// <summary>
    /// css-sizing-3 §3.2: a min-content, max-content or fit-content width, with the stretch size taken from the
    /// space between the insets, or the containing block when an inset is auto. Null for any other width.
    /// </summary>
    private double? IntrinsicWidth(Box.Box box, Rect cbDocRect, double availableWidth)
    {
        if (box is Box.ImageBox || box.Style?.Get(PropertyId.Width) is not { } width || !IsIntrinsicKeyword(width))
        {
            return null;
        }

        return _block.TryResolveIntrinsicWidth(width, box, availableWidth, cbDocRect.Width, out var resolved)
            ? resolved
            : null;
    }

    // A row flex container's fit-content width can depend on a definite
    // height: a flex item's percentage cross size transfers through its
    // aspect ratio to the main axis.
    private double ShrinkToFitWidth(Box.Box box, double stretch, double containerWidth, double? definiteHeight)
    {
        if (definiteHeight is { } height && stretch > 0 && box.Style is { } style
            && BlockLayout.IsFlexContainer(style)
            && Flex.FlexParser.ParseContainer(style, stretch, height, _viewport).Axes.MainIsHorizontal)
        {
            _block.LayoutItem(box, IntrinsicSizes.ProbeWidth, height, subgrid: default, measure: true);
            return System.Math.Min(IntrinsicSizes.ContentExtent(box, null, true, _block), stretch);
        }

        return _block.FitContentWidth(box, stretch, containerWidth, definiteHeight);
    }

    private static double ClampIntrinsicHeight(Box.Box box, double height, double naturalHeight)
    {
        if (box.Style is not { } style)
        {
            return height;
        }

        if (IsIntrinsicKeyword(style.Get(PropertyId.MaxHeight)))
        {
            height = System.Math.Min(height, naturalHeight);
        }

        if (IsIntrinsicKeyword(style.Get(PropertyId.MinHeight)))
        {
            height = System.Math.Max(height, naturalHeight);
        }

        return height;
    }

    private static (double Width, double Height) ContainingBlockContentSizeOf(Box.Box? parent)
    {
        if (parent is null)
        {
            return (0, 0);
        }

        var contentW = System.Math.Max(0, parent.Frame.Width - parent.Padding.Horizontal - parent.Border.Horizontal);
        var contentH = System.Math.Max(0, parent.Frame.Height - parent.Padding.Vertical - parent.Border.Vertical);
        return (contentW, contentH);
    }

    private void ResolveBoxModel(Box.Box box, double containerWidth)
    {
        // CSS 2.1 §8.3/§8.4 — percentage margins/padding resolve against the
        // containing block's width on all four sides (vertical included).
        box.Margin = new Edges(
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginTop, containerWidth, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginRight, containerWidth, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginBottom, containerWidth, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginLeft, containerWidth, _viewport) ?? 0);

        box.Padding = BlockLayout.ResolvePadding(box.Style, containerWidth, _viewport);

        box.Border = _block.ResolveBoxBorder(box);
    }
}
