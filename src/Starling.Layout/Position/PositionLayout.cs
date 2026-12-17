using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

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
internal sealed class PositionLayout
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

    public PositionLayout(BlockLayout block, Size viewport, Scroll.ScrollStateStore? scrollStore = null)
    {
        _block = block;
        _viewport = viewport;
        _scroll = scrollStore;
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
        PositionOutOfFlow(root);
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
        Stack<(Box.Box Parent, int NextChild)>? pending = null;
        var parent = root;
        var index = 0;
        while (true)
        {
            if (index == parent.Children.Count)
            {
                if (pending is null || !pending.TryPop(out var frame))
                {
                    return;
                }

                (parent, index) = frame;
            }

            var child = parent.Children[index++];
            ApplyRelativeOffset(child);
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
    }

    private void ApplyRelativeOffset(Box.Box box)
    {
        var props = PropsOf(box);
        if (props.Kind is PositionKind.Relative)
        {
            // Percentage basis for top/bottom is the containing block's
            // *height*, and for left/right is its *width*. The containing
            // block for an in-flow element is its parent's content box.
            var (cbWidth, cbHeight) = ContainingBlockContentSizeOf(box.Parent);

            var leftPx = props.Left.Resolve(cbWidth);
            var rightPx = props.Right.Resolve(cbWidth);
            var topPx = props.Top.Resolve(cbHeight);
            var bottomPx = props.Bottom.Resolve(cbHeight);

            // Opposing non-auto insets favor the containing block's start edge.
            var style = box.Parent?.Style;
            var (reverseX, reverseY) = ReversedAxes(ModeOf(style), style);
            var dx = reverseX ? -rightPx ?? leftPx ?? 0 : leftPx ?? -rightPx ?? 0;
            var dy = reverseY ? -bottomPx ?? topPx ?? 0 : topPx ?? -bottomPx ?? 0;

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

        var props = PropsOf(box);

        // Sticky constraints at layout time: natural
        // frame, containing block, resolved insets, and the one scroller this
        // element binds to — everything scroll-time arithmetic needs, all in
        // the scroller's padding-box (scrollport-origin) space. Recorded every
        // pass; the store sweeps entries the pass did not re-record.
        if (_scroll is { } scrollStore && props.Kind == PositionKind.Sticky && box.Element is { } stickyEl)
        {
            var (cbW, cbH) = ContainingBlockContentSizeOf(box.Parent);
            var basis = StickyLayout.PercentageBasis(scroller, _viewport);
            var cbRight = parentContentOriginX + cbW - scrollerPadX;
            var cbBottom = parentContentOriginY + cbH - scrollerPadY;
            // When the containing block IS the bound scroller, the constraint
            // rectangle is the scroller's scrollable area, not its (fixed)
            // content box — otherwise the canonical "sticky header as direct
            // child of the scroller" pins for only contentHeight−natural px
            // and then stops dead mid-scroll. v1 models that as unbounded end
            // edges, exact whenever element+inset fit inside the scrollport.
            if (scroller is not null && ReferenceEquals(box.Parent, scroller))
            {
                cbRight = double.PositiveInfinity;
                cbBottom = double.PositiveInfinity;
            }
            scrollStore.RecordSticky(stickyEl, new Scroll.StickyConstraints(
                NaturalX: borderBoxDocX - scrollerPadX,
                NaturalY: borderBoxDocY - scrollerPadY,
                Width: box.Frame.Width,
                Height: box.Frame.Height,
                CbX: parentContentOriginX - scrollerPadX,
                CbY: parentContentOriginY - scrollerPadY,
                CbRight: cbRight,
                CbBottom: cbBottom,
                Top: props.Top.Resolve(basis.Height),
                Right: props.Right.Resolve(basis.Width),
                Bottom: props.Bottom.Resolve(basis.Height),
                Left: props.Left.Resolve(basis.Width),
                Scroller: scroller?.Element));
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
                if (props.Kind != PositionKind.Fixed || ancestor.ContainsFixed)
                {
                    found = ancestor;
                    break;
                }
            }

            box.FixedToViewport = props.Kind == PositionKind.Fixed && found is null;
            box.SetContainingBlock(outOfFlow: true, found?.Box);
            var cb = found?.PaddingBox ?? _initialContainingBlock;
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
                    x = fromRight ? Math.Min(x, cb.Right - parentContentOriginX) : Math.Max(x, cb.X - parentContentOriginX);
                    y = fromBottom ? Math.Min(y, cb.Bottom - parentContentOriginY) : Math.Max(y, cb.Y - parentContentOriginY);
                }

                box.SetStaticPosition(x, y, fromRight, fromBottom);
            }

            PlaceAbsoluteOrFixed(box, props, cb, parentContentOriginX, parentContentOriginY,
                staticDocX: parentContentOriginX + box.StaticX,
                staticDocY: parentContentOriginY + box.StaticY, containingStyle: found?.Box.Style ?? initialStyle);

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

        // Push the padding-box rect for *this* box if it establishes a
        // containing block for absolute or fixed descendants.
        var containsFixed = ContainsFixedDescendants(box, box.Style);
        if (props.IsContainingBlockForAbsolute || containsFixed)
        {
            ancestorStack.Push(new ContainingBlock(box, paddingBoxRect, containsFixed));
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
        double staticDocX,
        double staticDocY,
        ComputedStyle? containingStyle)
    {
        var containingMode = ModeOf(containingStyle);
        ResolveBoxModel(box, containingMode is WritingMode.HorizontalTb ? cbDocRect.Width : cbDocRect.Height);

        if (ModeOf(box.Style) is not WritingMode.HorizontalTb)
        {
            PlaceVertical(box, props, cbDocRect, parentContentOriginX, parentContentOriginY, staticDocX, staticDocY,
                containingMode, containingStyle);
            return;
        }

        var containingVertical = containingMode is not WritingMode.HorizontalTb;
        var (reverseX, reverseY) = ReversedAxes(containingMode, containingStyle);

        // Resolve explicit width/height (auto → null). ResolveAxis consumes
        // BORDER-BOX sizes, so a resolved content-box width/height gets the
        // box's own padding + border added back — without that, a padded
        // positioned box lost its padding from the frame (and the content
        // width subtraction below removed it a second time).
        var widthResolved = BlockLayout.ContentBoxSize(box, BlockLayout.ResolveLength(box.Style, PropertyId.Width, cbDocRect.Width, _viewport, allowAuto: true), horizontal: true)
            ?? IntrinsicWidth(box, props, cbDocRect)
            ?? (box is Box.ImageBox image
                ? _block.ReplacedSize(image, cbDocRect.Width).Width
                : ShrinkToFitWidth(box, props, cbDocRect, staticDocX));
        var availableWidth = System.Math.Max(0, cbDocRect.Width - box.Margin.Horizontal - box.Padding.Horizontal - box.Border.Horizontal);
        if (widthResolved is { } tentativeWidth)
        {
            widthResolved = _block.ClampWidth(box, tentativeWidth, availableWidth, cbDocRect.Width);
        }
        var heightResolved = BlockLayout.ContentBoxSize(box, BlockLayout.ResolveLength(box.Style, PropertyId.Height, cbDocRect.Height, _viewport, allowAuto: true), horizontal: false);
        if (widthResolved is { } wr)
        {
            widthResolved = wr + box.Padding.Horizontal + box.Border.Horizontal;
        }

        if (heightResolved is { } hr)
        {
            heightResolved = hr + box.Padding.Vertical + box.Border.Vertical;
        }

        // Resolve insets against the containing block's content-box
        // dimensions.
        var marginLeftAuto = IsAutoMargin(box, PropertyId.MarginLeft);
        var marginRightAuto = IsAutoMargin(box, PropertyId.MarginRight);
        var (left, right, usedWidth, marginLeft, marginRight) = ResolveAxis(
            startInset: props.Left,
            endInset: props.Right,
            cbStart: cbDocRect.X,
            cbExtent: cbDocRect.Width,
            explicitSize: widthResolved,
            startMargin: box.Margin.Left,
            endMargin: box.Margin.Right,
            startMarginAuto: marginLeftAuto,
            endMarginAuto: marginRightAuto,
            staticEdge: staticDocX, fromEnd: box.StaticFromRight,
            logicalStartAtEnd: reverseX, isInlineAxis: !containingVertical);

        // CSS 2.1 §10.4: a width that the insets alone set is clamped too.
        var insetContentWidth = System.Math.Max(0, usedWidth - box.Padding.Horizontal - box.Border.Horizontal);
        if (widthResolved is null && _block.ClampWidth(box, insetContentWidth, insetContentWidth, cbDocRect.Width) is var clamped
            && clamped != insetContentWidth)
        {
            (left, right, usedWidth, marginLeft, marginRight) = ResolveAxis(
                startInset: props.Left,
                endInset: props.Right,
                cbStart: cbDocRect.X,
                cbExtent: cbDocRect.Width,
                explicitSize: clamped + box.Padding.Horizontal + box.Border.Horizontal,
                startMargin: box.Margin.Left,
                endMargin: box.Margin.Right,
                startMarginAuto: marginLeftAuto,
                endMarginAuto: marginRightAuto,
                staticEdge: staticDocX, fromEnd: box.StaticFromRight,
                logicalStartAtEnd: reverseX, isInlineAxis: !containingVertical);
        }

        // css-sizing-3: min-content, max-content and fit-content heights are the content height, so two insets
        // do not stretch the box.
        var bothVerticalInsets =
            props.Top.Resolve(cbDocRect.Height) is not null &&
            props.Bottom.Resolve(cbDocRect.Height) is not null &&
            !IsIntrinsicKeyword(box.Style?.Get(PropertyId.Height));

        // CSS 2.1 §10.6.4: a specified height, or an auto height between two
        // set insets, is known before the contents, so the formatting context
        // the box establishes lays out at it: grid rows and flex lines fill it,
        // and percentage heights inside resolve against it.
        double? definiteHeight = heightResolved;
        if (definiteHeight is null && bothVerticalInsets && box is not Box.ImageBox)
        {
            definiteHeight = ResolveAxis(
                startInset: props.Top,
                endInset: props.Bottom,
                cbStart: cbDocRect.Y,
                cbExtent: cbDocRect.Height,
                explicitSize: null,
                startMargin: box.Margin.Top,
                endMargin: box.Margin.Bottom,
                startMarginAuto: false,
                endMarginAuto: false,
                staticEdge: staticDocY, fromEnd: box.StaticFromBottom, logicalStartAtEnd: reverseY, isInlineAxis: true).UsedSize;
        }

        // Lay the contents out at the used width in the formatting context the
        // box establishes (block, flex or grid) for its natural height.
        var contentWidth = System.Math.Max(0, usedWidth - box.Padding.Horizontal - box.Border.Horizontal);
        var contentHeight = definiteHeight is { } outerHeight
            ? System.Math.Max(0, outerHeight - box.Padding.Vertical - box.Border.Vertical)
            : (double?)null;
        var naturalHeight = _block.LayoutItem(box, contentWidth, contentHeight, subgrid: default);

        // CSS 2.1 §10.6.5 — a replaced element (e.g. <img>) with height:auto takes
        // its height from the intrinsic ratio at the used width, NOT from the
        // content height or the insets. Without this, an absolutely-positioned
        // image (e.g. the hero's decorative "echo" birds) collapsed to h=0.
        double? replacedHeight = null;
        if (box is Box.ImageBox img && heightResolved is null)
        {
            var iw = img.IntrinsicWidth > 0 ? img.IntrinsicWidth : 1;
            var ih = img.IntrinsicHeight > 0 ? img.IntrinsicHeight : 1;
            var replacedContentW = System.Math.Max(0, usedWidth - box.Padding.Horizontal - box.Border.Horizontal);
            var replacedContentH = img.Natural == Box.NaturalDimensions.None ? ih : replacedContentW * (ih / iw);
            replacedHeight = replacedContentH + box.Padding.Vertical + box.Border.Vertical;
        }

        // CSS 2.1 §10.6.4 — when height is `auto` but BOTH top and bottom are
        // specified, the used height is derived from the insets (cb height minus
        // top/bottom), exactly like the width axis derives width from left/right.
        // Only when at most one vertical inset is set does auto height shrink-wrap
        // to the content. Without this, an inset-sized overlay (e.g. a glow with
        // `inset: -56px`) collapsed to its zero content height and never painted.
        var heightExplicit = heightResolved ?? replacedHeight ?? (bothVerticalInsets
            ? (double?)null
            : naturalHeight + box.Padding.Vertical + box.Border.Vertical);

        var (top, _, usedHeight, marginTop, marginBottom) = ResolveAxis(
            startInset: props.Top,
            endInset: props.Bottom,
            cbStart: cbDocRect.Y,
            cbExtent: cbDocRect.Height,
            explicitSize: heightExplicit,
            startMargin: box.Margin.Top,
            endMargin: box.Margin.Bottom,
            startMarginAuto: IsAutoMargin(box, PropertyId.MarginTop),
            endMarginAuto: IsAutoMargin(box, PropertyId.MarginBottom),
            staticEdge: staticDocY, fromEnd: box.StaticFromBottom, logicalStartAtEnd: reverseY, isInlineAxis: true);
        _ = right;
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
        double staticDocX,
        double staticDocY,
        WritingMode containingMode,
        ComputedStyle? containingStyle)
    {
        var (widthBasis, heightBasis) = (containingRect.Width, containingRect.Height);
        var (left, right) = (props.Left.Resolve(widthBasis), props.Right.Resolve(widthBasis));
        var (top, bottom) = (props.Top.Resolve(heightBasis), props.Bottom.Resolve(heightBasis));
        var horizontalEdges = box.Padding.Horizontal + box.Border.Horizontal;
        var verticalEdges = box.Padding.Vertical + box.Border.Vertical;
        var availableWidth = System.Math.Max(0, AvailableAxisSpace(left, right, containingRect.X, widthBasis,
            staticDocX, box.StaticFromRight) - box.Margin.Horizontal - horizontalEdges);
        var availableHeight = System.Math.Max(0, AvailableAxisSpace(top, bottom, containingRect.Y, heightBasis,
            staticDocY, box.StaticFromBottom) - box.Margin.Vertical - verticalEdges);

        double contentWidth, contentHeight;
        if (box is Box.ImageBox image)
        {
            var (width, height) = _block.PositionedReplacedSize(image, widthBasis, heightBasis);
            contentWidth = ClampSize(box, width, widthBasis, horizontal: true);
            contentHeight = ClampSize(box, height, heightBasis, horizontal: false);
        }
        else
        {
            // In vertical writing modes the inline size is physical height. It determines
            // the number of columns and therefore the natural block size (physical width).
            var height = BlockLayout.ContentBoxSize(box,
                BlockLayout.ResolveLength(box.Style, PropertyId.Height, heightBasis, _viewport, allowAuto: true),
                horizontal: false);
            var heightValue = box.Style?.Get(PropertyId.Height);
            var width = BlockLayout.ContentBoxSize(box,
                BlockLayout.ResolveLength(box.Style, PropertyId.Width, widthBasis, _viewport, allowAuto: true),
                horizontal: true);
            if (width is null && left.HasValue && right.HasValue && !IsIntrinsicKeyword(box.Style?.Get(PropertyId.Width)))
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

                var (min, max) = intrinsic ??= _block.VerticalIntrinsicInlineSizes(box, availableWidth);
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
            contentHeight = height ?? (top.HasValue && bottom.HasValue && !IsIntrinsicKeyword(heightValue)
                ? availableHeight
                : ResolveIntrinsic(heightValue, availableHeight));
            contentHeight = ClampSize(box, contentHeight, heightBasis, horizontal: false,
                min: IsIntrinsicKeyword(minHeightValue) ? ResolveIntrinsic(minHeightValue, availableHeight) : null,
                max: IsIntrinsicKeyword(maxHeightValue) ? ResolveIntrinsic(maxHeightValue, availableHeight) : null);

            var naturalWidth = width ?? (usesVerticalBlockFlow
                ? _block.LayoutVerticalItem(box, contentHeight, null, availableWidth, measure: true)
                : _block.FitContentWidth(box, availableWidth, widthBasis));
            contentWidth = ClampSize(box, naturalWidth, widthBasis, horizontal: true);
            if (usesVerticalBlockFlow)
            {
                _block.LayoutVerticalItem(box, contentHeight, contentWidth, availableWidth, measure: false);
            }
            else
            {
                _block.LayoutItem(box, contentWidth, contentHeight, subgrid: default);
            }
        }

        var (reverseX, reverseY) = ReversedAxes(containingMode, containingStyle);

        var (x, _, usedWidth, marginLeft, marginRight) = ResolveAxis(
            props.Left, props.Right, containingRect.X, widthBasis, contentWidth + horizontalEdges,
            box.Margin.Left, box.Margin.Right,
            IsAutoMargin(box, PropertyId.MarginLeft), IsAutoMargin(box, PropertyId.MarginRight),
            staticDocX, box.StaticFromRight, reverseX, containingMode is WritingMode.HorizontalTb);
        var (y, _, usedHeight, marginTop, marginBottom) = ResolveAxis(
            props.Top, props.Bottom, containingRect.Y, heightBasis, contentHeight + verticalEdges,
            box.Margin.Top, box.Margin.Bottom,
            IsAutoMargin(box, PropertyId.MarginTop), IsAutoMargin(box, PropertyId.MarginBottom),
            staticDocY, box.StaticFromBottom, reverseY, containingMode is not WritingMode.HorizontalTb);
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

    private static double AvailableAxisSpace(double? start, double? end, double containingStart, double extent,
        double staticEdge, bool staticFromEnd)
        => start.HasValue || end.HasValue ? extent - (start ?? 0) - (end ?? 0)
            : staticFromEnd ? staticEdge - containingStart : containingStart + extent - staticEdge;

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
            return false;
        }

        return !IsKeyword(style.Get(PropertyId.Transform), "none")
            || !IsKeyword(style.Get(PropertyId.Translate), "none")
            || !IsKeyword(style.Get(PropertyId.Scale), "none")
            || !IsKeyword(style.Get(PropertyId.Rotate), "none")
            || !IsKeyword(style.Get(PropertyId.Perspective), "none")
            || IsKeyword(style.Get(PropertyId.TransformStyle), "preserve-3d")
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
    private readonly record struct ContainingBlock(Box.Box Box, Rect PaddingBox, bool ContainsFixed);

    /// <summary>
    /// A text box shares the style of the element box that holds it, and that
    /// box is positioned itself, so the text box is never positioned again.
    /// </summary>
    private PositionedProps PropsOf(Box.Box box)
        => box is Box.TextBox || box.Style is not { PositionScheme: not Css.Values.PositionScheme.Static } style
            ? PositionedProps.Static
            : PositionParser.Parse(style, _viewport);

    /// <summary>
    /// CSS 2.1 §10.3.7: the content width of a non-replaced box with an auto
    /// width and at least one auto horizontal inset is
    /// min(max(min-content, available), max-content). The available width
    /// excludes the set inset, or the static position when both are auto.
    /// Returns null when both insets are set, so the insets size the box, and
    /// for a replaced box, which takes its replaced size (§10.3.8).
    /// </summary>
    private double? ShrinkToFitWidth(Box.Box box, PositionedProps props, Rect cbDocRect, double staticDocX)
    {
        var left = props.Left.Resolve(cbDocRect.Width);
        var right = props.Right.Resolve(cbDocRect.Width);
        if ((left is not null && right is not null) || box is Box.ImageBox)
        {
            return null;
        }

        var available = AvailableAxisSpace(left, right, cbDocRect.X, cbDocRect.Width, staticDocX, box.StaticFromRight);
        available -= box.Margin.Horizontal + box.Padding.Horizontal + box.Border.Horizontal;
        // A text input's size attribute sets its intrinsic width (HTML §15.5.15).
        return System.Math.Max(
            _block.FitContentWidth(box, System.Math.Max(0, available), cbDocRect.Width),
            _block.InputContentWidth(box));
    }

    /// <summary>
    /// Resolve one axis of a positioned box (CSS 2.1 §10.3.7 horizontal, §10.6.4 vertical, with the auto margins of
    /// css-position-3 §4.1). Returns the document-space start and end of the margin box, the border-box size and the
    /// used margins. <paramref name="staticEdge"/> is the hypothetical static position, used when both insets are
    /// auto. An auto margin enters as 0 and takes the free space only when both insets and the size are set.
    /// </summary>
    private static (double Start, double End, double UsedSize, double StartMargin, double EndMargin) ResolveAxis(
        Inset startInset,
        Inset endInset,
        double cbStart,
        double cbExtent,
        double? explicitSize,
        double startMargin,
        double endMargin,
        bool startMarginAuto,
        bool endMarginAuto,
        double staticEdge, bool fromEnd,
        bool logicalStartAtEnd,
        bool isInlineAxis)
    {
        var s = startInset.Resolve(cbExtent);
        var e = endInset.Resolve(cbExtent);

        double startCoord;
        double usedSize;

        if (s is null && e is null)
        {
            // Both auto → the hypothetical static position recorded by the
            // flow pass (CSS 2.1 §10.3.7 rule 1 / §10.6.4 rule 1): the box
            // stays where in-flow layout would have put it.
            usedSize = explicitSize ?? 0;
            startCoord = fromEnd ? staticEdge - endMargin - usedSize - startMargin : staticEdge;
        }
        else if (s is { } sv && e is null)
        {
            startCoord = cbStart + sv;
            usedSize = explicitSize ?? 0;
        }
        else if (s is null && e is { } ev)
        {
            // End edge anchored: place start = cbEnd - end - usedSize - margins.
            usedSize = explicitSize ?? 0;
            startCoord = cbStart + cbExtent - ev - usedSize - startMargin - endMargin;
        }
        else
        {
            var startVal = s!.Value;
            var endVal = e!.Value;
            startCoord = cbStart + startVal;
            if (explicitSize is { } sz)
            {
                usedSize = sz;
                var free = cbExtent - startVal - endVal - sz - startMargin - endMargin;
                if (startMarginAuto && endMarginAuto)
                {
                    // Equal margins, unless that makes them negative: then the start margin is 0.
                    var half = free / 2;
                    if (free >= 0 || !isInlineAxis)
                    {
                        startMargin += half;
                        endMargin += half;
                    }
                    else if (logicalStartAtEnd)
                    {
                        startMargin += free;
                    }
                    else
                    {
                        endMargin += free;
                    }
                }
                else if (startMarginAuto)
                {
                    startMargin += free;
                }
                else if (endMarginAuto)
                {
                    endMargin += free;
                }

                else if (logicalStartAtEnd)
                {
                    startCoord += free;
                }
            }
            else
            {
                usedSize = System.Math.Max(0, cbExtent - startVal - endVal - startMargin - endMargin);
            }
        }

        usedSize = System.Math.Max(0, usedSize);
        return (startCoord, startCoord + startMargin + endMargin + usedSize, usedSize, startMargin, endMargin);
    }

    private static bool IsAutoMargin(Box.Box box, PropertyId margin)
        => box.Style?.Get(margin) is CssKeyword { Name: var name } && name.Equals("auto", System.StringComparison.OrdinalIgnoreCase);

    private static bool IsIntrinsicKeyword(CssValue? value)
        => value is CssKeyword { Name: "min-content" or "max-content" or "fit-content" } or CssFunctionValue { Name: "fit-content" };

    /// <summary>
    /// css-sizing-3 §3.2: a min-content, max-content or fit-content width, with the stretch size taken from the
    /// space between the insets, or the containing block when an inset is auto. Null for any other width.
    /// </summary>
    private double? IntrinsicWidth(Box.Box box, PositionedProps props, Rect cbDocRect)
    {
        if (box is Box.ImageBox || box.Style?.Get(PropertyId.Width) is not { } width || !IsIntrinsicKeyword(width))
        {
            return null;
        }

        var available = cbDocRect.Width - (props.Left.Resolve(cbDocRect.Width) ?? 0) - (props.Right.Resolve(cbDocRect.Width) ?? 0)
            - box.Margin.Horizontal - box.Padding.Horizontal - box.Border.Horizontal;
        return _block.TryResolveIntrinsicWidth(width, box, System.Math.Max(0, available), cbDocRect.Width, out var resolved)
            ? resolved
            : null;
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
