using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Incremental;
using Starling.Layout.Inline;
using Starling.Layout.Text;

namespace Starling.Layout.Block;

/// <summary>
/// Block formatting context layout. Children stack vertically; inline children
/// are folded into anonymous blocks before this pass so we only ever see block
/// children here.
/// </summary>
/// <remarks>
/// Coordinate convention: every box's <see cref="Box.Box.Frame"/> is in its
/// <em>parent's content-box</em> coordinate space. To get a document-space
/// position, the painter walks the tree adding parent content origins.
/// </remarks>
internal sealed partial class BlockLayout
{
    private readonly ITextMeasurer _measurer;
    private readonly Size _viewport;
    private readonly InlineLayout _inline;
    private readonly CancellationToken _abort;
    private Table.TableLayout? _tables;
    internal Table.TableLayout Tables => _tables ??= new Table.TableLayout(this, _viewport);

    // When true, the block pass records each box's constraint space and reuses a
    // clean subtree (not dirty + same constraint) by repositioning it in O(1)
    // instead of recomputing it. Off by default, so the full-rebuild path is
    // byte-for-byte unchanged. See Starling.Layout.Incremental.
    private readonly bool _incremental;

    // The line budget of the line-clamp container whose block formatting
    // context is being laid out, or null outside one.
    private Inline.LineClampContext? _lineClamp;

    // True while probing content for an intrinsic inline size: a percentage
    // against the probed containing block is cyclic (css-sizing-3 §5.2.1).
    private bool _intrinsicInlineProbe;

    internal Inline.LineClampContext? ActiveLineClamp
    {
        get => _lineClamp;
        set => _lineClamp = value;
    }

    /// <summary>
    /// When set (the layout session's incremental-relayout path with a scroll
    /// store attached), every box this pass actually (re)lays out has its
    /// cached scroll extents invalidated chain-to-root, and every relaid
    /// scroll container is queued here for the post-pass scoped re-measure
    /// pass. Null everywhere else, making the
    /// whole mechanism one null check per laid box.
    /// </summary>
    internal List<Box.Box>? RelaidScrollerSink { get; set; }

    public BlockLayout(ITextMeasurer measurer, Size viewport, bool hasFirstLetterRules, CancellationToken abort = default, bool incremental = false)
    {
        _measurer = measurer;
        _viewport = viewport;
        _inline = new InlineLayout(measurer, hasFirstLetterRules, viewport) { FloatLayout = this };
        _abort = abort;
        _incremental = incremental;
    }

    public void Layout(Box.Box root)
    {
        if (IsFloat(root.Style))
        {
            LayoutFloatBox(root, _viewport.Width, _viewport.Height);
            PlaceFloat(root, new FloatSpace(new FloatContext(_viewport.Width), 0, 0), _viewport.Width, 0);
            return;
        }

        ResolveBoxModel(root, _viewport.Width);
        // The root's containing block is the viewport (CSS 2.1 §10.1). When the
        // root has `height: auto` we still hand the viewport height down as the
        // percentage basis for descendants — that matches the long-standing
        // html/body special case browsers use so `body { height: 100% }` reaches
        // the viewport instead of collapsing to 0.
        var explicitHeight = ContentBoxSize(root, ResolveLength(root.Style, PropertyId.Height, _viewport.Height, _viewport, allowAuto: true), horizontal: false);
        double contentWidth;
        double consumedHeight;
        if (root.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" } rootMode
            && root.Style.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
            && root.Children.TrueForAll(child => child is BlockBox or AnonymousBlockBox or ImageBox))
        {
            // In a vertical writing mode the root's physical width is its block
            // size, which is content-based when `width` is auto (CSS 2.1 §10.6).
            var inlineSize = explicitHeight ?? _viewport.Height;
            var natural = LayoutVerticalBlocks(root, null, inlineSize, _viewport.Width, rootMode.Name, measure: false);
            contentWidth = ClampWidth(root, natural, natural, _viewport.Width);
            if (contentWidth != natural)
            {
                LayoutVerticalBlocks(root, contentWidth, inlineSize, _viewport.Width, rootMode.Name, measure: false);
            }
            consumedHeight = inlineSize;
        }
        else
        {
            contentWidth = ContentWidth(root, _viewport.Width);
            consumedHeight = LayoutChildren(root, contentWidth, explicitHeight ?? _viewport.Height);
        }
        var contentHeight = explicitHeight ?? consumedHeight;
        var rootWriting = (root.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
        if (rootWriting == "horizontal-tb")
        {
            ResolveHorizontalMargins(root, _viewport.Width, contentWidth);
        }

        var frameWidth = contentWidth + root.Padding.Horizontal + root.Border.Horizontal;
        // CSS 2.1 §10.3.3: an over-constrained right-to-left inline axis solves
        // the left margin. In a right-to-left block flow the root's block-start
        // edge sits at the viewport's right edge.
        var rootRightAligned = rootWriting == "horizontal-tb"
            ? root.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }
            : rootWriting is "vertical-rl" or "sideways-rl";
        var rootX = rootRightAligned
            ? _viewport.Width - root.Margin.Right - frameWidth
            : root.Margin.Left;
        root.Frame = new Rect(
            rootX,
            root.Margin.Top,
            frameWidth,
            contentHeight + root.Padding.Vertical + root.Border.Vertical);
    }

    /// <summary>
    /// Lay out <paramref name="parent"/>'s children as a block formatting
    /// context using <paramref name="containerWidth"/> as the available
    /// content width. Returns the total consumed height. The parent's own
    /// frame is not touched — callers (e.g. <see cref="Inline.InlineLayout"/>
    /// for an inline-block) compose the result into their own box model.
    /// </summary>
    internal double LayoutChildren(Box.Box parent, double containerWidth)
        => LayoutChildren(parent, containerWidth, containerHeight: null, measure: false);

    /// <summary>
    /// Lay out a flex/grid item's contents. Identical to <c>LayoutChildren</c>
    /// for a normal block-level item, but a bare-text "anonymous flex item"
    /// (CSS Flexbox §4) is itself an <see cref="BoxKind.AnonymousBlock"/> whose
    /// children are raw inline boxes with no enclosing anonymous block — so it
    /// must establish the inline formatting context directly instead of trying
    /// to block-stack its text (which silently drops it).
    /// </summary>
    internal double LayoutItem(Box.Box item, double containerWidth, double? containerHeight, Grid.SubgridTracks subgrid,
        bool measure = false, bool reuseHeight = false, double? gridProbeContainer = null)
    {
        if (item.Kind == BoxKind.AnonymousBlock)
        {
            // The early return must still invalidate the scroll-extent cache
            // chain: a re-wrapped bare-text flex/grid item otherwise keeps a
            // valid-but-stale extent and the scoped scroll measure diverges
            // from a full layout. NoteRelaid never queues an anonymous box
            // (it has no element); it only clears the chain to the root.
            NoteRelaid(item);
            ForgetFinalLayouts(item);
            return _inline.Layout(item, containerWidth, measure, verticalLines: false, containerHeight, floats: null);
        }

        // A replaced flex/grid item has no content to lay out: its content
        // height is the used height, or follows its used width.
        if (item is ImageBox image)
        {
            NoteRelaid(item);
            return !measure && containerHeight is { } usedHeight ? usedHeight : ReplacedHeight(image, containerWidth);
        }

        // Item-level reuse — the flex/grid measure→final choreography lays the
        // same item several times per pass (basis measure, min measure, final
        // contents), and each nested flex level multiplies that. A clean
        // subtree relaid under identical constraints replays its content
        // extent: measurement replay is return-value-only (callers that read
        // frames don't pass reuseHeight), final replay leaves the
        // parent-relative descendant frames exactly as the previous identical
        // pass wrote them.
        // Unlike the other reuse keys this one is NOT gated on _incremental:
        // the one-shot path builds a fresh box tree per layout run, so a stamp
        // can only ever be replayed within the same pass — where determinism
        // makes it exact — and the within-pass replay is precisely what breaks
        // the nested-flex exponential.
        var cs = new ConstraintSpace(containerWidth, containerHeight, _viewport.Width, _viewport.Height);
        if (subgrid.IsStandalone && !item.SubtreeDirty)
        {
            if (measure && reuseHeight && item.ItemMeasureConstraint == cs)
            {
                return item.ItemMeasuredContent;
            }

            if (!measure && item.ItemLaidConstraint == cs)
            {
                return item.ItemLaidContent;
            }
        }

        double content;
        // A flex/grid item can itself be a flex container (nested flex — e.g. a
        // navbar's <ul> that is both an item of the nav row and a flex row of
        // its own <li>s). LayoutChildren would block-stack the inner items;
        // route back through the flex formatting context so the inner row lays
        // out as a row. (Normal block flow reaches this via LayoutBlock; items
        // bypass that path, so the dispatch must be repeated here.)
        item.ColumnRuleSets = null;
        if (IsFlexContainer(item.Style))
        {
            var flex = new Starling.Layout.Flex.FlexLayout(this, _viewport);
            content = flex.Layout(item, containerWidth, containerHeight);
        }
        else if (IsGridContainer(item.Style))
        {
            var grid = new Starling.Layout.Grid.GridLayout(this, _viewport, gridProbeContainer);
            content = grid.Layout(item, containerWidth, containerHeight, subgrid);
        }
        else if (Table.TableLayout.IsTable(item))
        {
            content = Tables.Layout(item, containerWidth, containerHeight, measure);
        }
        else
        {
            content = LayoutChildren(item, containerWidth, containerHeight, measure, reuseHeight);
            if (!measure && containerHeight is { } itemHeight)
            {
                AlignBlockContent(item, itemHeight, content);
            }
        }

        // A size-contained item is as tall as if it were empty (css-contain-2
        // §3.1); its contents stay laid out at the given size.
        content = IntrinsicSizes.ContainedHeight(item) ?? content;
        if (measure)
        {
            item.ItemMeasureConstraint = subgrid.IsStandalone && (gridProbeContainer is null || !IsGridContainer(item.Style)) ? cs : null;
            item.ItemMeasuredContent = content;
            item.LaidConstraint = null;
            // This measurement REWROTE the subtree's frames (e.g. the
            // 1,000,000px max-content probe). Any earlier final-pass frames
            // are gone, so the final-pass reuse key must not match until a
            // real final pass runs again.
            item.ItemLaidConstraint = null;
        }
        else
        {
            item.ItemLaidConstraint = subgrid.IsStandalone ? cs : null;
            item.ItemLaidContent = content;
            item.LaidConstraint = null;
            // A final pass rewrites frames too — a prior measurement's stamp
            // no longer describes them, only its returned extent (which is
            // all measure replay hands out, so that stamp stays valid).
            // The final pass is authoritative for frames — descendants are
            // clean from here on.
            item.SubtreeDirty = false;
        }
        NoteRelaid(item);
        return content;
    }

    /// <summary>
    /// Lay out children with the option of running in measurement mode, used
    /// by the inline-block shrink-to-fit pass. In measurement mode the inline
    /// formatting context skips its post-layout alignment shifts so the
    /// caller's <c>MeasureUsedWidth</c> walk sees natural pre-shift positions.
    /// </summary>
    internal double LayoutChildren(Box.Box parent, double containerWidth, bool measure)
        => LayoutChildren(parent, containerWidth, containerHeight: null, measure);

    internal double LayoutChildren(Box.Box parent, double containerWidth, double? containerHeight)
        => LayoutChildren(parent, containerWidth, containerHeight, measure: false);

    /// <summary>
    /// Lay out children with an explicit containing-block height for resolving
    /// percentage heights on descendants (CSS 2.1 §10.5). Pass <c>null</c> when
    /// the containing block has indefinite height — percentage heights on
    /// direct children then collapse to <c>auto</c> per spec.
    /// <para><paramref name="reuseHeight"/>, set by a flex/grid item's auto
    /// cross-size (height) measurement, lets a clean child subtree replay its
    /// cached measured height instead of re-laying. Only valid when the caller
    /// consumes the returned height and never reads descendant fragments — the
    /// width (min/max-content) measure passes leave it false.</para>
    /// </summary>
    internal double LayoutChildren(Box.Box parent, double containerWidth, double? containerHeight, bool measure, bool reuseHeight = false)
        => LayoutChildren(parent, containerWidth, containerHeight, measure, reuseHeight, outer: null);

    /// <summary>
    /// Lays out <paramref name="parent"/>'s children. <paramref name="outer"/>
    /// is the float context of the block formatting context the parent sits
    /// in, seen from the parent's content box; a parent that establishes a
    /// context of its own (CSS 2.2 §9.4.1), or that has none passed, starts
    /// a new one and grows to hold its floats (§10.6.7).
    /// </summary>
    private double LayoutChildren(Box.Box parent, double containerWidth, double? containerHeight, bool measure, bool reuseHeight, FloatSpace? outer)
    {
        parent.ColumnRuleSets = null;
        if (parent is not InlineBox && Inline.InlineLayout.IsSingleLineInput(parent.Element))
        {
            return _inline.LayoutBlockTextControl(parent, containerWidth);
        }

        if (parent is not InlineBox && Inline.InlineLayout.IsTextarea(parent.Element))
        {
            return _inline.LayoutBlockTextarea(parent, containerWidth);
        }

        // Intrinsic probes need the track width even though a slider has no text run.
        if (parent is not InlineBox && Inline.InlineLayout.IsRangeInput(parent.Element))
        {
            parent.TextControlWidth = _inline.InputContentWidth(parent);
            return Inline.InlineLayout.RangeTrackHeight(parent);
        }

        if (parent.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" } mode)
        {
            if ((containerHeight ?? IntrinsicSizes.ContainedHeight(parent)) is { } inlineSize && parent.Children.TrueForAll(
                child => child is BlockBox or AnonymousBlockBox or ImageBox))
            {
                LayoutVerticalBlocks(parent, containerWidth, inlineSize, containerWidth, mode.Name, measure);
                return inlineSize;
            }

            return LayoutBlockChildren(parent, containerWidth, containerHeight, measure, reuseHeight, outer);
        }

        if (ColumnLayout.Resolve(parent.Style, containerWidth, _viewport) is { } columns)
        {
            var savedClamp = _lineClamp;
            _lineClamp = null;
            try
            {
                return LayoutColumns(parent, columns, containerWidth, containerHeight, measure, reuseHeight);
            }
            finally
            {
                _lineClamp = savedClamp;
            }
        }

        return LayoutBlockChildren(parent, containerWidth, containerHeight, measure, reuseHeight, outer);
    }

    private double LayoutBlockChildren(Box.Box parent, double containerWidth, double? containerHeight, bool measure, bool reuseHeight, FloatSpace? outer,
        int first = 0, int end = int.MaxValue, List<Box.Box>? children = null, bool? trimBlockStart = null, bool? trimBlockEnd = null)
    {
        children ??= parent.Children;
        using var group = measure ? null : _inline.OpenTextGroup(parent);
        end = Math.Min(end, children.Count);
        var (trimsStart, trimsEnd) = MarginTrimOf(parent.Style);
        var trimStart = trimsStart && (trimBlockStart ?? first == 0);
        var trimEnd = trimsEnd && (trimBlockEnd ?? end >= children.Count);
        var flow = new BlockFlow(CollapsesTopMarginWithChildren(parent), trimStart, trimEnd);
        var outerClamp = _lineClamp;
        var clamp = _lineClamp;
        if (parent.Kind != BoxKind.AnonymousBlock && LineClampSpec.Resolve(parent) is { } ownClamp)
        {
            clamp = new LineClampContext(parent, ownClamp);
            _lineClamp = clamp;
        }
        else if (clamp is not null && parent.Kind != BoxKind.AnonymousBlock && EstablishesFormattingContext(parent))
        {
            // The parent establishes an independent formatting context, so
            // lines in it are not counted by an enclosing line-clamp container.
            clamp = null;
            _lineClamp = null;
        }

        var isRoot = outer is null || !IsBlockFlowWithoutFormattingContext(parent);
        var floats = isRoot ? new FloatSpace(new FloatContext(containerWidth), 0, 0) : outer!.Value;
        for (var i = first; i < end; i++)
        {
            var child = children[i];
            child.BlockFragments = null;
            // Host abort (Stop button, navigation supersede). One check per
            // child keeps the cancellation latency bounded — a deeply nested
            // subtree pays at every level — without polluting the per-property
            // inner work below.
            _abort.ThrowIfCancellationRequested();

            // CSS Overflow 4 §5.3.1: content after the clamp point is visually
            // suppressed and adds no size.
            if (clamp is { Exhausted: true } && !IsOutOfFlow(child.Style))
            {
                SuppressSubtree(child);
                continue;
            }

            if (child.VisuallySuppressed)
            {
                ClearSuppression(child);
            }

            // CSS 2.1 §9.3.1: `position: absolute` and `position: fixed`
            // remove the element from normal flow. We skip them here so the
            // cursor doesn't advance — they're placed in a second pass by
            // PositionLayout. The child's Frame is left at default (zero)
            // until that pass writes it.
            // Record the hypothetical static position (§10.3.7/§10.6.4) the
            // box would have had in this flow — the current stack cursor at
            // the parent's left content edge — so the positioning pass can
            // fall back to it when both insets of an axis are auto, instead
            // of snapping to the containing block's origin. Margin collapse
            // with the would-be previous sibling is approximated away.
            if (IsOutOfFlow(child.Style))
            {
                var rtl = parent.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
                child.SetStaticPosition(rtl ? containerWidth : 0, flow.PendingY, fromRight: rtl);
                continue;
            }

            if (GetFloatSide(child.Style) is not null)
            {
                // CSS 2.2 §9.5.1: a float's top is at the top of the content
                // that would follow it, after the margins collapsed so far.
                if (child.Kind != BoxKind.AnonymousBlock)
                {
                    LayoutFloatBox(child, containerWidth, containerHeight);
                    PlaceFloat(child, floats, containerWidth, flow.PendingY);
                }

                continue;
            }

            LayoutBlock(child, containerWidth, containerHeight, ref flow, measure, reuseHeight, floats);
        }
        _lineClamp = outerClamp;

        if (trimEnd)
        {
            flow.TrimEnd();
            if (flow.LastContent is { } lastContent)
            {
                TrimTrailingMarginGroup(lastContent);
            }
        }

        parent.IntrinsicBlockExtent = flow.Y;

        // CSS 2.2 §8.3.1: the last child's bottom margin adjoins the parent's
        // when nothing separates them; with no content at all, every child
        // margin adjoins the parent's top and bottom margins.
        parent.ChildMarginsCollapseThrough = false;
        parent.ChildMarginBottom = default;
        if (CollapsesBottomMarginWithChildren(parent, containerHeight))
        {
            if (flow.AtTop && flow.CollapseTop)
            {
                parent.ChildMarginsCollapseThrough = true;
                flow.Leading = flow.Pending;
            }
            else
            {
                parent.ChildMarginBottom = flow.Pending;
            }
        }
        else
        {
            // No in-flow content separates the box's edges; the used height
            // decides whether the box's own margins collapse through.
            parent.ChildMarginsCollapseThrough = flow.AtTop && flow.CollapseTop;
            flow.Flush();
        }

        parent.ChildMarginTop = flow.Leading;

        // CSS Overflow 4 §5.3.1 excludes trailing float clearance from the clamp height.
        if (isRoot && clamp?.Container != parent)
        {
            flow.Y = Math.Max(flow.Y, floats.Context.MaxFloatBottom());
        }

        return flow.Y;
    }

    /// <summary>
    /// The block-direction state of one block formatting pass: the cursor and
    /// the margins collapsed so far but not yet resolved (CSS 2.2 §8.3.1).
    /// </summary>
    private struct BlockFlow(bool collapseTop, bool trimStart, bool trimEnd)
    {
        /// <summary>The bottom border edge of the last placed in-flow content.</summary>
        public double Y;

        /// <summary>Adjoining margins after <see cref="Y"/>, not yet resolved.</summary>
        public MarginStrut Pending;

        /// <summary>True while no content separates the next child from the
        /// parent's top edge.</summary>
        public bool AtTop = true;

        /// <summary>True when the parent lets its first child's top margin
        /// collapse through its top edge.</summary>
        public readonly bool CollapseTop = collapseTop;

        private readonly bool _trimStart = trimStart;
        private readonly bool _trimEnd = trimEnd;
        private List<Box.Box>? _trailing;
        private Box.Box? _lastContent;

        /// <summary>The margins that passed through the parent's top edge.</summary>
        public MarginStrut Leading;

        /// <summary>The last in-flow content child whose bottom margin group
        /// a block-end trim reaches.</summary>
        public readonly Box.Box? LastContent => _lastContent;

        /// <summary>Where the next content starts once the pending margins resolve.</summary>
        public readonly double PendingY => AtTop && CollapseTop ? Y : Y + Pending.Collapsed;

        private readonly bool TrimsStart => _trimStart && AtTop;

        /// <summary>Resolves the pending margins: they leave through the
        /// parent's top edge, or they separate the content.</summary>
        public void Flush()
        {
            if (AtTop && CollapseTop)
            {
                Leading = _trimStart ? default : Pending;
            }
            else
            {
                Y += Pending.Collapsed;
            }

            Pending = default;
            AtTop = false;
            _trailing?.Clear();
        }

        /// <summary>Places an in-flow block of the given border-box height.
        /// A <paramref name="borderTop"/> from clearance or from float
        /// avoidance sets its top border edge, and the margins above it no
        /// longer adjoin its own (CSS 2.2 §8.3.1, §9.5.2).</summary>
        public void Place(Box.Box child, double width, double height, double? borderTop = null, double? containerWidth = null)
        {
            var x = child.Margin.Left;
            if (containerWidth is { } available && available != width + child.Margin.Horizontal)
            {
                x += BlockJustification.For(child).Offset(child, available, width + child.Margin.Horizontal, vertical: false);
            }
            if (borderTop is { } top)
            {
                Flush();
                child.Frame = new Rect(x, top, width, height);
                Y = top + height;
                Pending = child.CollapsedMarginBottom;
                _lastContent = child;
                return;
            }

            if (child.MarginsCollapseThrough && height == 0)
            {
                // CSS 2.2 §8.3.1: its top border edge is where it would be with
                // a bottom border, below the margins before it and its top
                // margin. Floats inside it are placed from there.
                if (!TrimsStart)
                {
                    Pending = Pending.Append(child.CollapsedMarginTop);
                }
                child.Frame = new Rect(x, PendingY, width, 0);
                if (!TrimsStart)
                {
                    Pending = Pending.Append(child.CollapsedMarginBottom);
                }
                if (_trimEnd)
                {
                    (_trailing ??= []).Add(child);
                }
                return;
            }

            if (!TrimsStart)
            {
                Pending = Pending.Append(child.CollapsedMarginTop);
            }
            Flush();
            child.Frame = new Rect(x, Y, width, height);
            Y += height;
            Pending = child.CollapsedMarginBottom;
            _lastContent = child;
        }

        /// <summary>Places the line boxes of an anonymous block. An empty one
        /// leaves the margins around it adjoining.</summary>
        public void PlaceLines(Box.Box child, double width, double height)
        {
            if (height > 0)
            {
                Flush();
            }

            child.Frame = new Rect(0, height > 0 ? Y : PendingY, width, height);
            Y += height;
            if (height > 0)
            {
                _lastContent = null;
            }
            else if (_trimEnd)
            {
                (_trailing ??= []).Add(child);
            }
        }

        /// <summary>Discards the escaped margin group and moves its
        /// self-collapsing children to the last content edge.</summary>
        public void TrimEnd()
        {
            Pending = default;
            if (_trailing is null)
            {
                return;
            }

            foreach (var child in _trailing)
            {
                child.Frame = child.Frame with { Y = Y };
            }

            _trailing = null;
        }
    }

    /// <summary>
    /// CSS 2.2 §8.3.1: a block's top margin adjoins its first in-flow child's
    /// when the block does not establish a block formatting context (§9.4.1)
    /// and has no top border or padding.
    /// </summary>
    private bool CollapsesTopMarginWithChildren(Box.Box box)
        => IsBlockFlowWithoutFormattingContext(box) && box.Border.Top == 0 && box.Padding.Top == 0;

    /// <summary>
    /// CSS 2.2 §8.3.1: a block's bottom margin adjoins its last in-flow
    /// child's when the block does not establish a block formatting context,
    /// has no bottom border or padding, and an auto height. A min-height that
    /// raises the height separates them; the caller checks that once the
    /// height is resolved.
    /// </summary>
    private bool CollapsesBottomMarginWithChildren(Box.Box box, double? resolvedHeight)
        => IsBlockFlowWithoutFormattingContext(box)
            && box.Border.Bottom == 0
            && box.Padding.Bottom == 0
            // An indefinite height behaves as auto (CSS Sizing 3 §3.2).
            && (resolvedHeight is null or 0 || box.Style!.Get(PropertyId.Height) is CssKeyword { Name: "auto" or "min-content" or "max-content" or "fit-content" })
            && !IntrinsicSizes.TryGetPreferredRatio(box.Style, out _)
            && IntrinsicSizes.ContainedHeight(box) is null;

    /// <summary>
    /// True for an in-flow block container in block flow that does not
    /// establish a block formatting context (CSS 2.2 §9.4.1, css-display-3
    /// §3, css-contain-2 §3.2, css-conditional-5 §5.1): not the root, a flex
    /// or grid item, a float, absolutely positioned, a scroll container, a
    /// flow-root, a contained or query container, a multi-column container,
    /// or a form control or table part.
    /// </summary>
    internal static bool IsBlockFlowWithoutFormattingContext(Box.Box box)
    {
        if (box is not BlockBox || box.Kind == BoxKind.AnonymousBlock || box.Element is not { } element
            || box.Style is not { } style || box.Parent is not { } parent
            || IsFlexContainer(parent.Style) || IsGridContainer(parent.Style)
            || IsOutOfFlow(style) || GetFloatSide(style) is not null)
        {
            return false;
        }

        if (style.Get(PropertyId.Display) is not CssKeyword { Name: "block" or "list-item" }
            || element.LocalName is "html" or "button" or "input" or "select" or "textarea" or "fieldset" or "legend")
        {
            return false;
        }

        // CSS Writing Modes 3 §3.2: a block container whose writing mode
        // differs from its parent establishes an independent formatting context.
        if ((style.Get(PropertyId.WritingMode) as CssKeyword)?.Name is { } mode
            && (parent.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name is { } parentMode
            && mode != parentMode)
        {
            return false;
        }

        return style.Get(PropertyId.AlignContent) is CssKeyword { Name: "normal" }
            && style.Get(PropertyId.OverflowX) is CssKeyword { Name: "visible" or "clip" }
            && style.Get(PropertyId.OverflowY) is CssKeyword { Name: "visible" or "clip" }
            && style.Get(PropertyId.ContainerType) is CssKeyword { Name: "normal" or "scroll-state" }
            && style.Get(PropertyId.ColumnCount) is CssKeyword { Name: "auto" }
            && style.Get(PropertyId.ColumnWidth) is CssKeyword { Name: "auto" }
            && LineClampSpec.Resolve(box) is null
            && !box.HasLayoutOrPaintContainment(style);
    }

    /// <summary>Visually suppresses a box and its subtree (CSS Overflow 4
    /// §5.3.1): it paints nothing, contributes no size, and is not positioned
    /// by the absolute-positioning pass.</summary>
    private static void SuppressSubtree(Box.Box box)
    {
        box.VisuallySuppressed = true;
        box.Frame = default;
        box.BlockFragments = null;
        if (box is TextBox text)
        {
            text.Fragments.Clear();
        }
        else if (box is InlineBox inline)
        {
            inline.Metrics = null;
            if (inline.EmptyAnchor is { } anchor)
            {
                anchor.Fragments.Clear();
            }
        }

        foreach (var child in box.Children)
        {
            SuppressSubtree(child);
        }
    }

    private static void ClearSuppression(Box.Box box)
    {
        box.VisuallySuppressed = false;
        foreach (var child in box.Children)
        {
            if (child.VisuallySuppressed)
            {
                ClearSuppression(child);
            }
        }
    }

    /// <summary>True for an in-flow block-level box that establishes a block
    /// formatting context (CSS 2.2 §9.4.1), such as a scroll container, a
    /// flow-root or a flex or grid container.</summary>
    private static bool EstablishesFormattingContext(Box.Box box)
        => box is BlockBox && box.Kind != BoxKind.AnonymousBlock && !IsBlockFlowWithoutFormattingContext(box);

    /// <summary>True for a floated box; an absolutely positioned box does
    /// not float (CSS 2.2 §9.7).</summary>
    internal static bool IsFloat(ComputedStyle? style) => GetFloatSide(style) is not null && !IsOutOfFlow(style);

    // At max-content, consecutive floats share a line until a matching
    // clear, even when a zero-height float excludes no space in layout.
    internal struct MaxContentFloatRun
    {
        private double _left;
        private double _right;

        internal double Add(ComputedStyle? style, double contribution)
        {
            var side = GetFloatSide(style);
            var clear = GetClearSide(style);
            if (side is null || clear == "both" || clear == "left" && _left > 0 || clear == "right" && _right > 0)
            {
                _left = _right = 0;
            }
            if (side is null)
            {
                return contribution;
            }

            ref var run = ref (side == "left" ? ref _left : ref _right);
            run += contribution;
            return _left + _right;
        }
    }

    private static string? GetFloatSide(ComputedStyle? style)
    {
        if (style is null)
        {
            return null;
        }

        if (style.Get(PropertyId.Float) is not CssKeyword k)
        {
            return null;
        }

        if (k.Name is "inline-start" or "inline-end"
            && style.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" })
        {
            var rtl = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
            return (k.Name == "inline-start") != rtl ? "left" : "right";
        }

        return k.Name.Equals("left", StringComparison.OrdinalIgnoreCase) ? "left"
            : k.Name.Equals("right", StringComparison.OrdinalIgnoreCase) ? "right"
            : null;
    }

    private static string? GetClearSide(ComputedStyle? style)
    {
        if (style is null)
        {
            return null;
        }

        if (style.Get(PropertyId.Clear) is not CssKeyword k)
        {
            return null;
        }

        var n = k.Name;
        return n.Equals("left", StringComparison.OrdinalIgnoreCase) ? "left"
            : n.Equals("right", StringComparison.OrdinalIgnoreCase) ? "right"
            : n.Equals("both", StringComparison.OrdinalIgnoreCase) ? "both"
            : null;
    }

    private double? AutoFitContentWidth(Box.Box child, double containerWidth, double? definiteHeight = null)
    {
        // css-sizing-3 §4.2: without a definite containing block the stretch
        // keyword behaves as auto, so a float or shrink-to-fit box treats it
        // as an automatic width. A stretch() argument stays definite unless
        // its percentage has no basis to resolve against.
        var width = child.Style?.Get(PropertyId.Width);
        var autoStretch = IsStretchKeyword(width)
            ? IntrinsicSizes.IsProbe(containerWidth)
            : width is CssFunctionValue { Name: "stretch" } && !TryResolveStretchFunction(width, null, _viewport, out _);
        var cyclic = IntrinsicSizes.IsProbe(containerWidth) && width is CssPercentage or CssCalc
            && ResolveLength(width, null, _viewport, allowAuto: true) is null;
        if ((HasExplicitWidth(child.Style) && !autoStretch && !cyclic)
            || child is ImageBox || Inline.InlineLayout.IsSingleLineInput(child.Element))
        {
            return null;
        }

        var available = IntrinsicSizes.IsProbe(containerWidth)
            ? containerWidth
            : Math.Max(0, containerWidth - child.Margin.Horizontal - child.Border.Horizontal - child.Padding.Horizontal);
        return FitContentWidth(child, available, containerWidth, definiteHeight);
    }

    /// <summary>
    /// Sizes a float and lays out its contents, which form a block
    /// formatting context of their own. Leaves its frame at the origin for
    /// <see cref="PlaceFloat"/>.
    /// </summary>
    internal void LayoutFloatBox(Box.Box child, double containerWidth, double? containerHeight)
    {
        var savedClamp = _lineClamp;
        _lineClamp = null;
        try
        {
            ResolveBoxModel(child, containerWidth);
            if (child is ImageBox image)
            {
                // A floated replaced box takes its used size as an inline one
                // does (CSS 2.2 §10.3.6, §10.6.2).
                var (imageWidth, imageHeight) = _inline.ResolveBlockReplacedSize(image, containerWidth, containerHeight, containerWidth);
                child.Frame = new Rect(0, 0, imageWidth + child.Padding.Horizontal + child.Border.Horizontal, imageHeight + child.Padding.Vertical + child.Border.Vertical);
                NoteRelaid(child);
                return;
            }

            LayoutShrinkToFitBox(child, containerWidth, containerHeight);

            // Floats have no reuse key — this re-laid the box wholesale, so the
            // scroll-extent caches up the chain are stale (and a float scroller
            // owes a re-measure). Children laid above go through the stamped
            // seams and report themselves.
            NoteRelaid(child);
        }
        finally
        {
            _lineClamp = savedClamp;
        }
    }

    // Auto-width floats and atomic inlines shrink to fit (CSS 2.2 §10.3.5, §10.3.9).
    // A size-contained box contributes as if empty (css-contain-2 §3.2).
    internal void LayoutShrinkToFitBox(Box.Box child, double containerWidth, double? containerHeight)
    {
        var explicitHeight = ClampedHeight(child, containerHeight)
            ?? OrthogonalInlineSize(child, containerWidth, containerHeight);
        var orthogonal = explicitHeight is { } inlineSize
            && child.Parent?.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" }
            && child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" }
            && child.Style.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
            && !IsFlexContainer(child.Style) && !IsGridContainer(child.Style) && !Table.TableLayout.IsTable(child)
            ? LayoutVerticalItem(child, inlineSize, null, containerWidth, measure: true) : (double?)null;
        var preferred = TransferredWidth(child, explicitHeight) ?? IntrinsicSizes.ContainedWidth(child)
            ?? orthogonal ?? AutoFitContentWidth(child, containerWidth,
                explicitHeight ?? (IsQuirksMode(child) ? containerHeight : null));
        var width = ContentWidth(child, containerWidth, preferred, containerHeight: containerHeight, definiteHeight: explicitHeight);
        var height = LayoutAtWidth(child, width, explicitHeight, containerHeight, measure: false, reuseHeight: false, floats: null);
        child.Frame = new Rect(0, 0, width + child.Padding.Horizontal + child.Border.Horizontal, height);
    }

    /// <summary>
    /// CSS 2.2 §9.5.1, §9.5.2: places a float sized by
    /// <see cref="LayoutFloatBox"/> no higher than <paramref name="top"/>, in
    /// the coordinates of the content box <paramref name="floats"/> is seen
    /// from, and below the floats it clears.
    /// </summary>
    internal static void PlaceFloat(Box.Box child, FloatSpace floats, double containerWidth, double top)
    {
        if (GetClearSide(child.Style) is { } clear)
        {
            top = Math.Max(top, floats.Context.ClearY(clear) - floats.Y);
        }

        // A max-content probe has no right edge to float against, and a float
        // placed at the probe width would be measured as content that wide.
        var left = GetFloatSide(child.Style) == "left" || IntrinsicSizes.IsProbe(containerWidth);
        var axes = floats.Axes;
        var margin = child.Margin;
        var placement = floats.Context.Place(
            left,
            floats.Y + top,
            FloatInlineFootprint(child, axes.Vertical),
            axes.Vertical ? child.Frame.Width + margin.Horizontal : child.Frame.Height + margin.Vertical,
            floats.X,
            floats.X + containerWidth,
            child,
            axes);
        child.Frame = child.Frame with
        {
            X = placement.X - floats.X + (axes.Vertical ? axes.InlineReversed ? margin.Bottom : margin.Top : margin.Left),
            Y = placement.Y - floats.Y + (axes.Vertical ? axes.BlockReversed ? margin.Right : margin.Left : margin.Top),
        };
    }

    internal static double FloatInlineFootprint(Box.Box child, bool vertical)
        => vertical ? child.Frame.Height + child.Margin.Vertical : child.Frame.Width + child.Margin.Horizontal;

    /// <summary>
    /// True for <c>position: absolute</c> / <c>fixed</c> boxes, which are
    /// removed from normal flow (CSS 2.1 §9.3.1) and placed in a later pass by
    /// <see cref="Position.PositionLayout"/>. Flex (CSS Flexbox §4) and Grid
    /// (CSS Grid §9) likewise exclude such children from item layout, so this
    /// is shared with <see cref="Flex.FlexLayout"/> / <see cref="Grid.GridLayout"/>.
    /// </summary>
    internal static bool IsOutOfFlow(ComputedStyle? style)
    {
        if (style is null)
        {
            return false;
        }

        if (style.Get(PropertyId.Position) is not CssKeyword k)
        {
            return false;
        }

        var name = k.Name;
        return string.Equals(name, "absolute", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "fixed", StringComparison.OrdinalIgnoreCase);
    }

    internal double InputContentWidth(Box.Box box) => _inline.InputContentWidth(box);

    internal (double Width, double Height) ReplacedSize(ImageBox image, double availableWidth)
        => _inline.ResolveBlockReplacedSize(image, availableWidth, null, availableWidth);

    /// <summary>
    /// Content height of a replaced box whose used content width is
    /// <paramref name="width"/>, such as a stretched or flexed item. A
    /// specified height wins; an auto height follows the width through the
    /// preferred aspect ratio (CSS 2.1 §10.6.2, css-sizing-4 §5). Under a
    /// max-content probe the width is the natural width.
    /// </summary>
    internal double ReplacedHeight(ImageBox image, double width)
    {
        var (naturalWidth, naturalHeight) = ReplacedSize(image, width);
        var heightIsAuto = image.Style?.Get(PropertyId.Height) is CssKeyword { Name: "auto" } or CssPercentage;
        var hasRatio = image.Natural != NaturalDimensions.None || IntrinsicSizes.TryGetAspectRatio(image.Style, out _, out _);
        if (IntrinsicSizes.IsProbe(width) || !heightIsAuto || !hasRatio || naturalWidth <= 0)
        {
            return naturalHeight;
        }

        return width * naturalHeight / naturalWidth;
    }

    /// <summary>
    /// True for an absolutely positioned box whose specified display is
    /// inline-level. Its box is blockified, but its static position is its
    /// place in the line (CSS 2.1 §10.3.7), so it stays in the inline content
    /// of its parent.
    /// </summary>
    internal static bool IsInlineLevelOutOfFlow(Box.Box box)
        => box is not TextBox
            && IsOutOfFlow(box.Style)
            && box.Style!.Get(PropertyId.Display) is CssKeyword { Name: var display }
            && display.StartsWith("inline", StringComparison.OrdinalIgnoreCase);

    // Inline-level out-of-flow boxes in a block-level line align to the
    // text-align position of the line they would have occupied (CSS Position 3
    // §3.5.3 and CSS 2.1 §10.3.7). The inline pass records the line start.
    private static void AlignDirectInlineOutOfFlow(Box.Box anonymous, double containerWidth)
    {
        if (anonymous.Style is not { } style)
        {
            return;
        }

        var mode = style.Get(PropertyId.WritingMode);
        if (mode is CssKeyword { Name: not "horizontal-tb" }
            || HasVisibleInlineContent(anonymous))
        {
            return;
        }

        foreach (var child in anonymous.Children)
        {
            if (!IsInlineLevelOutOfFlow(child))
            {
                continue;
            }

            var top = child.StaticY;
            var bottom = top + Math.Max(child.StaticLineSize, 1);
            var left = 0d;
            var right = containerWidth;
            foreach (var sibling in anonymous.Children)
            {
                var side = GetFloatSide(sibling.Style);
                if (side is null || sibling.Frame.Y >= bottom || sibling.Frame.Bottom <= top)
                {
                    continue;
                }

                if (side == "left")
                {
                    left = Math.Max(left, sibling.Frame.Right);
                }
                else
                {
                    right = Math.Min(right, sibling.Frame.X);
                }
            }

            var rtl = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
            var align = (style.Get(PropertyId.TextAlignAll) as CssKeyword)?.Name ?? "start";
            if (align is "start" or "justify" && left == 0 && right == containerWidth)
            {
                continue;
            }

            align = BlockJustification.LegacyTextPosition(align) ?? align;
            var physical = align switch
            {
                "start" or "justify" => rtl ? "right" : "left",
                "end" => rtl ? "left" : "right",
                _ => align,
            };
            var fraction = physical switch
            {
                "center" => 0.5,
                "right" => 1,
                _ => 0,
            };
            child.SetStaticPosition(left + (right - left) * fraction, child.StaticY, fromRight: rtl);
        }
    }

    private static bool HasVisibleInlineContent(Box.Box box)
    {
        var stack = new Stack<Box.Box>();
        stack.Push(box);
        while (stack.TryPop(out var node))
        {
            if (node is TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    if (!string.IsNullOrWhiteSpace(fragment.Text) && fragment.Width > 0 && fragment.Height > 0)
                    {
                        return true;
                    }
                }

                continue;
            }

            if (!ReferenceEquals(node, box) && node.Style is { } nodeStyle
                && (IsOutOfFlow(nodeStyle) || IsFloat(nodeStyle)))
            {
                continue;
            }

            foreach (var child in node.Children)
            {
                stack.Push(child);
            }
        }

        return false;
    }

    private void LayoutBlock(Box.Box child, double containerWidth, double? containerHeight, ref BlockFlow flow, bool measure, bool reuseHeight, FloatSpace floats)
    {
        // Incremental reuse: a clean subtree laid out under the same constraint
        // space keeps its size and its descendants' (parent-relative) geometry,
        // so we only re-place its root in the parent's block flow. The placement
        // math below mirrors the full path exactly, so the dual-run harness sees
        // no divergence. Measurement mode (inline-block shrink-to-fit) skips
        // reuse — its alignment behaviour differs from the normal pass.
        var cs = new ConstraintSpace(containerWidth, containerHeight, _viewport.Width, _viewport.Height);

        // A box beside floats, or one whose last layout placed floats or met
        // them, depends on more than its constraint space, so it is laid out
        // again.
        var floatCount = floats.Context.Count;
        var besideFloats = floats.Context.HasFloatsBelow(floats.Y + flow.PendingY);
        var reusable = !besideFloats && !child.TouchesFloats;

        // Measurement-mode reuse: an intrinsic-sizing pass over a clean subtree
        // (e.g. an auto-height flex item measuring its content height) only
        // consumes the subtree's height — it never reads the descendants' text
        // fragments. So a clean box measured before under the same measurement
        // constraint replays its cached height without re-shaping a single line.
        // This is what stops one deep DOM change inside a flex root from
        // re-measuring the whole page every frame: the dirty item re-measures,
        // its clean siblings/descendants replay. Width (min/max-content) measures
        // do read fragments, but those short-circuit at the flex layer before
        // reaching here, so this height-only replay is sound.
        if (_incremental && measure && reuseHeight && reusable && !child.SubtreeDirty
            && child.LaidConstraintMeasure == cs && child.Kind != BoxKind.AnonymousBlock)
        {
            flow.Place(child, child.Frame.Width, child.MeasuredHeight, containerWidth: AlignmentWidth(containerWidth, measure));
            child.RelShiftValid = false; // fresh natural frame — see NoteRelaid
            ForgetFinalLayouts(child);
            return;
        }

        if (_incremental && !measure && reusable && !_inline.HasTextGroup && !child.SubtreeDirty && child.LaidConstraint == cs)
        {
            if (child.Kind == BoxKind.AnonymousBlock)
            {
                flow.PlaceLines(child, containerWidth, child.Frame.Height);
                return;
            }

            flow.Place(child, child.Frame.Width, child.Frame.Height, containerWidth: containerWidth);
            // This is a NATURAL stack position: a relative/sticky child reused
            // in place must re-derive its shift from it, even when it lands
            // exactly on the previous pass's shifted frame (see NoteRelaid).
            child.RelShiftValid = false;
            return;
        }

        if (child.Kind == BoxKind.AnonymousBlock)
        {
            // Anonymous blocks take the initial value for box-model properties
            // (margin/padding/border = 0); they only inherit text-formatting for
            // the inline pass.
            child.Margin = Edges.Zero;
            child.Padding = Edges.Zero;
            child.Border = Edges.Zero;

            var inlineHeight = _inline.Layout(child, containerWidth, measure, verticalLines: false, containerHeight, floats with { Y = floats.Y + flow.PendingY });
            if (!measure)
            {
                AlignDirectInlineOutOfFlow(child, containerWidth);
            }
            flow.PlaceLines(child, containerWidth, inlineHeight);
            child.TouchesFloats = besideFloats || floats.Context.Count != floatCount;
            Stamp(child, cs, measure);
            return;
        }

        ResolveBoxModel(child, containerWidth);

        // Flex, grid and replaced boxes keep their children's margins inside;
        // block children overwrite these when margins pass through.
        child.ChildMarginTop = default;
        child.ChildMarginBottom = default;
        child.ChildMarginsCollapseThrough = false;

        // The top border edge the box would have without clearance, from the
        // margins known before its contents are laid out (CSS 2.2 §9.5.2).
        var hypotheticalTop = flow.AtTop && flow.CollapseTop
            ? flow.Y
            : flow.Y + flow.Pending.Append(MarginStrut.Of(child.Margin.Top)).Collapsed;
        double? borderTop = null;
        if (GetClearSide(child.Style) is { } clear && floats.Context.ClearY(clear) - floats.Y is var clearY && clearY > hypotheticalTop)
        {
            borderTop = clearY;
        }

        // CSS 2.2 §9.5: the border box of a block formatting context root or
        // a block-level replaced box does not overlap the floats of the
        // context it sits in.
        var avoidsFloats = child is ImageBox || EstablishesFormattingContext(child);
        if (avoidsFloats && floats.Context.HasFloatsBelow(floats.Y + (borderTop ?? hypotheticalTop)))
        {
            LayoutBesideFloats(child, containerWidth, containerHeight, ref flow, measure, reuseHeight, floats, hypotheticalTop, borderTop);
            child.TouchesFloats = true;
            Stamp(child, cs, measure);
            return;
        }

        // A block-level replaced box takes its used size from CSS 2.2
        // §10.3.4 and §10.6.2, the same as inline, and auto margins absorb
        // the free space.
        if (child is ImageBox image)
        {
            var (imageWidth, imageHeight) = _inline.ResolveBlockReplacedSize(image, containerWidth, containerHeight, containerWidth);
            var alignmentWidth = AlignmentWidth(containerWidth, measure);
            ResolveHorizontalMargins(image, alignmentWidth, imageWidth);
            SetCollapsedMargins(image, separatesBottom: true, zeroHeight: false);
            flow.Place(
                image,
                imageWidth + image.Padding.Horizontal + image.Border.Horizontal,
                imageHeight + image.Padding.Vertical + image.Border.Vertical,
                borderTop, alignmentWidth);
            child.TouchesFloats = besideFloats;
            Stamp(image, cs, measure);
            return;
        }

        // The contents of a box that shares the float context see the floats
        // from its content box, whose position is known only once its
        // contents have resolved the margins that collapse through its top.
        // When that position differs from the estimate and floats are
        // involved, the box is laid out again from the resolved position.
        var shares = !EstablishesFormattingContext(child);
        var estimate = borderTop ?? hypotheticalTop;
        var start = flow;
        for (var pass = 0; ; pass++)
        {
            FloatSpace? inner = shares
                ? new FloatSpace(
                    floats.Context,
                    floats.X + child.Margin.Left + child.Border.Left + child.Padding.Left,
                    floats.Y + estimate + child.Border.Top + child.Padding.Top)
                : null;
            LayoutBlockContents(child, containerWidth, containerHeight, ref flow, measure, reuseHeight, inner, borderTop);
            if (pass > 0 || !shares || Math.Abs(child.Frame.Y - estimate) < 0.01
                || (floats.Context.Count == floatCount && !floats.Context.HasFloatsBelow(floats.Y + Math.Min(estimate, child.Frame.Y))))
            {
                break;
            }

            estimate = child.Frame.Y;
            floats.Context.Rollback(floatCount);
            flow = start;
            ResolveBoxModel(child, containerWidth);
        }

        child.TouchesFloats = besideFloats || floats.Context.Count != floatCount;
        Stamp(child, cs, measure);
    }

    /// <summary>Lays out a non-replaced block's contents at its used width
    /// and places it in <paramref name="flow"/>.</summary>
    private void LayoutBlockContents(
        Box.Box child, double containerWidth, double? containerHeight, ref BlockFlow flow, bool measure, bool reuseHeight, FloatSpace? floats, double? borderTop)
    {
        // Height first: a definite height plus a preferred aspect ratio can
        // transfer into an auto width (css-sizing-4 §5), so the width
        // resolution below needs it.
        var explicitHeight = ClampedHeight(child, containerHeight)
            ?? OrthogonalInlineSize(child, containerWidth, containerHeight);
        child.IntrinsicTransferredMinWidth = null;
        var cyclic = _intrinsicInlineProbe && IntrinsicSizes.ContainsPercentage(child.Style?.Get(PropertyId.Width));
        var transferredWidth = TransferredWidth(child, explicitHeight, cyclic);
        var preferredWidth = transferredWidth;
        var justification = BlockJustification.For(child);
        if (justification.Position == "stretch" && child.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" })
        {
            preferredWidth = Math.Max(0, containerWidth - child.Margin.Horizontal - child.Border.Horizontal - child.Padding.Horizontal);
        }
        if (preferredWidth is null && explicitHeight is { } inlineSize
            && child.Parent?.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" }
            && child.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
            && child.Style.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" }
            && !IsGridContainer(child.Style) && !Table.TableLayout.IsTable(child))
        {
            // In horizontal block flow the orthogonal child's auto width is its
            // content-based block size. Resolve margins in the parent's axes below.
            preferredWidth = IsFlexContainer(child.Style)
                ? new Flex.FlexLayout(this, _viewport).OrthogonalWidth(child, inlineSize)
                : LayoutVerticalItem(child, inlineSize, null, containerWidth, measure: true);
        }

        if (justification.FitAuto && preferredWidth is null && !IntrinsicSizes.IsProbe(containerWidth))
        {
            preferredWidth = AutoFitContentWidth(child, containerWidth,
                explicitHeight ?? (IsQuirksMode(child) ? containerHeight : null));
        }

        // A min-content probe has zero space for wrapping but no definite
        // containing width for a stretch maximum (CSS Sizing 3 §5.2).
        var minProbe = measure && containerWidth == 0;
        var probeContentHeight = explicitHeight ?? (IsQuirksMode(child) ? containerHeight : null);
        var width = minProbe && preferredWidth is null
            && child.Style?.Get(PropertyId.Width) is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" or "stretch" } }
            ? 0 : minProbe && IsStretchKeyword(child.Style?.Get(PropertyId.MaxWidth))
                ? ContentWidth(child, IntrinsicSizes.ProbeWidth, preferredWidth, availableWidth: 0, containerHeight: containerHeight, definiteHeight: probeContentHeight)
                : ContentWidth(child, containerWidth, preferredWidth, containerHeight: containerHeight, definiteHeight: probeContentHeight);
        child.InlineSizeIsContentBased = transferredWidth is not null
            || IntrinsicSizes.IsIntrinsicSizeKeyword(child.Style?.Get(PropertyId.Width))
                && !(IntrinsicSizes.IsProbe(containerWidth) && child.Style?.Get(PropertyId.Width) is CssFunctionValue { Name: "fit-content" } fit
                    && IntrinsicSizes.ContainsPercentage(fit))
            || IntrinsicSizes.TryGetPreferredRatio(child.Style, out _)
                && ContentBoxSize(child, ResolveMaxLength(child.Style, PropertyId.MaxHeight, containerHeight, _viewport),
                    horizontal: false) is not null;
        var alignmentWidth = AlignmentWidth(containerWidth, measure);
        ResolveHorizontalMargins(child, alignmentWidth, width);

        // A definite grid layout returns the assigned height, not the track extent.
        if (explicitHeight is { } specified && IsGridContainer(child.Style))
        {
            var intrinsicMin = child.Style!.Get(PropertyId.MinHeight) is CssKeyword { Name: "min-content" or "max-content" };
            var intrinsicMax = child.Style.Get(PropertyId.MaxHeight) is CssKeyword { Name: "min-content" or "max-content" };
            if (intrinsicMin || intrinsicMax)
            {
                var natural = LayoutItem(child, width, null, subgrid: default, measure: true, reuseHeight: true);
                var minimum = intrinsicMin ? natural : ResolveMinHeight(child, containerHeight) ?? 0;
                explicitHeight = Math.Max(minimum, intrinsicMax ? Math.Min(specified, natural) : specified);
            }
        }

        var height = LayoutAtWidth(child, width, explicitHeight, containerHeight, measure, reuseHeight, floats);
        flow.Place(child, width + child.Padding.Horizontal + child.Border.Horizontal, height, borderTop, alignmentWidth);
    }

    /// <summary>The outside marker of list item <paramref name="box"/>, its
    /// first child or the first child of its first anonymous block, with
    /// that parent's content origin in the item's content box.</summary>
    internal static (MarkerBox Marker, double ParentX, double ParentY)? OutsideMarker(Box.Box box)
    {
        if (box.Children.Count == 0)
        {
            return null;
        }

        return box.Children[0] switch
        {
            MarkerBox { Position: MarkerPosition.Outside } marker => (marker, 0, 0),
            { Kind: BoxKind.AnonymousBlock, Children: [MarkerBox { Position: MarkerPosition.Outside } marker, ..] } holder
                => (marker, holder.Frame.X, holder.Frame.Y),
            _ => null,
        };
    }

    /// <summary>
    /// Lays out a non-replaced block's contents at content width
    /// <paramref name="width"/>, sets the margins it passes to its parent's
    /// flow and returns its border-box height.
    /// </summary>
    internal double LayoutAtWidth(Box.Box child, double width, double? explicitHeight, double? containerHeight, bool measure, bool reuseHeight, FloatSpace? floats)
    {
        // Flex container: hand off to the flex formatting context. Flex sizes
        // its items inside the container's content box; the result replaces
        // what block stacking would have produced.
        double? childPercentageBasis = explicitHeight;
        if (childPercentageBasis is null)
        {
            if (!IntrinsicSizes.IsProbe(width) && IntrinsicSizes.TryGetPreferredRatio(child.Style, out var childRatio))
            {
                childPercentageBasis = IntrinsicSizes.RatioContentHeight(child, width, childRatio);
            }
            else if (IsQuirksMode(child))
            {
                childPercentageBasis = containerHeight;
            }
        }
        var childContentHeight = LayoutContents(child, width, explicitHeight, measure, reuseHeight, floats, quirkHeight: childPercentageBasis);
        if (OutsideMarker(child) is var (marker, parentX, parentY))
        {
            childContentHeight = Math.Max(childContentHeight, _inline.PlaceOutsideMarker(child, marker, parentX, parentY, width));
        }

        // The specified table height is a minimum for its rows (CSS 2.2 §17.5.3).
        if (explicitHeight is { } specified && Table.TableLayout.IsTable(child))
        {
            explicitHeight = Math.Max(specified, childContentHeight);
        }
        var resolvedHeight = explicitHeight is { } clampedExplicit
            ? ClampHeight(child, clampedExplicit, containerHeight, contentHeight: childContentHeight)
            : AutoHeight(child, width, containerHeight, ref childContentHeight, measure, reuseHeight);
        if (explicitHeight is not null && resolvedHeight != explicitHeight
            && (IsFlexContainer(child.Style) || IsGridContainer(child.Style) || Table.TableLayout.IsTable(child)))
        {
            childContentHeight = LayoutContents(child, width, resolvedHeight, measure, reuseHeight, floats);
        }

        if (!measure)
        {
            AlignBlockContent(child, resolvedHeight, childContentHeight, containerHeight);
        }
        // A min-height or max-height that changed the height separates the
        // last child's bottom margin from the box's (CSS 2.2 §8.3.1), so that
        // the margin overflows instead of growing the used height.
        var separatesBottom = (explicitHeight is { } specifiedHeight && specifiedHeight != 0)
            || resolvedHeight != childContentHeight;
        SetCollapsedMargins(child, separatesBottom, resolvedHeight == 0);
        return resolvedHeight + child.Padding.Vertical + child.Border.Vertical;
    }

    /// <summary>
    /// CSS 2.2 §9.5: places a block formatting context root or a block-level
    /// replaced box at the first position at or below its hypothetical top
    /// or <paramref name="borderTop"/> where its border box fits between the floats.
    /// An auto width can shrink to the space between the floats.
    /// </summary>
    private void LayoutBesideFloats(
        Box.Box child, double containerWidth, double? containerHeight, ref BlockFlow flow, bool measure, bool reuseHeight, FloatSpace floats, double hypotheticalTop, double? borderTop)
    {
        var context = floats.Context;
        var explicitHeight = child is ImageBox ? null : ClampedHeight(child, containerHeight);
        var transferredWidth = TransferredWidth(child, explicitHeight);
        var justification = BlockJustification.For(child);
        var rtl = child.Parent?.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var leftAuto = IsAutoMargin(child.Style, PropertyId.MarginLeft);
        var rightAuto = IsAutoMargin(child.Style, PropertyId.MarginRight);
        var stretch = child.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" or "stretch" or "-moz-available" or "-webkit-fill-available" };
        var margin = child.Margin;
        var edges = child.Border.Horizontal + child.Padding.Horizontal;
        var top = borderTop ?? hypotheticalTop;
        double x, width, height;
        var band = 0d;
        while (true)
        {
            var y = floats.Y + top;
            var (leftEdge, rightEdge) = context.BlockEdgesAt(y, band);
            var l = leftEdge - floats.X;
            var r = rightEdge - floats.X;
            var narrowed = l > margin.Left || r < containerWidth - margin.Right;
            // Floats constrain this formatting context. A nested block may
            // use its negative margin to reach the context's available space.
            var bandLeft = Math.Max(l, -floats.X);
            var bandRight = Math.Min(r, context.InlineSize - floats.X);
            var left = Math.Max(narrowed ? bandLeft : l, margin.Left);
            var right = Math.Min(narrowed ? bandRight : r, containerWidth - margin.Right);
            var insideLeft = Math.Max(0, l);
            var insideRight = Math.Min(containerWidth, r);
            if (narrowed && stretch && -margin.Horizontal <= insideRight - insideLeft)
            {
                // The auto width can shrink to the slot inside the containing
                // block without making its margin box narrower than zero.
                left = Math.Max(left, insideLeft);
                right = Math.Min(right, insideRight);
            }

            var available = Math.Max(0, right - left - edges);
            double content;
            if (child is ImageBox image)
            {
                // Floats narrow the available margin box, not the percentage basis.
                var slot = available + edges + margin.Horizontal;
                var (w, h) = _inline.ResolveReplacedSize(image, slot, IntrinsicSizes.PercentageBasis(containerWidth), containerHeight, slot);
                content = w;
                height = h + image.Padding.Vertical + image.Border.Vertical;
                SetCollapsedMargins(image, separatesBottom: true, zeroHeight: false);
            }
            else
            {
                var preferred = transferredWidth;
                if (justification.FitAuto && preferred is null && !HasExplicitWidth(child.Style))
                {
                    preferred = FitContentWidth(child, available, containerWidth);
                }
                content = ContentWidth(child, containerWidth, preferred, available, containerHeight, explicitHeight);
                height = 0;
            }

            width = content + edges;
            var footprint = Table.TableLayout.IsTable(child) ? Tables.WidthIncludingCaptions(child, content) : width;
            var slack = right - left - footprint;
            x = slack > 0 && leftAuto && rightAuto ? left + slack / 2
                : justification.Active && !(slack > 0 && (leftAuto || rightAuto))
                    ? left + justification.Offset(child, right - left, footprint, vertical: false)
                : rtl || (slack > 0 && leftAuto) ? right - footprint
                : left;

            // A trailing positive margin can extend past the container. A
            // border box still needs room beside the float's margin box.
            var overlaps = x < l - 0.01 || x + footprint > r + 0.01;
            var overflowed = narrowed && (rtl
                ? x < Math.Max(l, Math.Min(0, margin.Left)) - 0.01
                : x + footprint > Math.Min(r, containerWidth - Math.Min(0, margin.Right)) + 0.01);
            var minimumWidthFits = !narrowed || !stretch || -margin.Horizontal <= bandRight - bandLeft;
            if ((!overlaps && !overflowed && minimumWidthFits) || context.NextBottom(y, y + Math.Max(band, 0.01)) is not { } next)
            {
                if (child is not ImageBox)
                {
                    height = LayoutAtWidth(child, content, explicitHeight, containerHeight, measure, reuseHeight, floats: null);
                }

                if (height <= band + 0.01 || context.BlockEdgesAt(y, height) == (leftEdge, rightEdge))
                {
                    break;
                }

                band = height;
                continue;
            }

            top = next - floats.Y;
            band = 0;
        }

        flow.Place(child, width, height, borderTop is not null || top != hypotheticalTop ? top : null);
        child.Frame = child.Frame with { X = x };
    }

    /// <summary>Combines <paramref name="child"/>'s own margins with the child
    /// margins that pass through its edges, for its parent's block flow. A
    /// zero used height collapses its own margins through when no border,
    /// padding or content separates its edges (CSS 2.2 §8.3.1).</summary>
    private static void SetCollapsedMargins(Box.Box child, bool separatesBottom, bool zeroHeight)
    {
        child.CollapsedMarginTop = MarginStrut.Of(child.Margin.Top).Append(child.ChildMarginTop);
        child.CollapsedMarginBottom = separatesBottom
            ? MarginStrut.Of(child.Margin.Bottom)
            : MarginStrut.Of(child.Margin.Bottom).Append(child.ChildMarginBottom);
        child.ChildMarginsCollapseOutBottom = !separatesBottom;
        child.MarginsCollapseThrough = zeroHeight
            && child.ChildMarginsCollapseThrough
            && child.Padding.Vertical == 0
            && child.Border.Vertical == 0;
    }

    /// <summary>
    /// Scroll-measure bookkeeping for a box this pass actually (re)laid out:
    /// its cached subtree extent (and every ancestor's) no longer describes
    /// the tree, and if it is a scroll container it owes a scoped re-measure.
    /// Queuing on a re-lay is deliberately conservative — re-recording
    /// unchanged geometry is a harmless overwrite, while missing a changed
    /// scroller would serve stale scroll ranges. No-op without a sink.
    /// </summary>
    internal void NoteRelaid(Box.Box box)
    {
        // A seam that (re)lays a box writes a fresh NATURAL frame, so the
        // relative/sticky idempotency bookkeeping must die with it: keeping
        // it would let a fresh natural frame that happens to equal the
        // previous shifted frame re-base on a stale origin. Unconditional —
        // the scroll sink gate below only governs measurement bookkeeping.
        box.RelShiftValid = false;
        var sink = RelaidScrollerSink;
        if (sink is null)
        {
            return;
        }

        Scroll.ScrollOverflowMeasurer.InvalidateExtentsToRoot(box);
        if (box.Element is not null
            && !box.ScrollMeasureQueued
            && (Scroll.ScrollOverflowMeasurer.Classify(box) & Scroll.ScrollBoxFlags.ScrollContainer) != 0)
        {
            box.ScrollMeasureQueued = true;
            sink.Add(box);
        }
    }

    /// <summary>Scroll-measure bookkeeping for a frame moved in place by the
    /// position pass (relative/sticky shift): the box's own cached extent is
    /// frame-origin-relative and stays exact, but every ancestor's union now
    /// includes a moved rect. No-op without a sink.</summary>
    internal void NoteFrameMoved(Box.Box box)
    {
        if (RelaidScrollerSink is null)
        {
            return;
        }

        Scroll.ScrollOverflowMeasurer.InvalidateExtentsToRoot(box);
    }

    /// <summary>Record the constraint space a freshly laid-out box was computed
    /// under so a later frame can reuse it. The normal pass also clears the dirty
    /// mark; the measurement pass records only its own (height-only) reuse key and
    /// leaves the dirty mark for the normal pass to clear. No-op off the
    /// incremental path.</summary>
    private void Stamp(Box.Box box, ConstraintSpace cs, bool measure)
    {
        ForgetFinalLayouts(box);
        if (!_incremental)
        {
            return;
        }

        NoteRelaid(box);
        if (measure)
        {
            box.LaidConstraintMeasure = cs;
            box.MeasuredHeight = box.Frame.Height;
            return;
        }
        box.LaidConstraint = cs;
        box.SubtreeDirty = false;
    }

    /// <summary>A pass rewrote <paramref name="box"/>'s frames, so no earlier
    /// final layout of it may be replayed: a replay keeps the frames as they
    /// are and returns the extent of the layout it remembers.</summary>
    private static void ForgetFinalLayouts(Box.Box box)
    {
        box.LaidConstraint = null;
        box.ItemLaidConstraint = null;
    }

    // Intrinsic probes measure the contribution before alignment. An RTL
    // offset in a zero-width probe would move that contribution off the left.
    private static double? AlignmentWidth(double width, bool measure)
        => measure && (width == 0 || IntrinsicSizes.IsProbe(width)) ? null : width;

    /// <summary>Resolves normal-flow horizontal margins after sizing the border
    /// box. Auto margins share positive space. An over-constrained box keeps
    /// the containing block's start margin (CSS 2.2 §10.3.3).</summary>
    private static void ResolveHorizontalMargins(Box.Box child, double? alignmentWidth, double usedWidth)
    {
        if (alignmentWidth is not { } containerWidth)
        {
            return;
        }

        var margin = child.Margin;
        var slack = containerWidth - usedWidth - child.Padding.Horizontal - child.Border.Horizontal - margin.Horizontal;
        if (slack == 0)
        {
            return;
        }

        if (slack > 0)
        {
            var leftAuto = IsAutoMargin(child.Style, PropertyId.MarginLeft);
            var rightAuto = IsAutoMargin(child.Style, PropertyId.MarginRight);
            if (leftAuto || rightAuto)
            {
                var share = leftAuto && rightAuto ? slack / 2 : slack;
                child.Margin = margin with { Left = leftAuto ? share : margin.Left, Right = rightAuto ? share : margin.Right };
                return;
            }
        }

        // BlockFlow places the border box from the physical left. In RTL the
        // physical right margin governs placement, including negative slack.
        // The root block's containing block inherits the root's direction.
        if ((child.Parent?.Style ?? child.Style)?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }
            && !BlockJustification.For(child).Active)
        {
            child.Margin = margin with { Left = margin.Left + slack };
        }
    }

    private static bool IsAutoMargin(ComputedStyle? style, PropertyId property)
        => style is not null && style.Get(property) is CssKeyword k && k.Name == "auto";

    internal static bool IsFlexContainer(ComputedStyle? style)
    {
        if (style is null)
        {
            return false;
        }

        if (style.Get(PropertyId.Display) is not CssKeyword k)
        {
            return false;
        }

        return k.Name.Equals("flex", StringComparison.OrdinalIgnoreCase)
            || k.Name.Equals("inline-flex", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsGridContainer(ComputedStyle? style)
    {
        if (style is null)
        {
            return false;
        }

        if (style.Get(PropertyId.Display) is not CssKeyword k)
        {
            return false;
        }

        return k.Name.Equals("grid", StringComparison.OrdinalIgnoreCase)
            || k.Name.Equals("inline-grid", StringComparison.OrdinalIgnoreCase)
            || k.Name.Equals("grid-lanes", StringComparison.OrdinalIgnoreCase)
            || k.Name.Equals("inline-grid-lanes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExplicitWidth(ComputedStyle? style)
    {
        if (style is null)
        {
            return false;
        }

        var value = style.Get(PropertyId.Width);
        return value is not (CssKeyword { Name: "auto" } or CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } });
    }

    internal Edges ResolveBoxBorder(Box.Box box)
        => Table.TableLayout.UsesCollapsedBorders(box.Style) ? Table.TableLayout.CollapsedOuterEdges(box, _viewport, Tables) : new Edges(
            ResolveBorderWidth(box.Style, PropertyId.BorderTopWidth, PropertyId.BorderTopStyle, _viewport),
            ResolveBorderWidth(box.Style, PropertyId.BorderRightWidth, PropertyId.BorderRightStyle, _viewport),
            ResolveBorderWidth(box.Style, PropertyId.BorderBottomWidth, PropertyId.BorderBottomStyle, _viewport),
            ResolveBorderWidth(box.Style, PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle, _viewport));

    internal static Edges ResolvePadding(ComputedStyle? style, double? basis, Size? viewport)
        => Table.TableLayout.UsesCollapsedBorders(style) ? Edges.Zero : new Edges(
            ResolveLength(style, PropertyId.PaddingTop, basis, viewport) ?? 0,
            ResolveLength(style, PropertyId.PaddingRight, basis, viewport) ?? 0,
            ResolveLength(style, PropertyId.PaddingBottom, basis, viewport) ?? 0,
            ResolveLength(style, PropertyId.PaddingLeft, basis, viewport) ?? 0);

    internal void ResolveBoxModel(Box.Box box, double containerWidth)
        => (box.Margin, box.Padding, box.Border) = ResolveBoxEdges(box, containerWidth);

    private (Edges Margin, Edges Padding, Edges Border) ResolveBoxEdges(Box.Box box, double containerWidth)
    {
        var style = box.Style;
        // CSS 2.1 §8.3/§8.4: percentage margins and padding on ALL FOUR sides
        // resolve against the containing block's WIDTH — including the
        // vertical ones. (That's what makes the `padding-bottom: %`
        // aspect-ratio trick work: x.com's profile banner is
        // `padding-bottom: 33.33%` of the column width, not of the viewport
        // height.)
        var basis = IntrinsicSizes.PercentageBasis(containerWidth) ?? 0;
        var margin = new Edges(
            ResolveLength(style, PropertyId.MarginTop, basis, _viewport) ?? 0,
            ResolveLength(style, PropertyId.MarginRight, basis, _viewport) ?? 0,
            ResolveLength(style, PropertyId.MarginBottom, basis, _viewport) ?? 0,
            ResolveLength(style, PropertyId.MarginLeft, basis, _viewport) ?? 0);

        var padding = ResolvePadding(style, basis, _viewport);

        return (margin, padding, ResolveBoxBorder(box));
    }

    /// <summary>css-sizing-3 §3.2: the <c>stretch</c> keyword and its
    /// <c>-webkit-fill-available</c> alias apply stretch-fit sizing.</summary>
    internal static bool IsStretchKeyword(CssValue? value)
        => value is CssKeyword { Name: "stretch" or "-webkit-fill-available" or "-moz-available" };

    // css-sizing-4 §3.2: stretch(<length-percentage>) resolves its argument
    // like a standalone length-percentage and sizes the margin box to it.
    private static bool TryResolveStretchFunction(CssValue? value, double? percentageBasis, Size? viewport, out double marginBox)
    {
        if (value is CssFunctionValue { Name: "stretch", Arguments: [var argument] }
            && ResolveLength(argument, percentageBasis, viewport, allowAuto: true) is { } length)
        {
            marginBox = Math.Max(0, length);
            return true;
        }

        marginBox = 0;
        return false;
    }

    // Computed margins with auto treated as zero (css-sizing-3 §4.2,
    // css-sizing-4 §3.2). The box's used margins are not resolved yet when
    // sizing reads this, so only authored percentages or lengths remain.
    private static double StretchMargin(Box.Box box, bool horizontal)
    {
        var style = box.Style;
        var margin = box.Margin;
        return horizontal
            ? (IsAutoMargin(style, PropertyId.MarginLeft) ? 0 : margin.Left)
                + (IsAutoMargin(style, PropertyId.MarginRight) ? 0 : margin.Right)
            : (IsAutoMargin(style, PropertyId.MarginTop) ? 0 : margin.Top)
                + (IsAutoMargin(style, PropertyId.MarginBottom) ? 0 : margin.Bottom);
    }

    // css-sizing-4 issue 11044: a block-level child's block margin that
    // collapses through its containing block's edge does not reduce the
    // stretch size, unless the containing block establishes a formatting
    // context or keeps the margin inside with a border or padding.
    private static double StretchBlockMargins(Box.Box box)
    {
        var style = box.Style;
        var margin = box.Margin;
        var top = IsAutoMargin(style, PropertyId.MarginTop) ? 0 : margin.Top;
        var bottom = IsAutoMargin(style, PropertyId.MarginBottom) ? 0 : margin.Bottom;
        if (!CollapsesBlockMarginsWithParent(box))
        {
            return top + bottom;
        }

        var containing = box.Parent;
        while (containing is { Kind: BoxKind.AnonymousBlock } && containing.Parent is { } outer)
        {
            containing = outer;
        }

        if (containing is null || IntrinsicSizes.VerticalInlineAxis(containing) || !IsBlockFlowWithoutFormattingContext(containing))
        {
            return top + bottom;
        }

        if (containing.Border.Top + containing.Padding.Top == 0)
        {
            top = 0;
        }

        if (containing.Border.Bottom + containing.Padding.Bottom == 0)
        {
            bottom = 0;
        }

        return top + bottom;
    }

    // True for an in-flow block-level box whose block margins collapse with
    // its parent's. A block formatting context a box establishes affects its
    // children, not its own margins (CSS 2.2 §8.3.1, §9.4.1).
    private static bool CollapsesBlockMarginsWithParent(Box.Box box)
    {
        if (box is not BlockBox || box.Kind == BoxKind.AnonymousBlock || box.Style is not { } style || box.Parent is not { } parent)
        {
            return false;
        }

        if (IsFlexContainer(parent.Style) || IsGridContainer(parent.Style)
            || IsOutOfFlow(style) || GetFloatSide(style) is not null)
        {
            return false;
        }

        return style.Get(PropertyId.Display) is CssKeyword { Name: "block" or "list-item" or "flow-root" or "table" };
    }

    private static double StretchContentFromMarginBox(Box.Box box, double marginBox, double margins, bool horizontal)
    {
        var edges = horizontal
            ? box.Padding.Horizontal + box.Border.Horizontal
            : box.Padding.Vertical + box.Border.Vertical;
        return Math.Max(0, marginBox - margins - edges);
    }

    // css-sizing-3 §4.2 and css-sizing-4 §3.2 on the block axis. The keyword
    // fills the containing block and ignores margins collapsing through it;
    // stretch() ignores margin collapsing and takes every own margin off its
    // argument. Null means the value behaves as auto.
    private double? StretchContentHeight(Box.Box box, CssValue? value, double? containerHeight)
    {
        if (IsStretchKeyword(value))
        {
            return containerHeight is { } available
                ? StretchContentFromMarginBox(box, available, StretchBlockMargins(box), horizontal: false)
                : null;
        }

        return TryResolveStretchFunction(value, containerHeight, _viewport, out var marginBox)
            ? StretchContentFromMarginBox(box, marginBox, StretchMargin(box, horizontal: false), horizontal: false)
            : null;
    }

    // Stretch resolution for boxes outside block flow (inline-level, replaced
    // and positioned boxes): the containing block size and its percentage
    // basis are the same definite length, and margins never collapse.
    internal static double? StretchInlineSize(Box.Box box, CssValue? value, double? available, double? percentageBasis, Size? viewport, bool horizontal)
    {
        if (IsStretchKeyword(value))
        {
            return available is { } space && percentageBasis is not null
                ? StretchContentFromMarginBox(box, space, StretchMargin(box, horizontal), horizontal)
                : null;
        }

        return TryResolveStretchFunction(value, percentageBasis, viewport, out var marginBox)
            ? StretchContentFromMarginBox(box, marginBox, StretchMargin(box, horizontal), horizontal)
            : null;
    }

    internal static double? StretchInlineWidth(Box.Box box, double? containingWidth, double? percentageBasis, Size? viewport)
        => StretchInlineSize(box, box.Style?.Get(PropertyId.Width), containingWidth, percentageBasis, viewport, horizontal: true);

    internal static double? StretchInlineWidthBound(Box.Box box, CssValue? value, double? containingWidth, double? percentageBasis, Size? viewport)
        => StretchInlineSize(box, value, containingWidth, percentageBasis, viewport, horizontal: true);

    internal static double? StretchInlineHeight(Box.Box box, double? containingHeight, double? percentageBasis, Size? viewport)
        => StretchInlineSize(box, box.Style?.Get(PropertyId.Height), containingHeight, percentageBasis, viewport, horizontal: false);

    internal static double? StretchInlineHeightBound(Box.Box box, CssValue? value, double? containingHeight, double? percentageBasis, Size? viewport)
        => StretchInlineSize(box, value, containingHeight, percentageBasis, viewport, horizontal: false);

    internal double ContentWidth(Box.Box box, double containerWidth, double? transferredWidth = null, double? availableWidth = null,
        double? containerHeight = null, double? definiteHeight = null)
    {
        // CSS 2.1 §10.4 + css-sizing-3 §5: tentative width is `width` when it
        // resolves — a length/percentage or an intrinsic sizing keyword — else
        // the aspect-ratio transferred size (css-sizing-4 §5), else the
        // available space within the parent. The tentative width is then
        // clamped by `max-width` (upper bound) and `min-width` (lower bound),
        // which accept the same intrinsic keywords on the inline axis.
        // Honouring max-width is what makes the classic "max-width: 35em"
        // narrow-column layout work (justinjackson.ca/words.html, MDN, etc).
        // A max-content probe stays a probe for the box's own content: an
        // indefinite size less the box's edges is still indefinite.
        var available = availableWidth ?? (IntrinsicSizes.IsProbe(containerWidth)
            ? containerWidth
            : Math.Max(0, containerWidth - box.Margin.Horizontal - box.Border.Horizontal - box.Padding.Horizontal));
        var basis = IntrinsicSizes.PercentageBasis(containerWidth);

        // css-sizing-3 §4.2: stretch fills the available space, and behaves
        // as auto under an indefinite (probe) containing block. The stretch()
        // function sizes the margin box to its argument (css-sizing-4 §3.2).
        var widthValue = box.Style?.Get(PropertyId.Width);
        double? stretched = null;
        if (IsStretchKeyword(widthValue))
        {
            stretched = basis is null ? null : Math.Max(0, available);
        }
        else if (TryResolveStretchFunction(widthValue, basis, _viewport, out var marginBox))
        {
            stretched = StretchContentFromMarginBox(box, marginBox, StretchMargin(box, horizontal: true), horizontal: true);
        }

        double tentative;
        var cyclicPreferred = _intrinsicInlineProbe && box is not ImageBox
            && IntrinsicSizes.ContainsPercentage(widthValue);
        if (stretched is { } stretchedWidth)
        {
            tentative = stretchedWidth;
        }
        else if (!cyclicPreferred
            && ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, basis, _viewport, allowAuto: true), horizontal: true) is { } w)
        {
            tentative = w;
        }
        else if (transferredWidth is { } tw)
        {
            tentative = tw;
        }
        else if (TryResolveIntrinsicWidth(box.Style?.Get(PropertyId.Width), box, available, containerWidth, out var intrinsic, definiteHeight))
        {
            tentative = intrinsic;
        }
        else if (box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-lr" or "vertical-rl" or "sideways-lr" or "sideways-rl" }
            && box.Parent?.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" }
            && IntrinsicSizes.ContainedWidth(box) is { } contained)
        {
            // An orthogonal child's block size comes from its content.
            tentative = contained;
        }
        else if (box is not InlineBox && Inline.InlineLayout.IsSingleLineInput(box.Element))
        {
            // A blockified text field or button-type input keeps its intrinsic
            // width: its size attribute or its one-line label (HTML §15.5.4,
            // §15.5.15).
            _inline.LayoutBlockTextControl(box, available);
            tentative = box.TextControlWidth ?? 0;
        }
        else if (box is not InlineBox && Inline.InlineLayout.IsRangeInput(box.Element))
        {
            // HTML §15.5.8: a blockified range control keeps its track width.
            tentative = _inline.InputContentWidth(box);
        }
        else if (box is not InlineBox && Inline.InlineLayout.IsTextarea(box.Element))
        {
            // HTML §15.5.16: a blockified textarea keeps its cols width.
            tentative = _inline.TextareaContentWidth(box);
        }
        else if (box is not InlineBox && box.GeneratedFor is null
            && box.Element is { LocalName: "select", Namespace: Starling.Dom.Element.HtmlNamespace })
        {
            // HTML §15.5.15. A block-level select keeps its intrinsic
            // inline size, including any size containment override.
            tentative = MaxContentWidth(box, containerWidth);
        }
        else if (box is not InlineBox && box.Element is { LocalName: "button", Namespace: Starling.Dom.Element.HtmlNamespace })
        {
            // HTML §15.5.4: an auto-width button is fit-content sized, also
            // when it is block-level; a long label wraps at the available width.
            tentative = FitContentWidth(box, available, containerWidth);
        }
        else if (Table.TableLayout.IsTable(box))
        {
            // CSS 2.1 §17.5.2.2: an auto-width table is as wide as its columns
            // need, within the available space.
            tentative = Math.Min(available, Tables.ContentWidths(box).Max);
        }
        else
        {
            tentative = available;
        }

        if (box.Style?.Get(PropertyId.Width) is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" or "stretch" } } size)
        {
            tentative = ApplySize(box, size, tentative, basis, horizontal: true);
        }

        var (transferredMinWidth, transferredMaxWidth) = TransferredHeightConstraints(box, containerHeight);
        var used = ClampWidth(box, tentative, available, containerWidth,
            transferredMin: transferredMinWidth, transferredMax: transferredMaxWidth, containerHeight: containerHeight,
            definiteHeight: definiteHeight);

        // CSS 2.1 §17.5.2: a table is never narrower than its columns need.
        return Table.TableLayout.IsTable(box)
            ? Math.Max(used, Tables.ContentWidths(box).Min)
            : used;
    }

    /// <summary>
    /// CSS 2.1 §10.4: clamp a tentative content width by <c>max-width</c>,
    /// then <c>min-width</c>, so the minimum wins. <paramref name="available"/>
    /// is the stretch size a <c>fit-content</c> bound uses, and
    /// <paramref name="stretchAvailable"/> overrides the content-box stretch
    /// size for <c>stretch</c> bounds when an inset-modified containing block
    /// differs from the containing block.
    /// </summary>
    internal double ClampWidth(Box.Box box, double tentative, double available, double containerWidth,
        double? stretchAvailable = null, double? transferredMin = null, double? transferredMax = null,
        double? containerHeight = null, double? definiteHeight = null, double? naturalBlockSize = null)
    {
        var basis = IntrinsicSizes.PercentageBasis(containerWidth);
        var stretch = Math.Max(0, stretchAvailable ?? available);
        var ratioTransfer = WidthDependsOnRatio(box.Style)
            || _intrinsicInlineProbe && IntrinsicSizes.ContainsPercentage(box.Style?.Get(PropertyId.Width))
            ? AspectRatioTransferToWidth(box, containerHeight) : null;

        // css-sizing-4 §5.3: a definite minimum/maximum block size transfers
        // through the preferred aspect ratio as a constraint on the inline
        // size. A transferred minimum is capped by a definite inline preferred
        // or maximum size; a transferred maximum is floored by a definite
        // inline preferred or minimum size and by the transferred minimum.
        var widthValue = box.Style?.Get(PropertyId.Width);
        var definitePreferredWidth = ContentBoxSize(box,
            ResolveLength(box.Style, PropertyId.Width, basis, _viewport, allowAuto: true), horizontal: true);
        var definiteMinWidthValue = box.Style?.Get(PropertyId.MinWidth);
        var definiteMaxWidthValue = box.Style?.Get(PropertyId.MaxWidth);
        var definiteMinWidth = definiteMinWidthValue is CssLength or CssPercentage or CssNumber { Value: > 0 } or CssCalc
            ? ContentBoxSize(box, ResolveLength(box.Style, PropertyId.MinWidth, basis, _viewport), horizontal: true)
            : null;
        var definiteMaxWidth = definiteMaxWidthValue is CssLength or CssPercentage or CssNumber or CssCalc
            ? ContentBoxSize(box, ResolveMaxLength(box.Style, PropertyId.MaxWidth, basis, _viewport), horizontal: true)
            : null;
        if (transferredMin is { } tmin)
        {
            if (definitePreferredWidth is { } preferredMinCap)
            {
                tmin = Math.Min(tmin, preferredMinCap);
            }
            if (definiteMaxWidth is { } maxCap)
            {
                tmin = Math.Min(tmin, maxCap);
            }
            transferredMin = tmin;
        }
        if (transferredMax is { } tmax)
        {
            tmax = Math.Max(tmax, definiteMinWidth ?? 0);
            if (definitePreferredWidth is { } preferredMaxFloor)
            {
                tmax = Math.Max(tmax, preferredMaxFloor);
            }
            if (transferredMin is { } minFloor)
            {
                tmax = Math.Max(tmax, minFloor);
            }
            transferredMax = tmax;
        }

        // max-width: `none` (the initial value) is a no-op; any concrete length,
        // percentage, or intrinsic keyword clamps the tentative width down.
        // `stretch` resolves to the stretch-fit size (css-sizing-3 §4.2) and
        // behaves as `none` without a definite containing block.
        var maxValue = box.Style?.Get(PropertyId.MaxWidth);
        double? maxWidth;
        if (_intrinsicInlineProbe && box is not ImageBox && IntrinsicSizes.ContainsPercentage(maxValue))
        {
            maxWidth = maxValue is CssFunctionValue { Name: "fit-content" } ? MaxContentWidth(box, containerWidth) : null;
        }
        else if (IsStretchKeyword(maxValue))
        {
            maxWidth = basis is null ? null : stretch;
        }
        else if (TryResolveStretchFunction(maxValue, basis, _viewport, out var maxMarginBox))
        {
            maxWidth = StretchContentFromMarginBox(box, maxMarginBox, StretchMargin(box, horizontal: true), horizontal: true);
        }
        else if (ratioTransfer is { } transfer && IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue))
        {
            maxWidth = transfer;
        }
        else if (maxValue is CssKeyword { Name: "min-content" or "max-content" }
            && (naturalBlockSize.HasValue || (IntrinsicSizes.VerticalInlineAxis(box) && Table.TableLayout.IsTable(box))))
        {
            maxWidth = naturalBlockSize;
        }
        else if (basis is null && maxValue is CssCalcSize { SizingBasis: CssKeyword { Name: "min-content" or "max-content" or "fit-content" } })
        {
            // An intrinsic constraint must not make the probe definite.
            // Auto-repeat, for example, needs indefinite available space.
            maxWidth = null;
        }
        else if (TryResolveIntrinsicWidth(maxValue, box, available, containerWidth, out var maxIntrinsic, definiteHeight))
        {
            maxWidth = maxIntrinsic;
        }
        else
        {
            maxWidth = ContentBoxSize(box, ResolveMaxLength(box.Style, PropertyId.MaxWidth, basis, _viewport), horizontal: true);
        }

        var propertyMaxWidth = maxWidth;
        if (transferredMin is { } transferMinFloor && IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue))
        {
            maxWidth = Math.Max(maxWidth ?? 0, transferMinFloor);
        }
        if (transferredMax is { } transferMaxLimit)
        {
            maxWidth = maxWidth is { } existingMax ? Math.Min(existingMax, transferMaxLimit) : transferMaxLimit;
        }

        if (maxWidth is { } mx && tentative > mx)
        {
            tentative = mx;
        }

        // min-width: initial value `0` is a no-op; a concrete length/percentage
        // (or intrinsic keyword) expands the box back up when it's narrower
        // than the floor. `stretch` resolves to the stretch-fit size and
        // behaves as `0` without a definite containing block.
        var minValue = box.Style?.Get(PropertyId.MinWidth);
        double minWidth;
        if (_intrinsicInlineProbe && box is not ImageBox && IntrinsicSizes.ContainsPercentage(minValue))
        {
            minWidth = minValue is CssFunctionValue { Name: "fit-content" }
                ? MinContentWidth(box, containerWidth)
                : ContentBoxSize(box, ResolveLength(box.Style, PropertyId.MinWidth, 0, _viewport), horizontal: true) ?? 0;
        }
        else if (IsStretchKeyword(minValue))
        {
            minWidth = basis is null ? 0 : stretch;
        }
        else if (TryResolveStretchFunction(minValue, basis, _viewport, out var minMarginBox))
        {
            minWidth = StretchContentFromMarginBox(box, minMarginBox, StretchMargin(box, horizontal: true), horizontal: true);
        }
        else if (minValue is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } } minimum)
        {
            var automatic = !HasExplicitWidth(box.Style) && IntrinsicSizes.TryGetPreferredRatio(box.Style, out _)
                ? MinContentWidth(box) : 0;
            minWidth = ApplySize(box, minimum, automatic, basis, horizontal: true);
        }
        else if (minValue is CssKeyword { Name: "auto" })
        {
            // css-sizing-4 §5.2: the automatic minimum size in the
            // ratio-dependent axis is the min-content size, capped by the
            // maximum size, or zero for a scroll container in that axis.
            minWidth = ratioTransfer is not null
                && box.Style?.Get(PropertyId.OverflowX) is not CssKeyword { Name: "hidden" or "scroll" or "auto" }
                ? Math.Min(MinContentWidth(box), propertyMaxWidth ?? double.PositiveInfinity)
                : 0;
        }
        else if (ratioTransfer is { } transfer && IntrinsicSizes.IsIntrinsicSizeKeyword(minValue))
        {
            minWidth = transfer;
        }
        else if (naturalBlockSize is { } natural && minValue is CssKeyword { Name: "min-content" or "max-content" })
        {
            minWidth = natural;
        }
        else if (TryResolveIntrinsicWidth(minValue, box, available, containerWidth, out var minIntrinsic, definiteHeight))
        {
            minWidth = minIntrinsic;
        }
        else
        {
            minWidth = ContentBoxSize(box, ResolveLength(box.Style, PropertyId.MinWidth, basis, _viewport), horizontal: true) ?? 0;
        }

        if (transferredMin is { } transferredFloor)
        {
            minWidth = Math.Max(minWidth, transferredFloor);
        }

        if (tentative < minWidth)
        {
            tentative = minWidth;
        }

        box.IntrinsicTransferredMinWidth = transferredMin;
        return Math.Max(0, tentative);
    }

    /// <summary>
    /// css-sizing-3 §4-5 — resolve an intrinsic sizing keyword on the inline
    /// axis. <c>min-content</c> is the narrowest wrap (probe at zero width),
    /// <c>max-content</c> the no-wrap width (probe at a huge width),
    /// <c>fit-content</c> clamps the stretch size between the two, and
    /// <c>fit-content(&lt;length-percentage&gt;)</c> substitutes its argument
    /// for the stretch size. Probes are cached per box per pass. Returns false
    /// for every other value. (The block axis never reaches here — in a
    /// horizontal writing mode the keywords behave as <c>auto</c> there, see
    /// <see cref="ResolveHeight"/>.)
    /// </summary>
    internal bool TryResolveIntrinsicWidth(CssValue? value, Box.Box box, double available, double containerWidth, out double resolved,
        double? definiteHeight = null)
    {
        switch (value)
        {
            case CssCalcSize size when TryResolveIntrinsicWidth(size.SizingBasis, box, available, containerWidth, out var width, definiteHeight):
                resolved = ApplySize(box, size, width, IntrinsicSizes.PercentageBasis(containerWidth), horizontal: true);
                return true;
            case CssKeyword { Name: "min-content" }:
                resolved = MinContentWidth(box, containerWidth, definiteHeight);
                return true;
            case CssKeyword { Name: "max-content" }:
                resolved = MaxContentWidth(box, containerWidth, definiteHeight);
                return true;
            case CssKeyword { Name: "fit-content" }:
                resolved = box is ImageBox { Natural: NaturalDimensions.RatioOnly }
                    ? available : FitContentWidth(box, available, containerWidth, definiteHeight);
                return true;
            case CssFunctionValue { Name: "fit-content", Arguments: [var argument] }
                when ResolveLength(argument, IntrinsicSizes.PercentageBasis(containerWidth), _viewport, allowAuto: true) is { } length:
                var stretch = StretchContentFromMarginBox(box, Math.Max(0, length), StretchMargin(box, horizontal: true), horizontal: true);
                resolved = FitContentWidth(box, stretch, containerWidth, definiteHeight);
                return true;
            default:
                resolved = 0;
                return false;
        }
    }

    /// <summary>
    /// Min-content inline size (css-sizing-3 §4.2): probe at zero available
    /// width so every soft-wrap opportunity breaks; the widest unbreakable run
    /// (longest word, widest replaced box) remains. Cached per box per pass.
    /// </summary>
    internal double MinContentWidth(Box.Box box, double containerWidth = IntrinsicSizes.ProbeWidth, double? definiteHeight = null)
    {
        // css-sizing-3 §5.2.2: a range control is a compressible replaced
        // element. A cyclic percentage preferred inline size contributes zero;
        // an automatic width keeps its track width as its min-content size.
        if (Inline.InlineLayout.IsRangeInput(box.Element))
        {
            return box.Style?.Get(PropertyId.Width) is CssPercentage or CssCalc or CssCalcSize
                ? 0 : Math.Max(0, _inline.InputContentWidth(box));
        }

        if ((IntrinsicSizes.ContainedWidth(box) ?? box.TextControlWidth) is { } contained)
        {
            return contained;
        }

        if (definiteHeight is null && !box.SubtreeDirty && box.CachedMinContentWidth is { } cached && !Grid.GridLayout.DependsOnProbeContainer(box))
        {
            return cached;
        }

        double min;
        var savedProbe = _intrinsicInlineProbe;
        _intrinsicInlineProbe = true;
        try
        {
            if (IsInlineBlockForIntrinsicProbe(box))
            {
                _inline.Layout(box, 0d, measure: true, verticalLines: false, definiteHeight ?? ProbeHeight(box));
                min = IntrinsicSizes.ContentExtent(box, null, false, this);
            }
            else if (Table.TableLayout.IsTable(box))
            {
                min = Tables.ContentWidths(box).Min;
            }
            else if (box.Kind != BoxKind.AnonymousBlock && IsFlexContainer(box.Style))
            {
                min = new Starling.Layout.Flex.FlexLayout(this, _viewport).MinContentWidth(box);
            }
            else if (ColumnIntrinsicWidth(box, minimum: true) is { } columns)
            {
                min = columns;
            }
            else
            {
                LayoutItem(box, 0d, definiteHeight ?? ProbeHeight(box), subgrid: default, measure: true, gridProbeContainer: containerWidth);
                min = IntrinsicSizes.ContentExtent(box, null, false, this);
            }
        }
        finally
        {
            _intrinsicInlineProbe = savedProbe;
        }

        box.CachedMinContentWidth = min;
        return min;
    }

    /// <summary>
    /// Max-content (no-wrap) inline size (css-sizing-3 §4.1): probe at a huge
    /// width so nothing soft-wraps and read the used content extent. Cached
    /// per box per pass.
    /// </summary>
    internal double MaxContentWidth(Box.Box box, double containerWidth, double? definiteHeight = null)
    {
        if (IntrinsicSizes.ContainedWidth(box) is { } contained)
        {
            return contained;
        }

        var savedProbe = _intrinsicInlineProbe;
        _intrinsicInlineProbe = true;
        try
        {
            if (IsInlineBlockForIntrinsicProbe(box))
            {
                _inline.Layout(box, IntrinsicSizes.ProbeWidth, measure: true, verticalLines: false, definiteHeight ?? ProbeHeight(box));
                var extent = IntrinsicSizes.ContentExtent(box, null, true, this);
                box.CachedMaxContentWidth = extent;
                return extent;
            }
            if (box.Kind != BoxKind.AnonymousBlock && IsFlexContainer(box.Style))
            {
                // A flex container's max-content size is structural (Flexbox §9.9):
                // probing it at a huge width would let any flex-grow item balloon
                // to the probe width. FlexLayout owns that computation.
                var flex = new Starling.Layout.Flex.FlexLayout(this, _viewport);
                return flex.NaturalWidth(box, containerWidth);
            }
            if (Table.TableLayout.IsTable(box))
            {
                return Tables.ContentWidths(box).Max;
            }

            if (definiteHeight is null && !box.SubtreeDirty && box.CachedMaxContentWidth is { } cached && !Grid.GridLayout.DependsOnProbeContainer(box))
            {
                return cached;
            }

            if (ColumnIntrinsicWidth(box, minimum: false) is { } columns)
            {
                box.CachedMaxContentWidth = columns;
                return columns;
            }

            LayoutItem(box, IntrinsicSizes.ProbeWidth, definiteHeight ?? ProbeHeight(box), subgrid: default, measure: true, gridProbeContainer: containerWidth);
            var max = IntrinsicSizes.ContentExtent(box, null, true, this);
            box.CachedMaxContentWidth = max;
            return max;
        }
        finally
        {
            _intrinsicInlineProbe = savedProbe;
        }
    }

    /// <summary>
    /// css-sizing-3 §5: the max-content (and min-content) block size of
    /// <paramref name="box"/> at content inline size <paramref name="contentWidth"/>.
    /// Block containers, tables and inline boxes use the content height;
    /// replaced boxes and boxes with a preferred aspect ratio transfer from
    /// the inline size.
    /// </summary>
    internal double IntrinsicBlockSize(Box.Box box, double contentWidth)
    {
        if (IntrinsicSizes.TryGetPreferredRatio(box.Style, out var ratio))
        {
            return IntrinsicSizes.RatioContentHeight(box, contentWidth, ratio);
        }

        if (box is ImageBox image)
        {
            var contained = IntrinsicSizes.ContainedHeight(image);
            if (IntrinsicSizes.TryGetReplacedRatio(image, contained is not null, out var imageRatio, out _))
            {
                return IntrinsicSizes.RatioContentHeight(box, contentWidth, imageRatio);
            }

            return contained ?? image.IntrinsicHeight;
        }

        if (IntrinsicSizes.ContainedHeight(box) is { } containedHeight)
        {
            return containedHeight;
        }

        return LayoutItem(box, contentWidth, null, subgrid: default, measure: true, reuseHeight: true);
    }

    /// <summary>
    /// css-sizing-3 §5.3 fit-content: clamp the stretch size between
    /// min-content and max-content — shrink-to-fit with the caller's stretch
    /// size in place of the available space.
    /// </summary>
    internal double FitContentWidth(Box.Box box, double stretch, double containerWidth, double? definiteHeight = null)
    {
        var min = MinContentWidth(box, containerWidth, definiteHeight);
        var max = MaxContentWidth(box, containerWidth, definiteHeight);
        if (!IsFlexContainer(box.Style) && !IsGridContainer(box.Style) && !Table.TableLayout.IsTable(box)
            && IntrinsicSizes.ContainedWidth(box) is null)
        {
            foreach (var child in box.Children)
            {
                if (child is not BlockBox || child.Kind == BoxKind.AnonymousBlock || IsOutOfFlow(child.Style))
                {
                    continue;
                }
                var floor = IntrinsicInlineFloor(child, definiteHeight, vertical: false);
                if (floor > 0)
                {
                    var extent = floor + child.Border.Horizontal + child.Padding.Horizontal + child.Margin.Horizontal;
                    min = Math.Max(min, extent);
                    max = Math.Max(max, extent);
                }
            }
        }
        return Math.Min(max, Math.Max(min, stretch));
    }

    // A cyclic percentage is indefinite during an intrinsic probe.
    // A definite size on the other axis can still transfer through a ratio.
    private double IntrinsicInlineFloor(Box.Box child, double? blockSize, bool vertical)
    {
        var min = vertical ? PropertyId.MinHeight : PropertyId.MinWidth;
        var inline = vertical ? PropertyId.Height : PropertyId.Width;
        var block = vertical ? PropertyId.Width : PropertyId.Height;
        var floor = ContentBoxSize(child, ResolveLength(child.Style, min, 0, _viewport), !vertical) ?? 0;
        if (child.Style?.Get(inline) is (CssPercentage or CssKeyword { Name: "auto" })
            && IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio)
            && ContentBoxSize(child, ResolveLength(child.Style, block, blockSize, _viewport, allowAuto: true), vertical) is { } definite)
        {
            var transferred = vertical
                ? IntrinsicSizes.RatioContentHeight(child, definite, ratio)
                : IntrinsicSizes.RatioContentWidth(child, definite, ratio);
            var max = vertical ? PropertyId.MaxHeight : PropertyId.MaxWidth;
            var limit = ContentBoxSize(child, ResolveMaxLength(child.Style, max, null, _viewport), !vertical);
            floor = Math.Max(floor, Math.Min(transferred, limit ?? double.PositiveInfinity));
        }
        return floor;
    }

    /// <summary>
    /// css-sizing-4 §5 transferred inline size: when `width` is auto, `height`
    /// is definite, and the box has a preferred aspect ratio, the tentative
    /// width is height × ratio (min/max-width then clamp it as usual).
    /// </summary>
    private static double? TransferredWidth(Box.Box child, double? explicitHeight, bool cyclic = false)
    {
        if (explicitHeight is not { } h || (!cyclic && HasDefiniteWidth(child.Style)))
        {
            return null;
        }

        if (!IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio))
        {
            return null;
        }

        return IntrinsicSizes.RatioContentWidth(child, h, ratio);
    }

    // A box's own definite block size resolves percentage heights of its
    // descendants during intrinsic inline-size probes (css-sizing-4 §5).
    private double? ProbeHeight(Box.Box box)
        => ClampedHeight(box, null);

    private static bool IsInlineBlockForIntrinsicProbe(Box.Box box)
        => box is InlineBox { Element: not null }
            && box.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline-block" }
            && !InlineLayout.HasBlockLevelChild(box)
            && !IsFlexContainer(box.Style) && !IsGridContainer(box.Style) && !Table.TableLayout.IsTable(box);

    // True when width is auto or an intrinsic sizing keyword, so a definite
    // block size may transfer through the preferred aspect ratio.
    private static bool WidthDependsOnRatio(ComputedStyle? style)
        => style is not null
            && (style.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
                || IntrinsicSizes.IsIntrinsicSizeKeyword(style.Get(PropertyId.Width)));

    // Definite min-height/max-height constraints transferred through the
    // preferred aspect ratio to inline-size constraints (css-sizing-4 §5.3).
    internal (double? Min, double? Max) TransferredHeightConstraints(Box.Box box, double? containerHeight)
    {
        if (!IntrinsicSizes.TryGetPreferredRatio(box.Style, out var ratio))
        {
            return (null, null);
        }

        double? minWidth = null;
        if (ResolveMinHeight(box, containerHeight) is { } minHeight)
        {
            minWidth = IntrinsicSizes.RatioContentWidth(box, minHeight, ratio);
        }

        double? maxWidth = null;
        if (ResolveMaxHeight(box, containerHeight) is { } maxHeight)
        {
            maxWidth = IntrinsicSizes.RatioContentWidth(box, maxHeight, ratio);
        }

        return (minWidth, maxWidth);
    }

    // The content-box inline size transferred from a definite block size.
    private double? AspectRatioTransferToWidth(Box.Box box, double? containerHeight = null)
        => IntrinsicSizes.TryGetPreferredRatio(box.Style, out var ratio) && ClampedHeight(box, containerHeight) is { } height
            ? IntrinsicSizes.RatioContentWidth(box, height, ratio)
            : null;

    // CSS quirks mode resolves a percentage block size against a definite
    // ancestor block size even through auto-height containing blocks.
    internal static bool IsQuirksMode(Box.Box box)
    {
        for (var current = box; current is not null; current = current.Parent)
        {
            if (current.Element is { } element)
            {
                return element.OwnerDocument?.Mode == Starling.Dom.QuirksMode.Quirks;
            }
        }

        return false;
    }

    // Width values that a ratio transfer cannot override: a definite length,
    // percentage, stretch or calculation. Auto and the intrinsic sizing
    // keywords resolve through the preferred ratio when the block size is
    // definite (css-sizing-4 §5).
    private static bool HasDefiniteWidth(ComputedStyle? style)
    {
        if (style is null)
        {
            return false;
        }

        var value = style.Get(PropertyId.Width);
        return value is not (CssKeyword { Name: "auto" } or CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } })
            && !IntrinsicSizes.IsIntrinsicSizeKeyword(value);
    }

    /// <summary>
    /// Lay out <paramref name="box"/>'s contents in the formatting context it
    /// establishes and return the content height they consume.
    /// </summary>
    private double LayoutContents(Box.Box box, double width, double? height, bool measure, bool reuseHeight, FloatSpace? floats, double? quirkHeight = null)
    {
        box.ColumnRuleSets = null;
        if (IsFlexContainer(box.Style) || IsGridContainer(box.Style) || Table.TableLayout.IsTable(box))
        {
            // Flex, grid and table containers establish independent formatting
            // contexts: their line boxes are skipped by an enclosing clamp.
            var savedClamp = _lineClamp;
            _lineClamp = null;
            try
            {
                if (IsFlexContainer(box.Style))
                {
                    return new Starling.Layout.Flex.FlexLayout(this, _viewport).Layout(box, width, height);
                }

                if (IsGridContainer(box.Style))
                {
                    return new Starling.Layout.Grid.GridLayout(this, _viewport).Layout(box, width, height, subgrid: default);
                }

                return Tables.Layout(box, width, height, measure);
            }
            finally
            {
                _lineClamp = savedClamp;
            }
        }

        var percentageHeight = height;
        if (percentageHeight is null && quirkHeight is not null
            && (IsQuirksMode(box) || IntrinsicSizes.TryGetPreferredRatio(box.Style, out _)))
        {
            percentageHeight = quirkHeight;
        }
        return LayoutChildren(box, width, percentageHeight, measure, reuseHeight, floats);
    }

    /// <summary>
    /// The content-box <c>height</c> of <paramref name="box"/> clamped by
    /// <c>min-height</c> and <c>max-height</c>, or null when it is auto.
    /// A <c>stretch</c> or <c>stretch()</c> height fills a definite containing
    /// block and behaves as auto without one.
    /// </summary>
    internal double? ClampedHeight(Box.Box box, double? containerHeight)
    {
        var resolved = StretchContentHeight(box, box.Style?.Get(PropertyId.Height), containerHeight)
            ?? ContentBoxSize(box, ResolveHeight(box.Style, PropertyId.Height, containerHeight, _viewport, allowAuto: true), horizontal: false);
        return resolved is { } height ? ClampHeight(box, height, containerHeight) : null;
    }

    /// <summary>
    /// The used content height of an auto-height box: its transferred,
    /// size-contained (css-contain-2 §3.1) or content height clamped by
    /// <c>min-height</c> and <c>max-height</c>. A
    /// flex or grid container whose clamped height differs from its content
    /// lays its contents out again at that height, so its items stretch,
    /// shrink and align in it. A block container does so only for a height
    /// transferred through aspect-ratio, which is definite for its children's
    /// percentages; other auto heights stay indefinite.
    /// </summary>
    private double AutoHeight(Box.Box box, double width, double? containerHeight, ref double contentHeight, bool measure, bool reuseHeight)
    {
        // Flex and grid return their content extent directly. Block flow
        // records it before the preferred ratio affects the used height.
        var ratioBlockExtent = IsFlexContainer(box.Style) || IsGridContainer(box.Style) || double.IsNaN(box.IntrinsicBlockExtent)
            ? contentHeight : box.IntrinsicBlockExtent;
        var transferred = TransferredHeight(box, width, containerHeight, ratioBlockExtent);
        var contained = IntrinsicSizes.ContainedHeight(box);
        var natural = transferred ?? contained ?? contentHeight;
        // An unresolved percentage basis makes the whole height behave as
        // auto. Only a keyword basis takes the measured size as its input.
        if (transferred is null && box.Style?.Get(PropertyId.Height) is CssCalcSize { SizingBasis: CssKeyword } size)
        {
            natural = ApplySize(box, size, natural, containerHeight, horizontal: false);
        }

        var intrinsicBlock = IntrinsicSizes.TryGetPreferredRatio(box.Style, out var preferredRatio)
            ? IntrinsicSizes.RatioContentHeight(box, width, preferredRatio) : contentHeight;
        var height = ClampHeight(box, natural, containerHeight, contentHeight: intrinsicBlock);
        // A column flex container sized by containment keeps an indefinite
        // main size for its items' percentages, as an auto height does.
        var columnFromContainment = transferred is null && contained is not null
            && IsFlexContainer(box.Style) && Flex.FlexParser.ParseContainer(box.Style, 0, 0, _viewport) is { Axes.MainIsHorizontal: false };
        if (height != contentHeight && !columnFromContainment && (IsFlexContainer(box.Style) || IsGridContainer(box.Style)))
        {
            contentHeight = LayoutContents(box, width, height, measure, reuseHeight, floats: null, quirkHeight: containerHeight);
        }
        else if (transferred is not null && !IntrinsicSizes.IsProbe(width) && !IsFlexContainer(box.Style) && !IsGridContainer(box.Style))
        {
            // A height transferred from a definite width through aspect-ratio
            // is definite (css-sizing-4 §5), so the children's percentage
            // heights resolve against it (CSS 2.1 §10.5). That is the ratio
            // height before the content-based minimum: the minimum (§5.1) is
            // measured with the percentages resolved, and growing the box to
            // it does not resolve them again.
            var ratioHeight = ClampHeight(box, TransferredHeight(box, width, containerHeight, contentHeight: 0)!.Value, containerHeight, contentHeight: intrinsicBlock);
            contentHeight = LayoutChildren(box, width, ratioHeight, measure, reuseHeight);
            height = ClampHeight(box, TransferredHeight(box, width, containerHeight, ratioBlockExtent)!.Value, containerHeight, contentHeight: intrinsicBlock);
        }

        return height;
    }

    /// <summary>
    /// CSS 2.1 §10.7: clamp a content-box height by <c>max-height</c>, then
    /// <c>min-height</c>, so the minimum wins. A percentage needs a definite
    /// <paramref name="containerHeight"/>; without one the minimum is 0 and
    /// the maximum is none. <c>stretch</c> follows the same definiteness rule
    /// and resolves its stretch-fit size (css-sizing-3 §4.2).
    /// </summary>
    internal double ClampHeight(Box.Box box, double height, double? containerHeight, double? stretchAvailable = null, double? contentHeight = null)
    {
        if (box.Style is null)
        {
            return height;
        }

        if (ResolveMaxHeight(box, containerHeight, stretchAvailable, contentHeight) is { } max && height > max)
        {
            height = max;
        }

        return ResolveMinHeight(box, containerHeight, stretchAvailable, contentHeight) is { } min && height < min
            ? min
            : height;
    }

    // Content-box max-height; null means no upper bound (none or an
    // indefinite stretch keyword, css-sizing-3 §4.2).
    private double? ResolveMaxHeight(Box.Box box, double? containerHeight, double? stretchAvailable = null, double? contentHeight = null)
    {
        if (box.Style is not { } style)
        {
            return null;
        }

        var value = style.Get(PropertyId.MaxHeight);
        if (IntrinsicSizes.IsIntrinsicSizeKeyword(value))
        {
            return contentHeight;
        }

        if (IsStretchKeyword(value))
        {
            return (stretchAvailable ?? containerHeight) is { } available
                ? StretchContentFromMarginBox(box, available, StretchBlockMargins(box), horizontal: false)
                : null;
        }

        if (TryResolveStretchFunction(value, containerHeight, _viewport, out var marginBox))
        {
            return StretchContentFromMarginBox(box, marginBox, StretchMargin(box, horizontal: false), horizontal: false);
        }

        return value is CssKeyword { Name: "none" }
            ? null
            : ContentBoxSize(box, ResolveHeight(style, PropertyId.MaxHeight, containerHeight, _viewport, allowAuto: true), horizontal: false);
    }

    // Content-box min-height; null means no lower bound (auto or an indefinite
    // stretch keyword, which behaves as 0).
    private double? ResolveMinHeight(Box.Box box, double? containerHeight, double? stretchAvailable = null, double? contentHeight = null)
    {
        if (box.Style is not { } style)
        {
            return null;
        }

        var value = style.Get(PropertyId.MinHeight);
        if (IntrinsicSizes.IsIntrinsicSizeKeyword(value))
        {
            return contentHeight;
        }

        if (IsStretchKeyword(value))
        {
            return (stretchAvailable ?? containerHeight) is { } available
                ? StretchContentFromMarginBox(box, available, StretchBlockMargins(box), horizontal: false)
                : 0;
        }

        if (TryResolveStretchFunction(value, containerHeight, _viewport, out var marginBox))
        {
            return StretchContentFromMarginBox(box, marginBox, StretchMargin(box, horizontal: false), horizontal: false);
        }

        return ContentBoxSize(box, ResolveHeight(style, PropertyId.MinHeight, containerHeight, _viewport, allowAuto: true), horizontal: false);
    }

    /// <summary>
    /// css-sizing-4 §5 transferred block size: when `height` is auto and the
    /// box has a preferred aspect ratio, the used height is width / ratio,
    /// clamped by the derived axis's own min/max (§5.2.1). With min-height
    /// auto the automatic content-based minimum (§5.2.2) still lets
    /// overflowing in-flow content grow the box past the transferred size
    /// (capped by max-height); any other min-height replaces that automatic
    /// minimum. Size containment removes that content-based minimum
    /// (css-contain-2 §3.1). Returns null when the box has no preferred ratio.
    /// </summary>
    internal double? TransferredHeight(Box.Box child, double usedWidth, double? containerHeight, double contentHeight)
    {
        if (!IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio))
        {
            return null;
        }

        var transferred = IntrinsicSizes.RatioContentHeight(child, usedWidth, ratio);
        var intrinsicBlock = transferred;
        if (child.Style?.Get(PropertyId.Height) is CssCalcSize { SizingBasis: CssKeyword } size)
        {
            transferred = ApplySize(child, size, transferred, containerHeight, horizontal: false);
        }

        var maxH = ResolveMaxHeight(child, containerHeight, contentHeight: intrinsicBlock);
        var minH = ResolveMinHeight(child, containerHeight, contentHeight: intrinsicBlock);
        if (child.Style?.Get(PropertyId.MinHeight) is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } } minimum)
        {
            minH = ApplySize(child, minimum, contentHeight, containerHeight, horizontal: false);
        }

        if (maxH is { } mx && transferred > mx)
        {
            transferred = mx;
        }

        if (minH is { } mn && transferred < mn)
        {
            transferred = mn;
        }

        if (child.Style?.Get(PropertyId.MinHeight) is CssKeyword { Name: "auto" }
            && IntrinsicSizes.ContainedHeight(child) is null
            && child.Style.Get(PropertyId.OverflowY) is not CssKeyword { Name: "hidden" or "scroll" or "auto" })
        {
            var contentFloor = contentHeight;
            if (maxH is { } cap && contentFloor > cap)
            {
                contentFloor = cap;
            }

            if (transferred < contentFloor)
            {
                transferred = contentFloor;
            }
        }
        return transferred;
    }

    /// <summary>CSS Box Alignment 3 §5.1.1 treats the full in-flow contents,
    /// including contained floats, as a single alignment subject.</summary>
    internal static void AlignBlockContent(Box.Box box, double contentHeight, double usedHeight, double? containerHeight = null)
    {
        if (contentHeight == usedHeight || box.Style is not { } style)
        {
            return;
        }

        var alignment = style.Get(PropertyId.AlignContent);
        // HTML §15.5.13–15.5.15. Controls center their anonymous content
        // by default. Their flex and grid formatting contexts align themselves.
        var centers = box.Element is { LocalName: "button", Namespace: Starling.Dom.Element.HtmlNamespace }
            || (box.Element is { LocalName: "select", Namespace: Starling.Dom.Element.HtmlNamespace } select && !Starling.Dom.HtmlFormControls.IsListBox(select))
            || (box is not InlineBox && Inline.InlineLayout.IsSingleLineInput(box.Element));
        if ((!centers && alignment is CssKeyword { Name: "normal" })
            || IsFlexContainer(style) || IsGridContainer(style) || Table.TableLayout.IsTable(box)
            || style.Get(PropertyId.Display) is CssKeyword { Name: "table-cell" or "ruby" or "block ruby"
                or "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container" }
            || style.Get(PropertyId.WritingMode) is not CssKeyword { Name: "horizontal-tb" })
        {
            return;
        }

        // A block split across columns has no single alignment container.
        // Keep its contents at the start of the fragmented flow.
        if (containerHeight is { } limit && contentHeight + box.Border.Vertical + box.Padding.Vertical > limit
            && box.Parent?.Style is { } parent && !SpansColumns(box)
            && style.Get(PropertyId.BreakInside) is CssKeyword { Name: "auto" }
            && (parent.Get(PropertyId.ColumnCount) is CssNumber
                || parent.Get(PropertyId.ColumnWidth) is not CssKeyword { Name: "auto" }))
        {
            return;
        }

        var dy = BlockAlignment.Offset(alignment, contentHeight, usedHeight, centers);
        if (dy != 0)
        {
            ShiftContent(box, dy);
        }
    }

    /// <summary>Moves the in-flow content laid out in <paramref name="parent"/>
    /// down by <paramref name="dy"/>.</summary>
    internal static void ShiftContent(Box.Box parent, double dy)
    {
        foreach (var child in parent.Children)
        {
            switch (child)
            {
                case TextBox text:
                    // Fragments are rooted at the inline formatting context.
                    for (var i = 0; i < text.Fragments.Count; i++)
                    {
                        text.Fragments[i] = text.Fragments[i] with { Y = text.Fragments[i].Y + dy };
                    }
                    break;
                case { } oof when IsOutOfFlow(oof.Style):
                    oof.StaticY += dy;
                    break;
                case InlineBox span when span.Style?.Get(PropertyId.Display) is CssKeyword textDisplay
                    && (textDisplay.Name == "inline" || CssDisplay.IsInlineListItem(textDisplay.Name)):
                    // A non-atomic span's content shares this formatting
                    // context's coordinates.
                    span.Frame = span.Frame with { Y = span.Frame.Y + dy };
                    ShiftContent(span, dy);
                    break;
                default:
                    child.Frame = child.Frame with { Y = child.Frame.Y + dy };
                    break;
            }
        }
    }

    /// <summary>
    /// css-sizing-3 §5.1: with <c>box-sizing: border-box</c> a resolved
    /// <c>width</c>, <c>height</c>, <c>flex-basis</c> or min/max size
    /// describes the border box, so the content size is
    /// <paramref name="size"/> less the axis's padding and border, floored at
    /// zero. <paramref name="box"/>'s padding and border must be resolved.
    /// Pass only sizes resolved from lengths or percentages; intrinsic
    /// keywords already yield content sizes.
    /// </summary>
    internal static double? ContentBoxSize(Box.Box box, double? size, bool horizontal)
    {
        if (size is not { } value
            || box.Style?.Get(PropertyId.BoxSizing) is not CssKeyword { Name: "border-box" })
        {
            return size;
        }

        var inset = horizontal
            ? box.Padding.Horizontal + box.Border.Horizontal
            : box.Padding.Vertical + box.Border.Vertical;
        return Math.Max(0, value - inset);
    }

    internal static double ApplySize(Box.Box box, CssCalcSize calculation, double content, double? basis, bool horizontal)
    {
        var inset = box.Style?.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" }
            ? horizontal ? box.Padding.Horizontal + box.Border.Horizontal : box.Padding.Vertical + box.Border.Vertical
            : 0;
        return Math.Max(0, calculation.Apply(content + inset, basis) - inset);
    }

    // max-* properties accept the keyword `none` (the initial value) to mean
    // "no upper bound". ResolveLength maps `none` to 0, which would collapse
    // the box; intercept it here so callers can skip the clamp.
    internal static double? ResolveMaxLength(ComputedStyle? style, PropertyId property, double? percentageBasis, Size? viewport)
    {
        if (style is null)
        {
            return null;
        }

        var value = style.Get(property);
        if (value is CssKeyword k && k.Name == "none")
        {
            return null;
        }

        return ResolveLength(style, property, percentageBasis, viewport);
    }

    internal static double ResolveBorderWidth(ComputedStyle? style, PropertyId widthId, PropertyId styleId, Size? viewport = null)
    {
        if (style is null)
        {
            return 0;
        }

        var styleValue = style.Get(styleId);
        if (styleValue is CssKeyword { Name: "none" or "hidden" })
        {
            return 0;
        }

        return style.Get(widthId) is CssLength len ? ToPx(len, viewport) : 0;
    }

    /// <summary>
    /// Height-axis variant of <see cref="ResolveLength(ComputedStyle?, PropertyId, double?, Size?, bool)"/>.
    /// CSS 2.1 §10.5: if the containing block's height is not specified
    /// explicitly (the basis here is <c>null</c>), a percentage height
    /// resolves as <c>auto</c> — returned as <c>null</c> when
    /// <paramref name="allowAuto"/> is true, otherwise 0.
    /// </summary>
    internal static double? ResolveHeight(ComputedStyle? style, PropertyId property, double? containerHeight, Size? viewport, bool allowAuto = false)
    {
        if (style is null)
        {
            return null;
        }

        var value = style.Get(property);
        return value switch
        {
            CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } } minimum when property == PropertyId.MinHeight
                => Math.Max(0, minimum.Apply(0, containerHeight)),
            CssCalcSize size => ResolveLength(size, containerHeight, viewport, allowAuto),
            CssLength len => ToPx(len, viewport),
            CssPercentage when !containerHeight.HasValue => allowAuto ? null : 0,
            CssPercentage pct => containerHeight!.Value * pct.Value / 100d,
            CssNumber n => n.Value,
            // Only a cyclic minimum retains the fixed part (CSS Sizing 3 §5.2.1).
            CssCalc calc => ResolveCalcPx(calc, property == PropertyId.MinHeight ? containerHeight ?? 0 : containerHeight, viewport) is { } px
                ? Math.Max(0, px)
                : (allowAuto ? null : 0),
            CssKeyword k when k.Name == "auto" => allowAuto ? null : 0,
            CssKeyword k when k.Name == "none" => 0,
            // css-sizing-3 §5 — the intrinsic sizing keywords refer to the
            // inline axis; on the block axis in a horizontal writing mode
            // (the only mode this engine lays out) they behave as `auto`.
            CssKeyword k when k.Name is "min-content" or "max-content" or "fit-content" => allowAuto ? null : 0,
            _ => null,
        };
    }

    internal static double? ResolveLength(ComputedStyle? style, PropertyId property, double? percentageBasis, bool allowAuto = false)
        => ResolveLength(style, property, percentageBasis, viewport: null, allowAuto);

    /// <summary>
    /// Resolve a length or percentage property to pixels. A null
    /// <paramref name="percentageBasis"/> means the containing block's size is
    /// indefinite: a percentage, or a calc() containing one, then returns
    /// null so the caller applies the property's fallback.
    /// </summary>
    internal static double? ResolveLength(ComputedStyle? style, PropertyId property, double? percentageBasis, Size? viewport, bool allowAuto = false)
    {
        if (style is null)
        {
            return null;
        }

        return ResolveLength(style.Get(property), percentageBasis, viewport, allowAuto);
    }

    internal static double? ResolveLength(CssValue value, double? percentageBasis, Size? viewport, bool allowAuto)
    {
        return value switch
        {
            CssCalcSize { SizingBasis: CssKeyword { Name: "any" } } any => Math.Max(0, any.Apply(0, percentageBasis)),
            CssCalcSize size when ResolveLength(size.SizingBasis, percentageBasis, viewport, allowAuto: true) is { } basis
                => Math.Max(0, size.Apply(basis, percentageBasis)),
            CssLength len => ToPx(len, viewport),
            CssPercentage pct => percentageBasis * pct.Value / 100d,
            CssNumber n => n.Value,
            // A calc() that mixes a percentage with a length (e.g.
            // `calc(100% - 7rem)`) cannot fold at parse time, so it reaches layout
            // as a symbolic CssCalc. Resolve it here against the containing block.
            CssCalc calc => ResolveCalcPx(calc, percentageBasis, viewport),
            CssKeyword k when k.Name == "auto" => allowAuto ? null : 0,
            CssKeyword k when k.Name == "none" => 0,
            _ => null,
        };
    }

    /// <summary>
    /// Resolve a symbolic <see cref="CssCalc"/> length to pixels against a
    /// containing-block <paramref name="percentageBasis"/>. Returns null when the
    /// result can't be reduced to a length (e.g. a contained percentage with no
    /// basis), letting callers fall back to auto. The resolution context mirrors
    /// <see cref="ToPx(CssLength, Size?)"/>: font-relative units use a 16px base
    /// and viewport units use <paramref name="viewport"/> (100px when unknown).
    /// </summary>
    internal static double? ResolveCalcPx(CssCalc calc, double? percentageBasis, Size? viewport)
    {
        var vw = viewport?.Width ?? 100d;
        var vh = viewport?.Height ?? 100d;
        var ctx = CssResolutionContext.Default with
        {
            ViewportWidthPx = vw,
            ViewportHeightPx = vh,
            SmallViewportWidthPx = vw,
            SmallViewportHeightPx = vh,
            LargeViewportWidthPx = vw,
            LargeViewportHeightPx = vh,
            DynamicViewportWidthPx = vw,
            DynamicViewportHeightPx = vh,
            ContainerWidthPx = vw,
            ContainerHeightPx = vh,
            PercentageBasisPx = percentageBasis ?? double.NaN,
        };

        return CssCalcResolver.Resolve(calc, ctx) switch
        {
            CssLength len => ToPx(len, viewport),
            CssPercentage pct when percentageBasis is { } basis => basis * pct.Value / 100d,
            _ => null,
        };
    }

    internal static double ToPx(CssLength length) => ToPx(length, viewport: null);

    internal static double ToPx(CssLength length, Size? viewport) => length.Unit switch
    {
        CssLengthUnit.Px => length.Value,
        CssLengthUnit.Pt => length.Value * 4d / 3d,
        CssLengthUnit.Pc => length.Value * 16d,
        CssLengthUnit.In => length.Value * 96d,
        CssLengthUnit.Cm => length.Value * 96d / 2.54d,
        CssLengthUnit.Mm => length.Value * 96d / 25.4d,
        CssLengthUnit.Q => length.Value * 96d / 101.6d,
        CssLengthUnit.Em => length.Value * 16d,
        CssLengthUnit.Rem => length.Value * 16d,
        CssLengthUnit.Vh => length.Value * (viewport?.Height ?? 100d) / 100d,
        CssLengthUnit.Vw => length.Value * (viewport?.Width ?? 100d) / 100d,
        _ => length.Value,
    };
}
