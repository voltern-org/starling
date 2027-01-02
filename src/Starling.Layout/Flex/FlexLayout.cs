using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Flex;

/// <summary>
/// Flex layout (CSS Flex Box Layout Module Level 1, simplified). Handles
/// <c>flex-direction</c>, <c>flex-wrap</c> (multi-line rows, and columns with
/// a definite height), <c>order</c>, <c>justify-content</c>,
/// <c>align-items</c>/<c>align-self</c> (including first and last baselines),
/// <c>align-content</c> (multi-line cross distribution +
/// line stretching), the <c>flex</c> shorthand + individual
/// <c>flex-grow</c>/<c>shrink</c>/<c>basis</c>,
/// <c>min-width</c>/<c>min-height</c> (and the automatic content minimum),
/// <c>max-width</c>/<c>max-height</c> clamping with violation freezing +
/// free-space redistribution (CSS Flexbox §9.7), and
/// <c>gap</c>/<c>row-gap</c>/<c>column-gap</c>.
/// </summary>
/// <remarks>
/// Coordinate convention matches <see cref="BlockLayout"/>: each child's
/// <see cref="Box.Box.Frame"/> is in the flex container's content-box
/// coordinate space (so x = 0 is the left edge of padding, not the parent's
/// content edge). The container's own frame is set by the calling block
/// layout pass.
/// </remarks>
internal sealed partial class FlexLayout
{
    private readonly BlockLayout _block;
    private readonly Size _viewport;

    public FlexLayout(BlockLayout block, Size viewport)
    {
        _block = block;
        _viewport = viewport;
    }

    /// <summary>
    /// Lay out <paramref name="container"/>'s children as flex items inside a
    /// content box of <paramref name="containerWidth"/> wide. Returns the
    /// consumed content height (cross size for row, main size for column) so
    /// the caller can size the container's box.
    /// </summary>
    /// <param name="container">The flex container box. Its own
    /// <c>Frame</c>/<c>Margin</c>/<c>Padding</c>/<c>Border</c> are not
    /// touched — the caller composes them.</param>
    /// <param name="containerWidth">Content-box width of the container.</param>
    /// <param name="explicitHeight">Explicit content-box height of the
    /// container, or null when <c>height: auto</c>. Used as the main basis
    /// for column direction and as the cross basis for row direction.</param>
    public double Layout(Box.Box container, double containerWidth, double? explicitHeight)
        => LayoutCore(container, containerWidth, explicitHeight, measureWidth: false);

    internal double OrthogonalWidth(Box.Box box, double inlineSize)
    {
        // The inline constraint still determines line breaks in a width probe.
        box.ItemLaidConstraint = null;
        return LayoutCore(box, IntrinsicSizes.ProbeWidth, inlineSize, measureWidth: true);
    }

    private double LayoutCore(Box.Box container, double containerWidth, double? explicitHeight, bool measureWidth)
    {
        container.FirstFlexLineBreak = ColumnLayout.Break.Allowed;
        container.LastFlexLineBreak = ColumnLayout.Break.Allowed;
        // Intrinsic width probes omit the block parent's height. A flex parent,
        // in contrast, supplies the post-flex size, which can be indefinite.
        if (explicitHeight is null && container.Style?.Get(PropertyId.Height) is CssPercentage or CssCalc or CssCalcSize
            && container.Parent is { } parent && !BlockLayout.IsFlexContainer(parent.Style) && !BlockLayout.IsGridContainer(parent.Style))
        {
            explicitHeight = ResolveDefiniteHeight(container, null);
        }

        // A percentage gap is cyclic under a max-content probe and resolves
        // against zero (css-sizing-3 §5.2.1).
        var props = FlexParser.ParseContainer(
            container.Style,
            widthBasis: IntrinsicSizes.PercentageBasis(containerWidth) ?? 0,
            heightBasis: explicitHeight ?? 0,
            _viewport);

        // Main / cross sizes of the container's content box.
        //
        // The main size is DEFINITE for a row container (its width is given) and
        // for a column container with an explicit height. A column container with
        // `height: auto` has an INDEFINITE main size — it sizes to its content.
        // We must not fall back to the viewport height there: that phantom main
        // size makes `justify-content` (center/end/space-*) distribute hundreds of
        // px of non-existent free space, shoving the items far below the box
        // (angular.dev's `flex-direction: column` nav buttons landing at y≈422 in
        // a 96px box). When indefinite, the main size used for free-space math is
        // the items' own used main extent, so free space is zero.
        //
        // A max-content probe (IntrinsicSizes.ProbeWidth) offers no real
        // width either: a row laid out there must sit at its max-content size,
        // or grow, justify-content and auto margins spread the probe width
        // over the items and every frame-based measurement reads it back.
        var probe = IntrinsicSizes.IsProbe(containerWidth);
        var mainIsDefinite = props.Axes.MainIsHorizontal ? !probe : explicitHeight.HasValue;
        var mainSize = props.Axes.MainIsHorizontal ? containerWidth : (explicitHeight ?? _viewport.Height);
        var crossSize = props.Axes.MainIsHorizontal ? (explicitHeight ?? double.NaN) : containerWidth;

        // A column container's `min-height` raises a definite floor under the
        // main size even when `height` is auto (CSS Sizing 3 §5). Resolve it so
        // justify-content can distribute any real slack between the content and
        // the floor, while still treating a purely content-sized column as
        // indefinite (no free space).
        double? minMainFloor = null;
        if (!props.Axes.MainIsHorizontal && container.Style is not null)
        {
            minMainFloor = BlockLayout.ContentBoxSize(
                container,
                BlockLayout.ResolveLength(container.Style, PropertyId.MinHeight, percentageBasis: null, _viewport),
                horizontal: false);
        }

        // CSS Flexbox §4: an absolutely/fixed-positioned child is NOT a flex
        // item — it takes no part in flex sizing or spacing and is placed later
        // by PositionLayout. Skipping it here keeps a hidden `position: fixed`
        // overlay (e.g. Google's slide-out menu, height: 100vh) from consuming
        // a flex line and shoving the real content off-screen.
        var children = new List<Box.Box>(container.Children.Count);
        foreach (var c in container.Children)
        {
            if (!BlockLayout.IsOutOfFlow(c.Style))
            {
                children.Add(c);
                continue;
            }
            // PositionLayout needs the content origin for shrink-to-fit sizing
            // before it can align the child's used margin box (§4.1).
            c.SetStaticPosition(0, 0);
        }
        if (children.Count == 0)
        {
            return measureWidth ? 0 : explicitHeight ?? 0;
        }

        // ---- step 1: resolve each item's flex base size + box model ----
        // MainSize / CrossSize are tracked as *content-box* sizes throughout;
        // the per-axis padding+border (MainPad / CrossPad) is added back only
        // when distributing free space and sizing frames. Keeping content-box
        // internally lets the final block pass over each item subtract its own
        // padding exactly once — without this a padded item (e.g. a button with
        // `padding: 16px 32px`) had its padding subtracted twice and collapsed
        // to a sliver, wrapping its label.
        var items = new Item[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            ResolveBoxModel(child, measureWidth ? IntrinsicSizes.ProbeWidth : containerWidth);
            var itemProps = FlexParser.ParseItem(child.Style);
            var crossLimits = ResolveCrossLimits(child, props, containerWidth, explicitHeight);
            var definiteCross = DefiniteCrossSize(child, itemProps, props, containerWidth, explicitHeight, crossLimits);
            var transfer = TransferCrossSizes(child, props, definiteCross, crossLimits);
            var basis = ResolveBasis(child, props, containerWidth, explicitHeight, mainIsDefinite, transfer, definiteCross);
            var maxMain = ResolveMaxMainSize(child, props, containerWidth, explicitHeight, definiteCross);
            items[i] = new Item
            {
                Box = child,
                Props = itemProps,
                Basis = basis,
                Minimum = ResolveMinMainSize(child, props, containerWidth, explicitHeight, maxMain, transfer, definiteCross),
                MaxMain = maxMain,
                CrossLimits = crossLimits,
                DefiniteCross = definiteCross,
                MainDefinite = MainSizeIsDefinite(child, props, explicitHeight, mainIsDefinite),
                MainPad = props.Axes.MainIsHorizontal
                    ? child.Padding.Horizontal + child.Border.Horizontal
                    : child.Padding.Vertical + child.Border.Vertical,
                CrossPad = props.Axes.MainIsHorizontal
                    ? child.Padding.Vertical + child.Border.Vertical
                    : child.Padding.Horizontal + child.Border.Horizontal,
                // CSS Flexbox §9.2: line breaking, free space and alignment
                // use the item's outer (margin-box) size.
                MainMargin = props.Axes.MainIsHorizontal ? child.Margin.Horizontal : child.Margin.Vertical,
                CrossMargin = props.Axes.MainIsHorizontal ? child.Margin.Vertical : child.Margin.Horizontal,
            };
        }

        // ---- step 2: order — lay out (and paint) items in `order`-modified
        // document order (CSS Flexbox §5.4). Stable so equal orders keep
        // document order. We reorder the array itself; nothing downstream relies
        // on the original index.
        StableOrderSort(items);

        // ---- step 3: collect items into flex lines (CSS Flexbox §9.3) ----
        // A maximum can constrain line collection without making an auto
        // height definite for percentage bases.
        double? wrapLimit = null;
        if (!props.Axes.MainIsHorizontal && props.IsWrap && !mainIsDefinite)
        {
            // Collect columns at the transferred height before measuring the
            // tallest column for the automatic minimum (Flexbox §9.2).
            wrapLimit = _block.TransferredHeight(container, containerWidth, null, contentHeight: 0)
                ?? BlockLayout.ContentBoxSize(container, BlockLayout.ResolveMaxLength(container.Style, PropertyId.MaxHeight, null, _viewport), horizontal: false);
        }
        // A second pass distributes the calculated height among the items.
        // The auto basis was indefinite when collecting lines (Flexbox §9.2).
        var calculatedAutoColumn = !props.Axes.MainIsHorizontal
            && container.Style?.Get(PropertyId.Height) is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } };
        var lines = BreakIntoLines(items, props, wrapLimit ?? mainSize, (mainIsDefinite || wrapLimit.HasValue) && !calculatedAutoColumn);
        if (lines.Count > 1 && !mainIsDefinite && !props.Axes.MainIsHorizontal)
        {
            // All columns flex and justify within the same used height (§9.3).
            var tallest = 0d;
            foreach (var (start, count) in lines)
            {
                var height = props.MainGap * (count - 1);
                for (int i = start; i < start + count; i++)
                {
                    height += items[i].MainOuter;
                }

                tallest = Math.Max(tallest, height);
            }

            mainSize = Math.Max(minMainFloor ?? 0, Math.Min(tallest, wrapLimit ?? double.PositiveInfinity));
            mainIsDefinite = true;
        }

        // ---- step 4: measure each line — main-axis distribution plus each
        // item's hypothetical cross size; the line's natural cross size is
        // its largest item cross extent.
        var lineCross = new double[lines.Count];
        var lineJustifyMain = new double[lines.Count];
        var maxUsedMain = 0d;
        for (var li = 0; li < lines.Count; li++)
        {
            var (start, count) = lines[li];
            var (cross, usedMain, justifyMain) = MeasureLine(
                items, start, count, props, mainSize, mainIsDefinite, minMainFloor,
                measureWidth ? IntrinsicSizes.ProbeWidth : containerWidth, crossSize);
            lineCross[li] = cross;
            lineJustifyMain[li] = justifyMain;
            if (usedMain > maxUsedMain)
            {
                maxUsedMain = usedMain;
            }
        }

        if (measureWidth)
        {
            if (props.Axes.MainIsHorizontal)
            {
                return maxUsedMain;
            }

            // §9.9.2: sum the natural line sizes before align-content stretches them.
            return lineCross.Sum() + (props.CrossGap * (lines.Count - 1));
        }

        // ---- step 5: align-content — size and place the lines in the
        // container's cross space (CSS Flexbox §8.4 / §9.4 step 8). The cross
        // size is definite for a column (its width) and for a row with an
        // explicit height; an indefinite cross has no free space, so lines
        // stack at their natural sizes separated by the cross gap.
        var containerCross = props.Axes.MainIsHorizontal ? crossSize : containerWidth;
        // A column's cross size at the probe width is its items' widest
        // extent, not the probe width they would stretch to.
        var crossDefinite = !double.IsNaN(containerCross) && containerCross >= 0 && (props.Axes.MainIsHorizontal || !probe);

        // §9.4 step 8 and 15: an auto-height row container's cross size is its
        // lines' extent clamped by its own min-height and max-height, and the
        // lines are then sized and aligned in that clamped space. Percentages
        // have no basis here and are ignored.
        var crossClamped = false;
        if (props.Axes.MainIsHorizontal && !crossDefinite && container.Style is not null)
        {
            var natural = props.CrossGap * (lines.Count - 1);
            for (var li = 0; li < lineCross.Length; li++)
            {
                natural += lineCross[li];
            }

            var clamped = natural;
            if (BlockLayout.ContentBoxSize(container, BlockLayout.ResolveMaxLength(container.Style, PropertyId.MaxHeight, null, _viewport), horizontal: false) is { } maxCross)
            {
                clamped = Math.Min(clamped, maxCross);
            }

            if (BlockLayout.ContentBoxSize(container, BlockLayout.ResolveLength(container.Style, PropertyId.MinHeight, null, _viewport), horizontal: false) is { } minCross)
            {
                clamped = Math.Max(clamped, minCross);
            }

            if (clamped != natural && clamped > 0)
            {
                containerCross = clamped;
                crossDefinite = true;
                crossClamped = true;
            }
        }
        double leadingCross = 0, betweenCross = props.CrossGap;
        if (crossDefinite && !props.IsWrap)
        {
            // Flexbox §§6, 9.4: only nowrap is single-line, even when all
            // items in a wrapping container fit on one line.
            lineCross[0] = containerCross;
        }
        else if (crossDefinite)
        {
            var linesTotal = props.CrossGap * (lines.Count - 1);
            for (var li = 0; li < lineCross.Length; li++)
            {
                linesTotal += lineCross[li];
            }

            var free = containerCross - linesTotal;
            if (props.ContentAlign.Value == AlignContent.Stretch && free > 0)
            {
                // §8.4 `stretch`: split the positive free space equally among
                // the lines, growing each line's cross size.
                var grow = free / lines.Count;
                for (var li = 0; li < lineCross.Length; li++)
                {
                    lineCross[li] += grow;
                }

                free = 0;
            }
            (leadingCross, betweenCross) = ResolveCrossAxisSpacing(
                props.ContentAlign.Resolve(free), free, lines.Count, props.CrossGap, props.Wrap == FlexWrap.WrapReverse);
        }

        // ---- step 6: position each line's items at the line's final cross
        // size and offset.
        var columnRows = container.ColumnRows;
        var breaksBetweenItems = !props.Axes.MainIsHorizontal && !props.Axes.MainIsReversed && props.Wrap == FlexWrap.NoWrap;
        if (columnRows is not null)
        {
            columnRows.Starts.Clear();
            columnRows.Items.Clear();
            columnRows.Boundaries.Clear();
            if (!props.Axes.MainIsHorizontal || props.Axes.CrossIsReversed || props.Wrap != FlexWrap.Wrap || betweenCross != 0)
            {
                columnRows = null;
            }
        }

        if (props.Axes.MainIsHorizontal && crossDefinite && !measureWidth)
        {
            for (var i = 0; i < items.Length; i++)
            {
                var limits = ResolveCrossLimits(items[i].Box, props, containerWidth, containerCross);
                items[i].CrossLimits = limits;
                items[i].CrossSize = items[i].ClampCross(items[i].CrossSize);
            }
        }

        var precedingBreak = ColumnLayout.Break.Allowed;
        var crossCursor = leadingCross;
        var totalCross = props.CrossGap * Math.Max(0, lines.Count - 1);
        for (var li = 0; li < lines.Count; li++)
        {
            var (start, count) = lines[li];
            PositionLine(items, start, count, props, lineCross[li], crossCursor, lineJustifyMain[li], crossSize);
            // CSS Flexbox §10 propagates the outside breaks of the first
            // and last row to their flex container.
            if (columnRows is not null || props.Axes.MainIsHorizontal && (li == 0 || li + 1 == lines.Count))
            {
                var before = precedingBreak;
                precedingBreak = ColumnLayout.Break.Allowed;
                for (var i = start; i < start + count; i++)
                {
                    var item = items[i].Box;
                    var itemBefore = BlockFragmentation.OuterBreak(item, PropertyId.BreakBefore);
                    var itemAfter = BlockFragmentation.OuterBreak(item, PropertyId.BreakAfter);
                    if (itemBefore > before)
                    {
                        before = itemBefore;
                    }

                    if (itemAfter > precedingBreak)
                    {
                        precedingBreak = itemAfter;
                    }

                    if (columnRows is not null)
                    {
                        columnRows.Items[item] = li;
                    }
                }

                columnRows?.Starts.Add(crossCursor);
                columnRows?.Boundaries.Add(before);
                if (li == 0)
                {
                    container.FirstFlexLineBreak = before;
                }

                if (li + 1 == lines.Count)
                {
                    container.LastFlexLineBreak = precedingBreak;
                }
            }

            crossCursor += lineCross[li] + betweenCross;
            totalCross += lineCross[li];
        }

        // PositionLine measures from cross-start. Mirror once when that
        // edge is physically at the right or bottom of the container.
        if (props.Axes.CrossIsReversed)
        {
            var extent = crossDefinite ? containerCross : totalCross;
            foreach (var item in items)
            {
                var f = item.Box.Frame;
                item.Box.Frame = props.Axes.MainIsHorizontal
                    ? f with { Y = extent - f.Y - f.Height }
                    : f with { X = extent - f.X - f.Width };
            }
        }

        if (breaksBetweenItems)
        {
            precedingBreak = ColumnLayout.Break.Allowed;
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i].Box;
                var before = BlockFragmentation.OuterBreak(item, PropertyId.BreakBefore);
                var boundary = before > precedingBreak ? before : precedingBreak;
                precedingBreak = BlockFragmentation.OuterBreak(item, PropertyId.BreakAfter);
                if (i == 0)
                {
                    container.FirstFlexLineBreak = boundary;
                }

                if (container.ColumnRows is { } itemRows)
                {
                    itemRows.Starts.Add(item.Frame.Y);
                    itemRows.Boundaries.Add(boundary);
                    itemRows.Items[item] = i;
                }
            }

            container.LastFlexLineBreak = precedingBreak;
        }

        // Row: consumed content height is the stacked line cross sizes,
        // raised to the explicit container cross when the lines fit inside
        // it. Column: the tallest line's main extent, raised to a
        // `min-height` floor when one is set so the box never collapses
        // below it.
        if (props.Axes.MainIsHorizontal)
        {
            return crossClamped ? containerCross : crossDefinite ? Math.Max(containerCross, totalCross) : totalCross;
        }

        return Math.Max(maxUsedMain, minMainFloor ?? 0);
    }

    /// <summary>
    /// Partition items into flex lines. A wrapping container with a definite
    /// main size (rows always; columns only with an explicit height) breaks
    /// to a new line when the next item's outer (border-box + gap) main size
    /// would overflow the container's main size; the first item on a line is
    /// always kept even if it alone overflows. A balanced container can
    /// require multiple lines even without a definite size. <c>wrap-reverse</c>
    /// breaks lines as <c>wrap</c> does; only their cross placement differs.
    /// </summary>
    private static List<(int Start, int Count)> BreakIntoLines(Item[] items, FlexContainerProps props, double mainSize, bool mainIsDefinite)
    {
        var wrapLimit = props.IsWrap && mainIsDefinite && props.BalanceLines == 0 ? mainSize : double.PositiveInfinity;
#if STARLING_BLOOD_ENGINE
        if (!TryFlexKernel(items, wrapLimit, props.MainGap, prepare: true))
#endif
        {
            // §9.2–3. Collect lines using the hypothetical outer size. A
            // deferred automatic minimum cannot enlarge the flex base.
            var used = 0d;
            for (var index = 0; index < items.Length; index++)
            {
                ref var item = ref items[index];
                item.Minimum.Value = item.Minimum.Used(item.Box is ImageBox);
                var minimum = double.IsNaN(item.Minimum.Value) ? 0 : item.Minimum.Value;
                item.MainSize = Math.Max(minimum, Math.Min(item.Basis, item.MaxMain));
                var next = used + (props.MainGap + item.MainOuter);
                item.NewLine = index > 0 && next > wrapLimit + 0.0000001;
                used = index == 0 || item.NewLine ? item.MainOuter : next;
            }
        }

        if (props.BalanceLines > 0)
        {
            var prefix = new double[items.Length + 1];
            for (var index = 0; index < items.Length; index++)
            {
                prefix[index + 1] = prefix[index] + Math.Max(0, items[index].MainOuter) + props.MainGap;
            }

            return BalancedLines.Partition(prefix, mainIsDefinite ? mainSize + props.MainGap : prefix[^1], props.BalanceLines);
        }

        var lines = new List<(int, int)>();
        if (!props.IsWrap || !mainIsDefinite)
        {
            lines.Add((0, items.Length));
            return lines;
        }

        var start = 0;
        for (var i = 1; i < items.Length; i++)
        {
            if (items[i].NewLine)
            {
                lines.Add((start, i - start));
                start = i;
            }
        }
        lines.Add((start, items.Length - start));
        return lines;
    }

    /// <summary>
    /// Measure one flex line (items[start..start+count]): distribute main
    /// free space (grow/shrink, min/max-clamped) and resolve each item's
    /// hypothetical cross size. Returns the line's natural cross size (its
    /// largest item cross extent), its used main extent, and the main size
    /// the free-space math ran against (consumed again when positioning).
    /// </summary>
    private (double LineCross, double UsedMain, double JustifyMain) MeasureLine(
        Item[] items, int start, int count, FlexContainerProps props,
        double mainSize, bool mainIsDefinite, double? minMainFloor,
        double containerWidth, double crossSize)
    {
        var end = start + count;

        // Free space: container main size vs items' outer main sizes + gaps.
        var gapTotal = props.MainGap * Math.Max(0, count - 1);
        var outerSum = 0d;
        for (var i = start; i < end; i++)
        {
            outerSum += items[i].MainOuter;
        }

        // When the main size is indefinite (a column with `height: auto`) the
        // container sizes to its content, so the main size used for free-space
        // math is the items' own extent — there is no slack to distribute and
        // grow/justify-content become no-ops. A `min-height` floor still grants
        // real slack between the content and the floor.
        var contentMain = outerSum + gapTotal;
        var justifyMain = mainIsDefinite
            ? mainSize
            : Math.Max(contentMain, minMainFloor ?? 0);

        // A pending automatic minimum is at most the base size (see
        // ResolveMinMainSize), so it only takes effect when the line shrinks;
        // measuring the item's min-content width is skipped otherwise.
        var shrinking = contentMain > justifyMain;
        for (var i = start; i < end; i++)
        {
            if (double.IsNaN(items[i].Minimum.Value))
            {
                items[i].Minimum.Value = shrinking
                    ? Math.Min(items[i].Minimum.Limit, MeasureContentMinSize(items[i].Box, props, containerWidth, items[i].DefiniteCross))
                    : 0;
            }
        }

        ResolveFlexibleLengths(items, start, end, justifyMain, gapTotal);

        // Cross size of each item, then the line's natural cross extent.
        var maxCrossOuter = 0d;
        var baselineCount = 0;
        var usedMain = gapTotal;
        for (var i = start; i < end; i++)
        {
            ref var item = ref items[i];
            usedMain += item.MainOuter;
            var crossSelf = MeasureCrossSize(item.Box, props, item.MainSize, containerWidth, crossSize, item.MainDefinite);
            item.UnclampedCrossSize = crossSelf;
            item.CrossSize = item.ClampCross(crossSelf);
            var extent = item.CrossSize + item.CrossPad;
            var outer = extent + item.CrossMargin;
            var align = (item.Props.AlignSelf ?? props.Align).Value;
            var horizontal = props.Axes.MainIsHorizontal;
            if (align is not (AlignItems.Baseline or AlignItems.LastBaseline)
                || AutoMargins(item.Box, horizontal, mainAxis: false) != (false, false))
            {
                maxCrossOuter = Math.Max(maxCrossOuter, outer);
                continue;
            }

            // §9.4: baseline participants cannot stretch, so their final layout is available now.
            LayoutItemContents(item, props);
            var isLast = align == AlignItems.LastBaseline;
            var vertical = item.Box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" };
            var parallel = vertical != horizontal;
            var opposite = parallel
                ? FlexParser.SelfStartIsCrossEnd(item.Box.Style, props.Axes) != (props.Wrap == FlexWrap.WrapReverse)
                : horizontal && props.VerticalWriting && props.Axes.CrossIsReversed != (props.Wrap == FlexWrap.WrapReverse);
            item.BaselineAtEnd = isLast ^ opposite;
            var baseline = AlignmentBaseline(item.Box, isLast, props, extent, parallel);
            var margin = item.Box.Margin;
            var fromNearEdge = (horizontal ? margin.Top : margin.Left) + baseline;
            item.BaselineOffset = props.Axes.CrossIsReversed ? outer - fromNearEdge : fromNearEdge;
            baselineCount++;
        }

        if (baselineCount > 0)
        {
            maxCrossOuter = Math.Max(maxCrossOuter, AlignBaselines(items.AsSpan(start, count), baselineCount));
        }

        return (maxCrossOuter, usedMain, justifyMain);
    }

    /// <summary>
    /// Position one measured flex line at its final cross size
    /// (<paramref name="lineCrossSize"/>, possibly grown by align-content
    /// stretch) and cross offset: per-item align-self/align-items stretching,
    /// final content layout, baseline alignment, then
    /// main + cross frame placement.
    /// </summary>
    private void PositionLine(
        Item[] items, int start, int count, FlexContainerProps props,
        double lineCrossSize, double crossOffset, double justifyMain, double crossSize)
    {
        var end = start + count;

        // align-self: auto (the initial) resolves to the container's
        // align-items; anything else overrides it per item (CSS Flexbox
        // §8.3). Stretch grows auto-cross items to the line.
        for (var i = start; i < end; i++)
        {
            // A wrapped line can grow beyond the container. Only stretch bounds
            // use the final line size. Percentages still refer to the container.
            ref var item = ref items[i];
            var horizontal = !props.Axes.MainIsHorizontal;
            var minStretch = BlockLayout.IsStretchKeyword(item.Box.Style?.Get(horizontal ? PropertyId.MinWidth : PropertyId.MinHeight));
            var maxStretch = BlockLayout.IsStretchKeyword(item.Box.Style?.Get(horizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight));
            if (minStretch || maxStretch)
            {
                var space = Math.Max(0, lineCrossSize - item.CrossPad - item.CrossMargin);
                var min = minStretch ? space : item.CrossLimits.Min;
                item.CrossLimits = (min, Math.Max(min, maxStretch ? space : item.CrossLimits.Max));
                item.CrossSize = item.ClampCross(item.UnclampedCrossSize);
            }

            // An item with an auto cross margin does not stretch (§8.1).
            var (crossAutoStart, crossAutoEnd) = AutoMargins(items[i].Box, props.Axes.MainIsHorizontal, mainAxis: false);
            if ((items[i].Props.AlignSelf ?? props.Align).Value == AlignItems.Stretch
                && !crossAutoStart && !crossAutoEnd
                && ChildCrossSizeIsAuto(items[i].Box, props))
            {
                items[i].CrossSize = items[i].ClampCross(lineCrossSize - items[i].CrossPad - items[i].CrossMargin);
            }
        }

        for (var i = start; i < end; i++)
        {
            if (items[i].BaselineOffset is null)
            {
                LayoutItemContents(items[i], props);
            }
        }

        // Position along main + cross.
        var usedMain = props.MainGap * Math.Max(0, count - 1);
        for (var i = start; i < end; i++)
        {
            usedMain += items[i].MainOuter;
        }

        // CSS Flexbox §8.1: positive free space goes to auto main-axis
        // margins first, which leaves justify-content nothing to distribute.
        var autoMainCount = 0;
        for (var i = start; i < end; i++)
        {
            var (autoStart, autoEnd) = AutoMargins(items[i].Box, props.Axes.MainIsHorizontal, mainAxis: true);
            autoMainCount += (autoStart ? 1 : 0) + (autoEnd ? 1 : 0);
        }

        var autoMainShare = autoMainCount > 0 ? Math.Max(0, justifyMain - usedMain) / autoMainCount : 0;
        var (leadingMain, betweenMain) = autoMainShare > 0
            ? (0, props.MainGap)
            : ResolveMainAxisSpacing(props.Justify, justifyMain - usedMain, count, props.MainGap);

        var cursor = leadingMain;
        var edges = (start == 0 ? FlexLineEdge.First : FlexLineEdge.None)
            | (end == items.Length ? FlexLineEdge.Last : FlexLineEdge.None);
        for (var i = start; i < end; i++)
        {
            var item = items[i];
            item.Box.FlexLine = edges;
            var margin = item.Box.Margin;
            var mainExtent = item.MainSize + item.MainPad;
            var crossExtent = item.CrossSize + item.CrossPad;
            var (mainAutoStart, mainAutoEnd) = AutoMargins(item.Box, props.Axes.MainIsHorizontal, mainAxis: true);
            var mainStartMargin = (props.Axes.MainIsHorizontal ? margin.Left : margin.Top) + (mainAutoStart ? autoMainShare : 0);
            var mainOuter = item.MainOuter + (mainAutoStart ? autoMainShare : 0) + (mainAutoEnd ? autoMainShare : 0);

            // Place the margin box, then step in by the physical start
            // margin. For *-reverse the main-start edge is on the far end;
            // mirror the logical position while keeping paint order.
            var mainPos = (props.Axes.MainIsReversed ? justifyMain - cursor - mainOuter : cursor) + mainStartMargin;

            var crossOuter = crossExtent + item.CrossMargin;
            var align = (item.Props.AlignSelf ?? props.Align).Resolve(lineCrossSize - crossOuter);
            var (crossAutoStart, crossAutoEnd) = AutoMargins(item.Box, props.Axes.MainIsHorizontal, mainAxis: false);

            // When cross-start is the bottom or right edge,
            // the caller mirrors the line afterwards, so lay it out with that
            // side's margin and auto margin first.
            var reverseCross = props.Axes.CrossIsReversed;
            if (reverseCross)
            {
                (crossAutoStart, crossAutoEnd) = (crossAutoEnd, crossAutoStart);
            }

            var crossStartMargin = props.Axes.MainIsHorizontal
                ? (reverseCross ? margin.Bottom : margin.Top)
                : (reverseCross ? margin.Right : margin.Left);
            double crossInLine;
            if (crossAutoStart || crossAutoEnd)
            {
                var free = Math.Max(0, lineCrossSize - crossOuter);
                crossInLine = crossAutoStart && crossAutoEnd ? free / 2d : crossAutoStart ? free : 0;
            }
            else if (item.BaselineOffset is { } offset)
            {
                crossInLine = item.BaselineAtEnd ? lineCrossSize + offset : offset;
            }
            else
            {
                crossInLine = ResolveCrossOffset(align, lineCrossSize - crossOuter, props, item.Box);
            }

            var cross = crossOffset + crossInLine + crossStartMargin;

            item.Box.Frame = props.Axes.MainIsHorizontal
                ? new Rect(mainPos, cross, mainExtent, crossExtent)
                : new Rect(cross, mainPos, crossExtent, mainExtent);

            cursor += mainOuter + betweenMain;
        }
    }

    /// <summary>
    /// Stable insertion sort of <paramref name="items"/> by <c>order</c>
    /// (CSS Flexbox §5.4). Item counts in a flex container are small, so an
    /// in-place stable insertion sort is both simplest and cheapest.
    /// </summary>
    private static void StableOrderSort(Item[] items)
    {
        for (var i = 1; i < items.Length; i++)
        {
            var key = items[i];
            var j = i - 1;
            while (j >= 0 && items[j].Props.Order > key.Props.Order)
            {
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = key;
        }
    }

    /// <summary>
    /// CSS Flexbox §9.7 — resolve flexible lengths for one line. Items start
    /// at their flex base size, free space is distributed by flex factor, each
    /// item is clamped by its used min/max main size, and clamp violators are
    /// FROZEN at the clamp; the loop then redistributes the remaining free
    /// space among the unfrozen items until no item violates. A single clamp
    /// pass without redistribution under-fills the line: x.com's 600px-max
    /// primary column kept 920px of slot reserved, shoving the sidebar
    /// off-screen.
    /// </summary>
    private static void ResolveFlexibleLengths(Item[] items, int start, int end, double mainSize, double gapTotal)
    {
#if STARLING_BLOOD_ENGINE
        if (TryFlexKernel(items.AsSpan(start, end - start), mainSize, gapTotal, prepare: false))
        {
            return;
        }
#endif
        // §9.7 step 1 — grow when the hypothetical outer sizes underfill the
        // line, shrink when they overflow it. MainSize holds the hypothetical
        // (min/max-clamped base) size on entry.
        var hypoOuter = gapTotal;
        for (var i = start; i < end; i++)
        {
            hypoOuter += items[i].MainOuter;
        }

        var growing = hypoOuter < mainSize;

        // §9.7 step 2 — freeze inflexible items at their hypothetical size:
        // zero flex factor, or the clamp already moved them against the flex
        // direction (growing an item whose base exceeds its hypothetical size
        // would re-violate max immediately; same for shrink vs min).
        var unfrozen = 0;
        var initialFree = mainSize - gapTotal;
        for (var i = start; i < end; i++)
        {
            var factor = growing ? items[i].Props.Grow : items[i].Props.Shrink;
            items[i].Frozen = factor <= 0
                || (growing && items[i].Basis > items[i].MainSize)
                || (!growing && items[i].Basis < items[i].MainSize);
            initialFree -= items[i].MainPad + items[i].MainMargin + (items[i].Frozen ? items[i].MainSize : items[i].Basis);
            if (!items[i].Frozen)
            {
                unfrozen++;
            }
        }

        // §9.7 step 4 — distribute, clamp, freeze violators, repeat. Every
        // round either freezes all items (zero total violation) or at least
        // one violator, so the loop terminates in <= item count rounds.
        const double epsilon = 0.0001;
        while (unfrozen > 0)
        {
            // Remaining free space from frozen targets + unfrozen base sizes.
            var used = gapTotal;
            var totalFactor = 0d;
            var totalWeight = 0d;
            for (var i = start; i < end; i++)
            {
                used += items[i].MainPad + items[i].MainMargin + (items[i].Frozen ? items[i].MainSize : items[i].Basis);
                if (!items[i].Frozen)
                {
                    totalFactor += growing ? items[i].Props.Grow : items[i].Props.Shrink;
                    totalWeight += DistributionFactor(ref items[i], growing);
                }
            }
            var remaining = mainSize - used;
            // §9.7 step 4b uses unscaled factors and the original free space,
            // even after a clamp changes the set of unfrozen items.
            if (totalFactor < 1 && Math.Abs(initialFree * totalFactor) < Math.Abs(remaining))
            {
                remaining = initialFree * totalFactor;
            }

            var distribute = totalWeight > 0
                && ((growing && remaining > 0) || (!growing && remaining < 0));

            var totalViolation = 0d;
            for (var i = start; i < end; i++)
            {
                if (items[i].Frozen)
                {
                    continue;
                }

                var factor = DistributionFactor(ref items[i], growing);
                var target = items[i].Basis;
                if (distribute)
                {
                    target += remaining * (factor / totalWeight);
                }

                var clamped = Math.Max(items[i].Minimum.Value, Math.Min(target, items[i].MaxMain));
                if (clamped < 0)
                {
                    clamped = 0;
                }

                items[i].MainSize = clamped;
                items[i].Violation = clamped - target;
                totalViolation += items[i].Violation;
            }

            if (totalViolation > epsilon)
            {
                // Min violations dominate: freeze the min violators.
                for (var i = start; i < end; i++)
                {
                    if (!items[i].Frozen && items[i].Violation > 0)
                    {
                        items[i].Frozen = true;
                        unfrozen--;
                    }
                }
            }
            else if (totalViolation < -epsilon)
            {
                // Max violations dominate: freeze the max violators.
                for (var i = start; i < end; i++)
                {
                    if (!items[i].Frozen && items[i].Violation < 0)
                    {
                        items[i].Frozen = true;
                        unfrozen--;
                    }
                }
            }
            else
            {
                break; // zero total violation — every target is final
            }
        }
    }

#if STARLING_BLOOD_ENGINE
    private static bool TryFlexKernel(Span<Item> line, double mainSize, double gap, bool prepare)
    {
        // The preparation pass works on the whole container. The distribution
        // pass works on each line. Only copy results after a successful call,
        // so a failed operation leaves its managed inputs untouched.
        const int stride = 10;
        var length = checked(line.Length * stride);
        double[]? rented = null;
        Span<double> records = length <= 128
            ? stackalloc double[length]
            : (rented = System.Buffers.ArrayPool<double>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            for (var i = 0; i < line.Length; i++)
            {
                ref readonly var item = ref line[i];
                var row = records.Slice(i * stride, stride);
                row[0] = item.Basis;
                row[1] = prepare ? item.Minimum.Value : item.MainSize;
                row[2] = item.MainPad;
                row[3] = item.MainMargin;
                row[4] = prepare ? item.Minimum.Transfer : item.Props.Grow;
                row[5] = prepare ? (item.Box is ImageBox ? 1 : 0) : item.Props.Shrink;
                row[6] = prepare ? item.Minimum.Limit : item.Minimum.Value;
                row[7] = item.MaxMain;
            }

            var success = prepare
                ? Starling.Codecs.BloodNative.TryFlexPrepare(records, mainSize, gap)
                : Starling.Codecs.BloodNative.TryFlexLengths(records, mainSize, gap);
            if (!success)
            {
                return false;
            }

            for (var i = 0; i < line.Length; i++)
            {
                var row = records.Slice(i * stride, stride);
                if (prepare)
                {
                    line[i].Minimum.Value = row[1];
                    line[i].MainSize = row[8];
                    line[i].NewLine = row[9] != 0;
                }
                else
                {
                    line[i].MainSize = row[1];
                }
            }

            return true;
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<double>.Shared.Return(rented);
            }
        }
    }
#endif

    // §9.7 step 4c: free space grows items by flex-grow, but shrinks them by
    // flex-shrink × inner base size, so a small item gives up less.
    private static double DistributionFactor(ref readonly Item item, bool growing)
        => growing ? item.Props.Grow : item.Props.Shrink * item.Basis;

    /// <summary>
    /// The item's used maximum main size (max-width for row, max-height for
    /// column), or <see cref="double.PositiveInfinity"/> when `none`.
    /// Percentages resolve against the same basis as the minimum
    /// (<see cref="ResolveMinMainSize"/>).
    /// </summary>
    private double ResolveMaxMainSize(Box.Box child, FlexContainerProps props, double containerWidth, double? containerHeight,
        double? definiteCross)
    {
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null)
        {
            return double.PositiveInfinity;
        }

        var maxProp = props.Axes.MainIsHorizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight;
        var maxValue = child.Style.Get(maxProp);
        double max;
        if (BlockLayout.IsStretchKeyword(maxValue) || maxValue is CssFunctionValue { Name: "stretch" })
        {
            var basis = props.Axes.MainIsHorizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
            var bound = props.Axes.MainIsHorizontal
                ? BlockLayout.StretchInlineWidthBound(child, maxValue, containerWidth, basis, _viewport)
                : BlockLayout.StretchInlineHeightBound(child, maxValue, containerHeight, basis, _viewport);
            max = bound is { } stretchMax ? Math.Max(0, stretchMax) : double.PositiveInfinity;
        }
        else if (IntrinsicMainSize(child, props, maxValue, containerWidth, definiteCross) is { } intrinsic)
        {
            max = intrinsic;
        }
        else
        {
            var basisPx = props.Axes.MainIsHorizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
            var resolved = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveMaxLength(child.Style, maxProp, basisPx, _viewport), horizontal: maxProp == PropertyId.MaxWidth);
            max = resolved is { } m ? Math.Max(0, m) : double.PositiveInfinity;
        }

        // css-sizing-4 §5.3: a definite cross-axis maximum transfers through
        // the preferred aspect ratio as a maximum on the indefinite main size.
        if (props.Axes.MainIsHorizontal
            && IntrinsicSizes.TryGetPreferredRatio(child.Style, out _)
            && _block.TransferredHeightConstraints(child, containerHeight).Max is { } transferMax)
        {
            var widthBasis = IntrinsicSizes.PercentageBasis(containerWidth);
            if (BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, PropertyId.Width, widthBasis, _viewport, allowAuto: true), horizontal: true) is { } preferred)
            {
                transferMax = Math.Max(transferMax, preferred);
            }
            if (child.Style.Get(PropertyId.MinWidth) is CssLength or CssPercentage or CssNumber { Value: > 0 } or CssCalc
                && BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, PropertyId.MinWidth, widthBasis, _viewport), horizontal: true) is { } definiteMin)
            {
                transferMax = Math.Max(transferMax, definiteMin);
            }
            max = Math.Min(max, transferMax);
        }
        return max;
    }

    /// <summary>
    /// Block-axis max/min-content size of a flex item whose inline size is not
    /// yet flexed: a definite width uses that content width, a replaced item
    /// with an intrinsic or auto width contributes its natural width, and a
    /// non-replaced item resolves its intrinsic width keyword or uses the
    /// available width.
    /// </summary>
    private double CrossIntrinsicHeight(Box.Box child, double containerWidth)
    {
        var available = ContentAvailable(child, containerWidth);
        var widthValue = child.Style?.Get(PropertyId.Width);
        var widthBasis = IntrinsicSizes.PercentageBasis(containerWidth);
        double contentWidth;
        if (BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, PropertyId.Width, widthBasis, _viewport, allowAuto: true), horizontal: true) is { } definite)
        {
            contentWidth = definite;
        }
        else if (child is ImageBox image)
        {
            contentWidth = image.IntrinsicWidth;
        }
        else if (IntrinsicSizes.IsIntrinsicSizeKeyword(widthValue)
            && _block.TryResolveIntrinsicWidth(widthValue, child, available, containerWidth, out var intrinsic))
        {
            contentWidth = intrinsic;
        }
        else
        {
            contentWidth = available;
        }

        return _block.IntrinsicBlockSize(child, Math.Max(0, contentWidth));
    }

    private (double Min, double Max) ResolveCrossLimits(Box.Box child, FlexContainerProps props, double containerWidth, double? containerHeight)
    {
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null)
        {
            return (0, double.PositiveInfinity);
        }

        var horizontal = !props.Axes.MainIsHorizontal;
        var minProp = horizontal ? PropertyId.MinWidth : PropertyId.MinHeight;
        var maxProp = horizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight;
        var basis = horizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
        double? min;
        var minValue = child.Style.Get(minProp);
        if (horizontal && IntrinsicSizes.IsIntrinsicSizeKeyword(minValue)
            && _block.TryResolveIntrinsicWidth(minValue, child, ContentAvailable(child, containerWidth), containerWidth, out var intrinsicMin))
        {
            min = Math.Max(0, intrinsicMin);
        }
        else if (!horizontal && IntrinsicSizes.IsIntrinsicSizeKeyword(minValue))
        {
            min = Math.Max(0, CrossIntrinsicHeight(child, containerWidth));
        }
        else if (BlockLayout.IsStretchKeyword(minValue) || minValue is CssFunctionValue { Name: "stretch" })
        {
            min = horizontal
                ? BlockLayout.StretchInlineWidthBound(child, minValue, containerWidth, basis, _viewport)
                : BlockLayout.StretchInlineHeightBound(child, minValue, containerHeight, basis, _viewport);
        }
        else
        {
            min = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, minProp, basis, _viewport), horizontal);
        }

        double? max;
        var maxValue = child.Style.Get(maxProp);
        if (horizontal && IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue)
            && _block.TryResolveIntrinsicWidth(maxValue, child, ContentAvailable(child, containerWidth), containerWidth, out var intrinsicMax))
        {
            max = Math.Max(0, intrinsicMax);
        }
        else if (!horizontal && IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue))
        {
            max = Math.Max(0, CrossIntrinsicHeight(child, containerWidth));
        }
        else if (BlockLayout.IsStretchKeyword(maxValue) || maxValue is CssFunctionValue { Name: "stretch" })
        {
            max = horizontal
                ? BlockLayout.StretchInlineWidthBound(child, maxValue, containerWidth, basis, _viewport)
                : BlockLayout.StretchInlineHeightBound(child, maxValue, containerHeight, basis, _viewport);
        }
        else
        {
            max = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveMaxLength(child.Style, maxProp, basis, _viewport), horizontal);
        }

        min = Math.Max(0, min ?? 0);
        max = max ?? double.PositiveInfinity;
        return (min.Value, Math.Max(min.Value, max.Value));
    }

    private record struct MainMinimum(double Value, double Transfer = double.NaN, double Limit = double.PositiveInfinity)
    {
        public readonly double Used(bool replaced)
        {
            var minimum = double.IsNaN(Transfer) ? Value
                : replaced ? Math.Min(Value, Transfer) : Math.Max(Value, Transfer);
            return Math.Min(minimum, Limit);
        }
    }

    private readonly record struct FlexRatio(double Value, bool Natural)
    {
        public double Transfer(Box.Box box, double size, bool toWidth)
        {
            // A natural ratio always relates content dimensions. An authored
            // ratio relates dimensions of the box selected by box-sizing.
            if (Natural)
            {
                return toWidth ? size * Value : size / Value;
            }

            return toWidth ? IntrinsicSizes.RatioContentWidth(box, size, Value)
                : IntrinsicSizes.RatioContentHeight(box, size, Value);
        }
    }

    private static FlexRatio? PreferredRatio(Box.Box child)
    {
        var authored = IntrinsicSizes.TryGetAspectRatio(child.Style, out var ratio, out var auto);
        if ((!authored || auto) && child is ImageBox
            { Natural: not NaturalDimensions.None, IntrinsicWidth: > 0, IntrinsicHeight: > 0 } image)
        {
            return new FlexRatio(image.IntrinsicWidth / image.IntrinsicHeight, true);
        }

        return authored ? new FlexRatio(ratio, false) : null;
    }

    private readonly record struct MainTransfer(double? Preferred, double Min, double Max);

    private MainTransfer? TransferCrossSizes(Box.Box child, FlexContainerProps props,
        double? cross, (double Min, double Max) limits)
    {
        if (PreferredRatio(child) is not { } ratio)
        {
            return null;
        }

        var horizontal = props.Axes.MainIsHorizontal;
        return new MainTransfer(
            cross is { } size ? ratio.Transfer(child, size, horizontal) : null,
            limits.Min > 0 ? ratio.Transfer(child, limits.Min, horizontal) : 0,
            double.IsFinite(limits.Max) ? ratio.Transfer(child, limits.Max, horizontal) : double.PositiveInfinity);
    }

    private struct Item
    {
        public Box.Box Box;
        public FlexItemProps Props;
        public double Basis;
        public double MainSize;
        /// <summary>Used minimum main size: explicit min-width/height, else the
        /// automatic content-based minimum. The item never shrinks below this.
        /// NaN until MeasureLine resolves a pending automatic minimum.</summary>
        public MainMinimum Minimum;
        public bool NewLine;
        /// <summary>Used maximum main size (max-width for row, max-height for
        /// column); <see cref="double.PositiveInfinity"/> when `none`. The item
        /// never grows past this.</summary>
        public double MaxMain;
        public (double Min, double Max) CrossLimits;
        public double UnclampedCrossSize;
        /// <summary>Item's definite content-box cross size, or null for an
        /// indefinite cross size.</summary>
        public double? DefiniteCross;
        /// <summary>True when the item's post-flexing main size is definite for
        /// its descendants (CSS Flexbox §9.8).</summary>
        public bool MainDefinite;
        public readonly double ClampCross(double size) => Math.Clamp(size, CrossLimits.Min, CrossLimits.Max);

        /// <summary>Scratch state for <see cref="ResolveFlexibleLengths"/>:
        /// item is fixed at its current <see cref="MainSize"/> and takes no
        /// further part in free-space distribution.</summary>
        public bool Frozen;
        /// <summary>Scratch state for <see cref="ResolveFlexibleLengths"/>:
        /// clamped target minus unclamped target from the latest round
        /// (positive = min violation, negative = max violation).</summary>
        public double Violation;
        public double CrossSize;
        // Margin-box offset from the line's cross-start (first) or cross-end (last).
        public double? BaselineOffset;
        public bool BaselineAtEnd;
        /// <summary>Main-axis padding + border (both edges), in px.</summary>
        public double MainPad;
        /// <summary>Cross-axis padding + border (both edges), in px.</summary>
        public double CrossPad;
        /// <summary>Main-axis margins (both edges, `auto` as 0), in px.</summary>
        public double MainMargin;
        /// <summary>Cross-axis margins (both edges, `auto` as 0), in px.</summary>
        public double CrossMargin;

        /// <summary>Hypothetical or used outer main size: margin box.</summary>
        public readonly double MainOuter => MainSize + MainPad + MainMargin;
    }

    /// <summary>
    /// Resolve a child's flex-basis to pixels. <c>flex-basis: auto</c> falls
    /// back to the child's main-axis size property (width for row, height for
    /// column); when that is also <c>auto</c>, we approximate the content size
    /// at "infinite" width using a block measurement pass — the same
    /// max-content trick the inline-block sub-pass uses.
    /// </summary>
    private double ResolveBasis(Box.Box child, FlexContainerProps props, double containerWidth, double? containerHeight,
        bool mainIsDefinite, MainTransfer? transfer, double? definiteCross)
    {
        var mainProperty = props.Axes.MainIsHorizontal ? PropertyId.Width : PropertyId.Height;
        // A percentage main size against an auto-height column is cyclic and
        // behaves as auto (CSS 2.1 §10.5, Flexbox §9.8).
        var mainBasis = props.Axes.MainIsHorizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;

        // Only an auto basis consults the preferred main size. Both can
        // carry a calculation, applied from the preferred size outwards.
        var flexBasis = child.Style?.Get(PropertyId.FlexBasis);
        if (flexBasis is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } } outer)
        {
            return BlockLayout.ApplySize(child, outer, ResolveMain(child.Style!.Get(mainProperty)), mainBasis, props.Axes.MainIsHorizontal);
        }

        return ResolveMain(flexBasis is null or CssKeyword { Name: "auto" } ? child.Style?.Get(mainProperty) : flexBasis);

        double ResolveMain(CssValue? value)
        {
            var horizontal = props.Axes.MainIsHorizontal;
            var percentageBasis = mainIsDefinite ? mainBasis : null;
            if (value is CssFunctionValue { Name: "stretch" })
            {
                var stretched = horizontal
                    ? BlockLayout.StretchInlineWidthBound(child, value, containerWidth, percentageBasis, _viewport)
                    : BlockLayout.StretchInlineHeightBound(child, value, containerHeight, percentageBasis, _viewport);
                if (stretched is { } size)
                {
                    return size;
                }
            }

            if (value is not null && BlockLayout.ResolveLength(value, percentageBasis, _viewport, allowAuto: true) is { } definite)
            {
                // Flexbox §9.2 leaves a negative inner base intact until the
                // hypothetical size and the flexed target are clamped.
                definite = Math.Max(0, definite);
                if (child.Style?.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" })
                {
                    definite -= horizontal ? child.Padding.Horizontal + child.Border.Horizontal
                        : child.Padding.Vertical + child.Border.Vertical;
                }

                return definite;
            }

            if (value is CssKeyword { Name: "min-content" or "max-content" or "fit-content" } keyword && IsVerticalBlock(child))
            {
                child.ItemLaidConstraint = null;
                if (horizontal)
                {
                    // The flex basis is a block size. Lay out the item's
                    // vertical lines in its definite or fit-content inline size.
                    var limits = ResolveCrossLimits(child, props, containerWidth, containerHeight);
                    var height = DefiniteCrossSize(child, FlexParser.ParseItem(child.Style), props, containerWidth, containerHeight, limits)
                        ?? Math.Clamp(VerticalInlineSize("fit-content", containerHeight), limits.Min, limits.Max);
                    return _block.LayoutVerticalItem(child, height, null, containerWidth, measure: true);
                }

                return VerticalInlineSize(keyword.Name, percentageBasis);
            }

            if (horizontal && ResolveIntrinsicWidth(value, child, containerWidth, definiteCross) is { } intrinsic)
            {
                return intrinsic;
            }

            // CSS Flexbox §9.2 part E: a column item with an automatic main
            // size and an aspect ratio derives its flex base size (height)
            // from its inline size, using the max-content inline size when the
            // cross size is indefinite.
            if (!horizontal
                && value is null or CssKeyword { Name: "auto" or "content" }
                && child.Style?.Get(PropertyId.Height) is null or CssKeyword { Name: "auto" or "min-content" or "max-content" or "fit-content" }
                && IntrinsicSizes.TryGetPreferredRatio(child.Style, out var columnRatio))
            {
                double? inlineSize = definiteCross;
                if (inlineSize is null
                    && BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, PropertyId.Width, IntrinsicSizes.PercentageBasis(containerWidth), _viewport, allowAuto: true), horizontal: true) is { } explicitWidth)
                {
                    inlineSize = explicitWidth;
                }

                if (inlineSize is null)
                {
                    var inlineAvailable = ContentAvailable(child, containerWidth);
                    var widthValue = child.Style?.Get(PropertyId.Width);
                    inlineSize = IntrinsicSizes.IsIntrinsicSizeKeyword(widthValue)
                        && _block.TryResolveIntrinsicWidth(widthValue, child, inlineAvailable, containerWidth, out var intrinsicWidth)
                            ? intrinsicWidth
                            : _block.FitContentWidth(child, inlineAvailable, containerWidth);
                    inlineSize = _block.ClampWidth(child, inlineSize.Value, inlineAvailable, containerWidth);
                }

                if (inlineSize is { } size)
                {
                    return IntrinsicSizes.RatioContentHeight(child, Math.Max(0, size), columnRatio);
                }
            }

            double content;
            if (percentageBasis is { } available && (BlockLayout.IsStretchKeyword(value) || value is CssCalcSize { SizingBasis: CssKeyword { Name: "stretch" } }))
            {
                var edges = horizontal ? child.Margin.Horizontal + child.Border.Horizontal + child.Padding.Horizontal
                    : child.Margin.Vertical + child.Border.Vertical + child.Padding.Vertical;
                content = Math.Max(0, available - edges);
            }
            else if (transfer?.Preferred is { } preferred)
            {
                content = preferred;
            }
            else if (child is ImageBox { Natural: NaturalDimensions.Size } image)
            {
                // Ignore main-axis constraints while finding the flex base.
                content = horizontal ? image.IntrinsicWidth : image.IntrinsicHeight;
                if (transfer is { } limits)
                {
                    content = Math.Clamp(content, limits.Min, limits.Max);
                }
            }
            else
            {
                content = MeasureContentMainSize(child, props, containerWidth, definiteCross);
            }

            return value is CssCalcSize calculation ? BlockLayout.ApplySize(child, calculation, content, percentageBasis, horizontal) : content;
        }

        double VerticalInlineSize(string keyword, double? available)
        {
            var (min, max) = _block.VerticalIntrinsicInlineSizes(child, containerWidth);
            var edges = child.Margin.Vertical + child.Padding.Vertical + child.Border.Vertical;
            return keyword switch
            {
                "min-content" => min,
                "fit-content" when available is { } size => Math.Clamp(size - edges, min, max),
                _ => max,
            };
        }
    }

    /// <summary>
    /// The item's definite content-box cross size, or null: an explicit cross
    /// size, or the stretched cross size in a single-line container whose own
    /// cross size is definite (Flexbox §9.8 item 1).
    /// </summary>
    private double? DefiniteCrossSize(Box.Box child, FlexItemProps itemProps, FlexContainerProps props,
        double containerWidth, double? containerHeight, (double Min, double Max) limits)
    {
        var crossProperty = props.Axes.MainIsHorizontal ? PropertyId.Height : PropertyId.Width;
        var containerCross = props.Axes.MainIsHorizontal ? containerHeight : IntrinsicSizes.PercentageBasis(containerWidth);
        var crossValue = child.Style?.Get(crossProperty);
        var inset = props.Axes.MainIsHorizontal
            ? child.Padding.Vertical + child.Border.Vertical + child.Margin.Vertical
            : child.Padding.Horizontal + child.Border.Horizontal + child.Margin.Horizontal;
        if (crossValue is CssKeyword { Name: "stretch" } && containerCross is { } stretchAvailable)
        {
            return Math.Clamp(stretchAvailable - inset, limits.Min, limits.Max);
        }

        if (!props.Axes.MainIsHorizontal && ResolveCrossIntrinsicWidth(child, crossValue, containerWidth) is { } intrinsic)
        {
            return Math.Clamp(intrinsic, limits.Min, limits.Max);
        }

        double? stretchedCross;
        if (BlockLayout.IsStretchKeyword(crossValue) || crossValue is CssFunctionValue { Name: "stretch" })
        {
            stretchedCross = props.Axes.MainIsHorizontal
                ? BlockLayout.StretchInlineHeight(child, containerHeight, containerCross, _viewport)
                : BlockLayout.StretchInlineWidth(child, containerWidth, containerCross, _viewport);
        }
        else
        {
            stretchedCross = BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, crossProperty, containerCross, _viewport, allowAuto: true), !props.Axes.MainIsHorizontal);
        }

        if (stretchedCross is { } explicitCross)
        {
            return Math.Clamp(explicitCross, limits.Min, limits.Max);
        }

        var (autoStart, autoEnd) = AutoMargins(child, props.Axes.MainIsHorizontal, mainAxis: false);
        if (props.IsWrap || containerCross is not { } available || autoStart || autoEnd
            || (itemProps.AlignSelf ?? props.Align).Value != AlignItems.Stretch
            || crossValue is not CssKeyword { Name: "auto" or "stretch" })
        {
            return null;
        }

        return Math.Clamp(available - inset, limits.Min, limits.Max);
    }

    /// <summary>
    /// The item's used minimum main size (CSS Flexbox §4.5). An explicit
    /// <c>min-width</c>/<c>min-height</c> (length or percentage) wins; when it is
    /// <c>auto</c> the automatic minimum applies — the content-based minimum,
    /// capped by a definite main size and the maximum main size.
    /// Anonymous items (bare text runs) get no minimum.
    /// Returns NaN when that content-based minimum is left to MeasureLine.
    /// </summary>
    private MainMinimum ResolveMinMainSize(Box.Box child, FlexContainerProps props, double containerWidth,
        double? containerHeight, double maxMain, MainTransfer? transfer, double? definiteCross)
    {
        var result = ResolveMinMainSizeCore(child, props, containerWidth, containerHeight, maxMain, transfer, definiteCross);
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null
            || !props.Axes.MainIsHorizontal
            || !IntrinsicSizes.TryGetPreferredRatio(child.Style, out _)
            || _block.TransferredHeightConstraints(child, containerHeight).Min is not { } transferMin)
        {
            return result;
        }

        var widthBasis = IntrinsicSizes.PercentageBasis(containerWidth);
        if (BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, PropertyId.Width, widthBasis, _viewport, allowAuto: true), horizontal: true) is { } preferred)
        {
            transferMin = Math.Min(transferMin, preferred);
        }
        if (BlockLayout.ContentBoxSize(child, BlockLayout.ResolveMaxLength(child.Style, PropertyId.MaxWidth, widthBasis, _viewport), horizontal: true) is { } maxWidth)
        {
            transferMin = Math.Min(transferMin, maxWidth);
        }
        var used = result.Used(child is ImageBox);
        if (double.IsNaN(used) || transferMin > used)
        {
            result = new MainMinimum(
                double.IsNaN(result.Value) ? transferMin : Math.Max(result.Value, transferMin),
                result.Transfer,
                Math.Max(result.Limit, transferMin));
        }
        return result;
    }

    private MainMinimum ResolveMinMainSizeCore(Box.Box child, FlexContainerProps props, double containerWidth,
        double? containerHeight, double maxMain, MainTransfer? transfer, double? definiteCross)
    {
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null)
        {
            return new(0);
        }

        var horizontal = props.Axes.MainIsHorizontal;
        var minProp = horizontal ? PropertyId.MinWidth : PropertyId.MinHeight;
        var minimum = child.Style.Get(minProp);
        var mainBasis = horizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
        if (minimum is not (CssKeyword { Name: "auto" } or CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } }))
        {
            if (BlockLayout.IsStretchKeyword(minimum) || minimum is CssFunctionValue { Name: "stretch" })
            {
                var bound = horizontal
                    ? BlockLayout.StretchInlineWidthBound(child, minimum, containerWidth, mainBasis, _viewport)
                    : BlockLayout.StretchInlineHeightBound(child, minimum, containerHeight, mainBasis, _viewport);
                return new(bound ?? 0);
            }

            if (IntrinsicMainSize(child, props, minimum, containerWidth, definiteCross) is { } intrinsic)
            {
                return new(intrinsic);
            }

            var explicitMin = BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, minProp, mainBasis, _viewport), horizontal);
            if (explicitMin is { } m)
            {
                return new(Math.Max(0, m));
            }

            // A cyclic percentage minimum resolves against zero.
            if (mainBasis is null)
            {
                return new(0);
            }
        }

        MainMinimum ApplyMinimum(MainMinimum automatic) => minimum is CssCalcSize calculation
            ? new(BlockLayout.ApplySize(child, calculation, automatic.Used(child is ImageBox), mainBasis, horizontal))
            : automatic;

        var overflowProp = horizontal ? PropertyId.OverflowX : PropertyId.OverflowY;
        if (child.Style.Get(overflowProp) is CssKeyword { Name: not ("visible" or "clip") })
        {
            return ApplyMinimum(new(0));
        }

        // §4.5. The preferred main size caps the automatic minimum even
        // when flex-basis:content supplied a different base for flexing.
        var preferred = horizontal ? PropertyId.Width : PropertyId.Height;
        var specified = BlockLayout.ContentBoxSize(
            child, BlockLayout.ResolveLength(child.Style, preferred, mainBasis, _viewport, allowAuto: true), horizontal);
        var limit = Math.Min(maxMain, specified ?? double.PositiveInfinity);
        if (transfer is null && child is not ImageBox && minimum is not CssCalcSize
            && child.Style.Get(PropertyId.FlexBasis) is CssKeyword { Name: "auto" or "content" })
        {
            return new(double.NaN, Limit: limit);
        }

        var contained = horizontal ? IntrinsicSizes.ContainedWidth(child) : IntrinsicSizes.ContainedHeight(child);
        var content = contained ?? child switch
        {
            ImageBox when transfer?.Preferred is { } size => size,
            ImageBox { Natural: not NaturalDimensions.RatioOnly } image
                => horizontal ? image.IntrinsicWidth : image.IntrinsicHeight,
            _ => MeasureContentMinSize(child, props, containerWidth, definiteCross),
        };
        if (transfer is { } limits)
        {
            content = Math.Clamp(content, limits.Min, limits.Max);
        }

        return ApplyMinimum(new(content, transfer?.Preferred ?? double.NaN, limit));
    }

    private double? IntrinsicMainSize(Box.Box child, FlexContainerProps props, CssValue? value, double containerWidth,
        double? definiteCross)
    {
        if (value is not (CssKeyword { Name: "min-content" or "max-content" or "fit-content" }
            or CssFunctionValue { Name: "fit-content" } or CssCalcSize))
        {
            return null;
        }

        if (props.Axes.MainIsHorizontal)
        {
            return ResolveIntrinsicWidth(value, child, containerWidth, definiteCross);
        }

        // An intrinsic block size uses the natural content height at the
        // item's available inline size, independent of its flex basis.
        return value is CssKeyword ? MeasureContentMainSize(child, props, containerWidth, definiteCross) : null;
    }

    /// <summary>
    /// css-sizing-3 §4-5 inline intrinsic keywords for a flex item. A definite
    /// cross size is the containing block for percentage block sizes inside
    /// the item, so max-content and min-content widths transfer aspect ratios
    /// against that height.
    /// </summary>
    private double? ResolveIntrinsicWidth(CssValue? value, Box.Box child, double containerWidth, double? definiteCross)
    {
        var available = ContentAvailable(child, containerWidth);
        if (definiteCross is null || IsVerticalBlock(child))
        {
            return _block.TryResolveIntrinsicWidth(value, child, available, containerWidth, out var intrinsic) ? intrinsic : null;
        }

        switch (value)
        {
            case CssCalcSize size when ResolveIntrinsicWidth(size.SizingBasis, child, containerWidth, definiteCross) is { } basis:
                return BlockLayout.ApplySize(child, size, basis, IntrinsicSizes.PercentageBasis(containerWidth), horizontal: true);
            case CssKeyword { Name: "min-content" }:
                return IntrinsicMinWidth(child, definiteCross.Value);
            case CssKeyword { Name: "max-content" }:
                return NaturalWidth(child, containerWidth, definiteCross.Value);
            case CssKeyword { Name: "fit-content" }:
                {
                    var min = IntrinsicMinWidth(child, definiteCross.Value);
                    var max = NaturalWidth(child, containerWidth, definiteCross.Value);
                    return Math.Min(max, Math.Max(min, available));
                }
            default:
                return _block.TryResolveIntrinsicWidth(value, child, available, containerWidth, out var fallback) ? fallback : null;
        }
    }

    private static double ContentAvailable(Box.Box child, double containerWidth)
        => IntrinsicSizes.IsProbe(containerWidth)
            ? containerWidth
            : Math.Max(0, containerWidth - child.Margin.Horizontal - child.Border.Horizontal - child.Padding.Horizontal);

    private double? ResolveCrossIntrinsicWidth(Box.Box child, CssValue? value, double containerWidth)
        => IntrinsicSizes.IsIntrinsicSizeKeyword(value)
            && _block.TryResolveIntrinsicWidth(value, child, ContentAvailable(child, containerWidth), containerWidth, out var resolved)
                ? resolved : null;

    /// <summary>
    /// Min-content inline size at a definite content-box height, so a
    /// percentage height inside the item resolves before the intrinsic width
    /// is measured (css-sizing-3 §4.2, css-flexbox-1 §9.2 step 3).
    /// </summary>
    private double IntrinsicMinWidth(Box.Box box, double definiteCross)
    {
        if (box.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(box.Style))
        {
            return MinContentWidth(box, definiteCross);
        }

        return WidthAtHeight(box, definiteCross, maxContent: false);
    }

    /// <summary>
    /// Approximate the child's min-content main size: for row direction, lay it
    /// out at zero available width so soft-wrap opportunities all break, leaving
    /// the widest unbreakable run (or the full run under <c>white-space: nowrap</c>);
    /// for column, the natural content height at the container width.
    /// </summary>
    private double MeasureContentMinSize(Box.Box child, FlexContainerProps props, double containerWidth,
        double? definiteCross)
    {
        if (props.Axes.MainIsHorizontal)
        {
            // css-sizing-3 §5.2.2: a text input whose width or max-width is a
            // percentage is compressible, so it has no min-content width.
            if (Inline.InlineLayout.IsTextEntryInput(child.Element)
                && (child.Style?.Get(PropertyId.Width) is CssPercentage or CssCalc
                    || child.Style?.Get(PropertyId.MaxWidth) is CssPercentage or CssCalc))
            {
                return 0;
            }

            // Min-content width is width-independent and stable while the subtree
            // is unchanged, so a clean item serves it from cache instead of
            // re-laying + re-measuring every descendant. A definite cross height
            // changes the resolved percentage content, so it is not cached here.
            // (Column direction below returns a height that depends on
            // containerWidth, so it is not cached here either.)
            if (definiteCross is null && !child.SubtreeDirty && child.CachedMinContentWidth is { } cached)
            {
                return cached;
            }

            if (child.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(child.Style))
            {
                var flexMin = MinContentWidth(child, definiteCross);
                if (definiteCross is null)
                {
                    child.CachedMinContentWidth = flexMin;
                }

                return flexMin;
            }

            // A replaced item's min-content width is its natural width.
            double min;
            if (child is ImageBox image)
            {
                min = _block.ReplacedSize(image, containerWidth).Width;
            }
            else if (Table.TableLayout.IsTable(child))
            {
                min = _block.Tables.ContentWidths(child).Min;
            }
            else
            {
                _block.LayoutItem(child, 0d, definiteCross, subgrid: default, measure: true);
                min = IntrinsicSizes.ContentExtent(child, null, false, _block);
            }

            if (definiteCross is null)
            {
                child.CachedMinContentWidth = min;
            }

            return min;
        }
        if (IsVerticalBlock(child))
        {
            child.ItemLaidConstraint = null;
            return _block.VerticalIntrinsicInlineSizes(child, containerWidth).Min;
        }

        // Column: the caller consumes only the returned content height, so a
        // clean subtree may replay it (reuseHeight) instead of re-laying.
        return _block.LayoutItem(child, definiteCross ?? ColumnItemWidth(child, containerWidth), null,
            subgrid: default, measure: true, reuseHeight: true);
    }

    /// <summary>
    /// Approximate the child's max-content main size. For row direction we
    /// run a block measurement pass at very wide width and take the consumed
    /// width; for column we just run block layout at the available width and
    /// return its consumed height. This matches what
    /// <see cref="Inline.InlineLayout"/> does for inline-block shrink-to-fit.
    /// </summary>
    private double MeasureContentMainSize(Box.Box child, FlexContainerProps props, double containerWidth,
        double? definiteCross)
    {
        if (props.Axes.MainIsHorizontal)
        {
            return NaturalWidth(child, containerWidth, definiteCross);
        }
        if (IsVerticalBlock(child))
        {
            child.ItemLaidConstraint = null;
            return _block.VerticalIntrinsicInlineSizes(child, containerWidth).Max;
        }
        // Column direction: measure the child's natural height at its own
        // content width. Return-value-only consumer → replayable.
        return _block.LayoutItem(child, definiteCross ?? ColumnItemWidth(child, containerWidth), null,
            subgrid: default, measure: true, reuseHeight: true);
    }

    private static bool IsVerticalBlock(Box.Box child)
        => child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" }
            && (child.Kind == BoxKind.AnonymousBlock || child is BlockBox
                && !BlockLayout.IsFlexContainer(child.Style) && !BlockLayout.IsGridContainer(child.Style)
                && !Table.TableLayout.IsTable(child));

    private double NaturalVerticalBlockWidth(Box.Box box, double containerWidth)
    {
        var (_, maxInline) = _block.VerticalIntrinsicInlineSizes(box, containerWidth);
        return Math.Max(0, _block.LayoutVerticalItem(box, maxInline, null, containerWidth, measure: true));
    }

    // Flexbox §9.2 step 3: a column item's content height depends on the
    // width it lays out at: the container width less the item's margins,
    // borders and padding, or its own width, clamped by min/max-width.
    private double ColumnItemWidth(Box.Box child, double containerWidth)
        => child.Kind == BoxKind.AnonymousBlock || child.Style is null
            ? containerWidth
            : _block.ContentWidth(child, containerWidth);

    /// <summary>
    /// The child's natural (max-content) outer width. For a non-flex child this
    /// is the standard "lay it out at a huge width and read the consumed
    /// content extent" trick. For a child that is itself a flex container the
    /// huge-width layout would let any inner <c>flex-grow</c> descendant fill
    /// the measurement width and propagate that ~1M back as the natural size
    /// (google.com search-pill bug: a row flex with a flex-grown right cluster
    /// reported itself as ~600 wide, starving the sibling textarea slot).
    /// Per CSS Flexbox 1 §9.9 / CSS Sizing 4, the max-content of a flex
    /// container is structural: sum of items' max-content contributions plus
    /// main gaps (row), or max of items' cross-content sizes (column).
    /// Recursive so it survives arbitrary nesting.
    /// </summary>
    internal double NaturalWidth(Box.Box box, double containerWidth, double? definiteHeight = null)
    {
        if (IntrinsicSizes.ContainedWidth(box) is { } contained)
        {
            return contained;
        }

        if (box is ImageBox image)
        {
            return _block.ReplacedSize(image, containerWidth).Width;
        }

        if (Table.TableLayout.IsTable(box))
        {
            return _block.Tables.ContentWidths(box).Max;
        }

        if (IsVerticalBlock(box) && definiteHeight is null && box.Children.Count > 0
            && box.Children.TrueForAll(static child => child is BlockBox))
        {
            return NaturalVerticalBlockWidth(box, containerWidth);
        }

        if (box.Kind == BoxKind.AnonymousBlock || !BlockLayout.IsFlexContainer(box.Style))
        {
            if (definiteHeight is { } height)
            {
                return WidthAtHeight(box, height, maxContent: true);
            }

            // Max-content width is measured at a fixed huge width, so it too is
            // stable while the subtree is unchanged — cache it for clean items.
            if (!box.SubtreeDirty && box.CachedMaxContentWidth is { } cached)
            {
                return cached;
            }

            const double measureWidth = 1_000_000d;
            _block.LayoutItem(box, measureWidth, null, subgrid: default, measure: true);
            var natural = IntrinsicSizes.ContentExtent(box, null, true, _block);
            box.CachedMaxContentWidth = natural;
            return natural;
        }

        // Nested flex container — compute structurally. Measuring the items
        // rewrites their frames, so the container's last final layout no
        // longer describes its subtree and must not be replayed.
        box.ItemLaidConstraint = null;
        var resolvedHeight = ResolveDefiniteHeight(box, definiteHeight);
        var props = FlexParser.ParseContainer(
            box.Style,
            widthBasis: IntrinsicSizes.PercentageBasis(containerWidth) ?? 0,
            heightBasis: resolvedHeight ?? 0,
            _viewport);

        // Out-of-flow items don't participate in flex sizing (Flexbox §4); they
        // are placed later by PositionLayout and must not contribute to the
        // intrinsic size.
        var items = new List<Box.Box>(box.Children.Count);
        foreach (var c in box.Children)
        {
            if (!BlockLayout.IsOutOfFlow(c.Style))
            {
                items.Add(c);
            }
        }

        if (items.Count == 0)
        {
            return 0;
        }

        if (props.Axes.MainIsHorizontal)
        {
            var crossHeight = resolvedHeight;
            if (props.BalanceLines > 1)
            {
                return LayoutCore(box, IntrinsicSizes.ProbeWidth, crossHeight, measureWidth: true);
            }

            // Row flex: sum of items' outer natural widths + (n-1) * MainGap.
            double sum = 0;
            foreach (var item in items)
            {
                ResolveBoxModel(item, containerWidth);
                var itemProps = FlexParser.ParseItem(item.Style);
                var limits = ResolveCrossLimits(item, props, containerWidth, crossHeight);
                var itemCross = DefiniteCrossSize(item, itemProps, props, containerWidth, crossHeight, limits);
                sum += ItemNaturalWidth(item, props, containerWidth, itemCross, crossHeight)
                       + item.Padding.Horizontal + item.Border.Horizontal
                       + item.Margin.Horizontal;
            }
            sum += props.MainGap * (items.Count - 1);
            return sum;
        }

        // §9.9.2 uses the largest contribution as available width for each column.
        double max = 0;
        foreach (var item in items)
        {
            var basis = props.IsWrap ? IntrinsicSizes.ProbeWidth : containerWidth;
            ResolveBoxModel(item, basis);
            var outer = ItemNaturalWidth(item, props, basis, null, resolvedHeight)
                        + item.Padding.Horizontal + item.Border.Horizontal
                        + item.Margin.Horizontal;
            if (outer > max)
            {
                max = outer;
            }
        }
        if (props.IsWrap)
        {
            if (resolvedHeight.HasValue || props.BalanceLines > 1 || BlockLayout.ResolveMaxLength(box.Style, PropertyId.MaxHeight, null, _viewport).HasValue)
            {
                return LayoutCore(box, max, resolvedHeight, measureWidth: true);
            }
        }

        return max;
    }

    /// <summary>
    /// The box's definite content height, resolving a percentage height
    /// against a definite ancestor height when the caller is a measure probe
    /// (CSS 2.1 §10.5).
    /// </summary>
    private double? ResolveDefiniteHeight(Box.Box box, double? explicitHeight, int depth = 0)
    {
        if (explicitHeight is { } height)
        {
            return height;
        }

        var own = _block.ClampedHeight(box, null);
        if (own is { } ownHeight)
        {
            return ownHeight;
        }

        if (depth >= 64 || box.Style?.Get(PropertyId.Height) is not (CssPercentage or CssCalc or CssCalcSize))
        {
            return null;
        }

        if (box.Parent is not { } parent)
        {
            return null;
        }

        var parentHeight = ResolveDefiniteHeight(parent, null, depth + 1);
        return parentHeight is { } available ? _block.ClampedHeight(box, available) : null;
    }

    private double WidthAtHeight(Box.Box box, double definiteHeight, bool maxContent)
    {
        box.ItemLaidConstraint = null;
        if (box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" }
            && box.Kind != BoxKind.AnonymousBlock && !BlockLayout.IsFlexContainer(box.Style) && !BlockLayout.IsGridContainer(box.Style)
            && !Table.TableLayout.IsTable(box))
        {
            var width = _block.LayoutVerticalItem(box, definiteHeight, null, maxContent ? IntrinsicSizes.ProbeWidth : 0, measure: true);
            return Math.Max(Math.Max(0, width), AspectRatioChildWidth(box, definiteHeight));
        }

        _block.LayoutItem(box, maxContent ? IntrinsicSizes.ProbeWidth : 0, definiteHeight, subgrid: default, measure: true);
        var extent = IntrinsicSizes.ContentExtent(box, null, maxContent, _block);
        return Math.Max(extent, AspectRatioChildWidth(box, definiteHeight));
    }

    /// <summary>
    /// ContentExtent excludes auto-width block frames because a probe sizes
    /// them to the probe width. A block child whose width transfers from a
    /// definite height through aspect-ratio is not probe-sized, so add its
    /// transferred inline extent back (css-sizing-4 §5).
    /// </summary>
    private double AspectRatioChildWidth(Box.Box parent, double definiteHeight)
    {
        var max = 0d;
        foreach (var child in parent.Children)
        {
            if (BlockLayout.IsOutOfFlow(child.Style) || child is ImageBox || child is TextBox)
            {
                continue;
            }

            var widthStyle = child.Style?.Get(PropertyId.Width);
            if (widthStyle is not null and not CssKeyword { Name: "auto" or "stretch" })
            {
                continue;
            }

            if (PreferredRatio(child) is not { } ratio)
            {
                continue;
            }

            var height = BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, PropertyId.Height, definiteHeight, _viewport, allowAuto: true), horizontal: false);
            if (height is not { } h)
            {
                continue;
            }

            var contentWidth = Math.Max(0, ratio.Transfer(child, Math.Max(0, h), toWidth: true));
            var inset = child.Border.Left + child.Padding.Left + child.Padding.Right + child.Border.Right + child.Margin.Right;
            max = Math.Max(max, child.Frame.X + inset + contentWidth);
        }

        return max;
    }

    /// <summary>
    /// Min-content width of the flex container <paramref name="box"/>
    /// (Flexbox §9.9.1): the sum of its items' outer min-content contributions
    /// plus gaps for a single-line row, the largest one for a multi-line row
    /// or a column. Laying the container out at zero width instead would
    /// shrink items with a preferred width below their contribution.
    /// </summary>
    internal double MinContentWidth(Box.Box box, double? definiteHeight = null)
    {
        // Percentages are cyclic under an intrinsic size and behave as auto.
        const double basis = IntrinsicSizes.ProbeWidth;
        // Measuring the items rewrites their frames; see NaturalWidth.
        box.ItemLaidConstraint = null;
        var resolvedHeight = ResolveDefiniteHeight(box, definiteHeight);
        var props = FlexParser.ParseContainer(box.Style, widthBasis: 0, heightBasis: resolvedHeight ?? 0, _viewport);
        double sum = 0;
        double max = 0;
        var count = 0;
        foreach (var item in box.Children)
        {
            if (BlockLayout.IsOutOfFlow(item.Style))
            {
                continue;
            }

            ResolveBoxModel(item, basis);
            var itemCross = (double?)null;
            if (props.Axes.MainIsHorizontal && resolvedHeight is { } rowHeight)
            {
                var itemProps = FlexParser.ParseItem(item.Style);
                var limits = ResolveCrossLimits(item, props, basis, rowHeight);
                itemCross = DefiniteCrossSize(item, itemProps, props, basis, rowHeight, limits);
            }

            var outer = ItemMinContentWidth(item, props, itemCross, resolvedHeight)
                        + item.Padding.Horizontal + item.Border.Horizontal + item.Margin.Horizontal;
            sum += outer;
            max = Math.Max(max, outer);
            count++;
        }

        return props.Axes.MainIsHorizontal && !props.IsWrap && count > 0 ? sum + props.MainGap * (count - 1) : max;
    }

    // css-sizing-3 §5.1: a definite preferred width is the contribution;
    // otherwise the item's min-content width. min/max-width clamp it.
    private double ItemMinContentWidth(Box.Box item, FlexContainerProps props,
        double? itemCross, double? containerHeight)
    {
        if (item.Kind == BoxKind.AnonymousBlock || item.Style is null)
        {
            return itemCross is { } anonymousHeight && !IsVerticalBlock(item)
                ? IntrinsicMinWidth(item, anonymousHeight)
                : _block.MinContentWidth(item);
        }

        var widthValue = item.Style.Get(PropertyId.Width);
        var preferred = BlockLayout.ContentBoxSize(
            item, BlockLayout.ResolveLength(widthValue, null, _viewport, allowAuto: true), horizontal: true);
        double width;
        if (preferred is { } explicitWidth)
        {
            width = Math.Max(0, explicitWidth);
        }
        else if (itemCross is { } cross && widthValue is null or CssKeyword { Name: "auto" or "stretch" }
            && PreferredRatio(item) is { } rowRatio)
        {
            width = Math.Max(0, rowRatio.Transfer(item, cross, toWidth: true));
        }
        else if (!props.Axes.MainIsHorizontal && widthValue is null or CssKeyword { Name: "auto" or "stretch" }
            && PreferredRatio(item) is { } columnRatio
            && ItemDefiniteMainSizeForCross(item, containerHeight) is { } mainSize)
        {
            width = Math.Max(0, columnRatio.Transfer(item, mainSize, toWidth: true));
        }
        else if (itemCross is { } height && !IsVerticalBlock(item))
        {
            width = IntrinsicMinWidth(item, height);
        }
        else if (item.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(item.Style))
        {
            width = MinContentWidth(item);
        }
        else
        {
            width = _block.MinContentWidth(item);
        }

        if (BlockLayout.ContentBoxSize(item, BlockLayout.ResolveMaxLength(item.Style, PropertyId.MaxWidth, null, _viewport), horizontal: true) is { } maxWidth)
        {
            width = Math.Min(width, maxWidth);
        }

        if (BlockLayout.ContentBoxSize(item, BlockLayout.ResolveLength(item.Style, PropertyId.MinWidth, null, _viewport), horizontal: true) is { } minWidth)
        {
            width = Math.Max(width, minWidth);
        }

        return Math.Max(0, width);
    }

    private double? ItemDefiniteMainSizeForCross(Box.Box item, double? containerHeight)
    {
        if (item.Style is null)
        {
            return null;
        }

        var flexBasis = item.Style.Get(PropertyId.FlexBasis);
        var mainValue = flexBasis is null or CssKeyword { Name: "auto" }
            ? item.Style.Get(PropertyId.Height)
            : flexBasis;
        return BlockLayout.ContentBoxSize(
            item, BlockLayout.ResolveLength(mainValue, containerHeight, _viewport, allowAuto: true), horizontal: false);
    }

    /// <summary>
    /// A single flex item's natural (max-content) inner width: its explicit
    /// <c>width</c>, else <see cref="NaturalWidth"/> for the content size. In
    /// a row a <c>flex-basis</c> length caps it when the item cannot grow, but
    /// not below its minimum main size, and floors it when the item cannot
    /// shrink (css-flexbox-1 §9.9.1, §4.5). In a column the basis sizes the
    /// height, so it does not apply. min-width and max-width clamp the result
    /// (css-sizing-3 §5.1).
    /// </summary>
    private double ItemNaturalWidth(Box.Box item, FlexContainerProps props, double containerWidth,
        double? itemCross, double? containerHeight)
    {
        if (item.Style is null)
        {
            return NaturalWidth(item, containerWidth, itemCross);
        }

        var widthValue = item.Style.Get(PropertyId.Width);
        var explicitWidth = BlockLayout.ContentBoxSize(
            item, BlockLayout.ResolveLength(widthValue, IntrinsicSizes.PercentageBasis(containerWidth), _viewport, allowAuto: true), horizontal: true);
        double width;
        if (explicitWidth is { } definiteWidth)
        {
            width = Math.Max(0, definiteWidth);
        }
        else if (itemCross is { } cross && widthValue is null or CssKeyword { Name: "auto" or "stretch" }
            && PreferredRatio(item) is { } rowRatio)
        {
            width = Math.Max(0, rowRatio.Transfer(item, cross, toWidth: true));
        }
        else if (!props.Axes.MainIsHorizontal && widthValue is null or CssKeyword { Name: "auto" or "stretch" }
            && PreferredRatio(item) is { } columnRatio
            && ItemDefiniteMainSizeForCross(item, containerHeight) is { } mainSize)
        {
            width = Math.Max(0, columnRatio.Transfer(item, mainSize, toWidth: true));
        }
        else
        {
            width = Math.Max(0, NaturalWidth(item, containerWidth, itemCross));
        }

        var itemProps = FlexParser.ParseItem(item.Style);
        if (props.Axes.MainIsHorizontal && BlockLayout.ContentBoxSize(item,
            BlockLayout.ResolveLength(item.Style, PropertyId.FlexBasis, null, _viewport, allowAuto: true), horizontal: true) is { } basis)
        {
            basis = Math.Max(0, basis);
            if (itemProps.Grow == 0)
            {
                var limits = ResolveCrossLimits(item, props, containerWidth, containerHeight);
                var transfer = TransferCrossSizes(item, props, itemCross, limits);
                var maxMain = ResolveMaxMainSize(item, props, containerWidth, containerHeight, itemCross);
                var minMain = ResolveMinMainSize(item, props, containerWidth, containerHeight, maxMain, transfer, itemCross).Used(item is ImageBox);
                width = Math.Min(width, double.IsNaN(minMain) ? basis : Math.Max(basis, minMain));
            }

            if (itemProps.Shrink == 0)
            {
                width = Math.Max(width, basis);
            }
        }

        var percentageBasis = IntrinsicSizes.PercentageBasis(containerWidth);
        if (BlockLayout.ContentBoxSize(item, BlockLayout.ResolveMaxLength(item.Style, PropertyId.MaxWidth, percentageBasis, _viewport), horizontal: true) is { } maxWidth)
        {
            width = Math.Min(width, maxWidth);
        }

        if (BlockLayout.ContentBoxSize(item, BlockLayout.ResolveLength(item.Style, PropertyId.MinWidth, percentageBasis, _viewport), horizontal: true) is { } minWidth)
        {
            width = Math.Max(width, minWidth);
        }

        return Math.Max(0, width);
    }

    /// <summary>Measure the cross-axis natural size of an item that hasn't
    /// been told to stretch.</summary>
    private double MeasureCrossSize(Box.Box child, FlexContainerProps props, double itemMainSize, double containerWidth,
        double containerCross, bool mainDefinite)
    {
        var crossProperty = props.Axes.MainIsHorizontal ? PropertyId.Height : PropertyId.Width;
        // CSS 2.1 §10.5: a child's percentage cross size resolves to `auto` when
        // the container's cross size is indefinite. For a row container the cross
        // axis is height, and an auto-height container has an indefinite cross
        // (containerCross is NaN). Resolving `height: 100%` against the viewport
        // there would inflate the item to a near-viewport height — angular.dev's
        // search `<input>` (`height: 100%` inside an auto-height flex row) blew up
        // to ~900px, dragging the whole banner past its container. When the cross
        // basis is indefinite we treat a percentage cross size as auto and fall
        // through to the content/stretch path below.
        var crossBasis = props.Axes.MainIsHorizontal
            ? (double.IsNaN(containerCross) ? null : containerCross)
            : IntrinsicSizes.PercentageBasis(containerWidth);
        var crossValue = child.Style?.Get(crossProperty);
        double? explicitCross;
        if (!props.Axes.MainIsHorizontal && ResolveCrossIntrinsicWidth(child, crossValue, containerWidth) is { } intrinsicCross)
        {
            explicitCross = intrinsicCross;
        }
        else if (BlockLayout.IsStretchKeyword(crossValue) || crossValue is CssFunctionValue { Name: "stretch" })
        {
            explicitCross = props.Axes.MainIsHorizontal
                ? BlockLayout.StretchInlineHeight(child, double.IsNaN(containerCross) ? null : containerCross, crossBasis, _viewport)
                : BlockLayout.StretchInlineWidth(child, containerWidth, crossBasis, _viewport);
        }
        else
        {
            explicitCross = BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, crossProperty, crossBasis, _viewport, allowAuto: true), !props.Axes.MainIsHorizontal);
        }

        var intrinsicHeightNeeded = props.Axes.MainIsHorizontal
            && (IntrinsicSizes.IsIntrinsicSizeKeyword(child.Style?.Get(PropertyId.MinHeight))
                || IntrinsicSizes.IsIntrinsicSizeKeyword(child.Style?.Get(PropertyId.MaxHeight)));
        double? intrinsicHeight = intrinsicHeightNeeded ? _block.IntrinsicBlockSize(child, itemMainSize) : null;

        if (explicitCross is { } c)
        {
            return ClampIntrinsicCrossHeight(child, Math.Max(0, c), intrinsicHeight);
        }

        if (child is ImageBox && PreferredRatio(child) is { } imageRatio)
        {
            return ClampIntrinsicCrossHeight(child, imageRatio.Transfer(child, itemMainSize, !props.Axes.MainIsHorizontal), intrinsicHeight);
        }

        // Auto cross size: lay out the child at the chosen main size and let
        // its natural content height settle. For row direction the child's
        // content width is itemMainSize; the consumed block height becomes
        // the natural cross size.
        if (props.Axes.MainIsHorizontal)
        {
            // Height-only measurement: the caller takes the consumed height and
            // never reads fragments, so a clean subtree may replay its cached
            // measured height (reuseHeight) instead of re-laying every line.
            var content = _block.LayoutItem(child, itemMainSize, null, subgrid: default, measure: true, reuseHeight: true);
            // §9.4 step 7 sizes the item as an in-flow block, so a preferred
            // aspect ratio transfers the used main size (css-sizing-4 §5).
            var height = _block.TransferredHeight(child, itemMainSize, double.IsNaN(containerCross) ? null : containerCross, content) ?? content;
            return ClampIntrinsicCrossHeight(child, height, intrinsicHeight ?? content);
        }
        else if (IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio))
        {
            // In a column flex container the used main size is the item's
            // height, which transfers into an automatic inline size.
            return IntrinsicSizes.RatioContentWidth(child, itemMainSize, ratio);
        }
        else
        {
            if (child is ImageBox image)
            {
                return Math.Min(containerWidth, _block.ReplacedSize(image, containerWidth).Width);
            }

            if (IsVerticalBlock(child))
            {
                child.ItemLaidConstraint = null;
                return _block.LayoutVerticalItem(child, itemMainSize, null, containerWidth, measure: true);
            }

            if (child.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(child.Style)
                && child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" })
            {
                return OrthogonalWidth(child, itemMainSize);
            }

            // The probe is fixed, so a clean subtree measures the same again.
            // Not probing also keeps the item's final-layout reuse key, which
            // the probe would clear. A definite main height resolves percentage
            // heights inside the item, so it cannot use the height-free cache.
            const double measureWidth = 1_000_000d;
            double probed;
            if (mainDefinite)
            {
                child.ItemLaidConstraint = null;
                _block.LayoutItem(child, measureWidth, itemMainSize, subgrid: default, measure: true);
                probed = IntrinsicSizes.ContentExtent(child, null, true, _block);
            }
            else if (child.SubtreeDirty || child.CachedFlexProbeWidth is not { } cachedProbe)
            {
                _block.LayoutItem(child, measureWidth, null, subgrid: default, measure: true);
                probed = IntrinsicSizes.ContentExtent(child, null, true, _block);
                child.CachedFlexProbeWidth = probed;
            }
            else
            {
                probed = cachedProbe;
            }

            return Math.Min(containerWidth, probed);
        }
    }

    private static double ClampIntrinsicCrossHeight(Box.Box child, double height, double? contentHeight)
    {
        var style = child.Style;
        if (style is not null && IntrinsicSizes.IsIntrinsicSizeKeyword(style.Get(PropertyId.MaxHeight))
            && contentHeight is { } max && height > max)
        {
            height = max;
        }

        if (style is not null && IntrinsicSizes.IsIntrinsicSizeKeyword(style.Get(PropertyId.MinHeight))
            && contentHeight is { } min && height < min)
        {
            height = min;
        }

        return Math.Max(0, height);
    }

    /// <summary>Which physical margins of <paramref name="box"/> on the
    /// main or cross axis are <c>auto</c>: (left, right) on the horizontal
    /// axis, (top, bottom) on the vertical one.</summary>
    private static (bool Start, bool End) AutoMargins(Box.Box box, bool isRow, bool mainAxis)
    {
        if (box.Kind == BoxKind.AnonymousBlock || box.Style is not { } style)
        {
            return (false, false);
        }

        var horizontal = isRow == mainAxis;
        return (
            style.Get(horizontal ? PropertyId.MarginLeft : PropertyId.MarginTop) is CssKeyword { Name: "auto" },
            style.Get(horizontal ? PropertyId.MarginRight : PropertyId.MarginBottom) is CssKeyword { Name: "auto" });
    }

    private static bool ChildCrossSizeIsAuto(Box.Box child, FlexContainerProps props)
    {
        var crossProperty = props.Axes.MainIsHorizontal ? PropertyId.Height : PropertyId.Width;
        if (child.Style is null)
        {
            return true;
        }

        // A cyclic percentage cross size behaves as auto for sizing, but its
        // computed value is not auto, so align-self: stretch does not stretch
        // it (CSS Box Alignment 3 §5.3).
        var value = child.Style.Get(crossProperty);
        return value is CssKeyword { Name: "auto" } || BlockLayout.IsStretchKeyword(value);
    }

    private bool MainSizeIsDefinite(Box.Box child, FlexContainerProps props, double? containerHeight, bool mainIsDefinite)
    {
        if (mainIsDefinite)
        {
            return true;
        }

        if (props.Axes.MainIsHorizontal || child.Style is null)
        {
            return false;
        }

        var flexBasis = child.Style.Get(PropertyId.FlexBasis);
        var mainValue = flexBasis is null or CssKeyword { Name: "auto" }
            ? child.Style.Get(PropertyId.Height)
            : flexBasis;
        if (mainValue is null
            or CssKeyword { Name: "auto" or "content" or "min-content" or "max-content" or "fit-content" or "stretch" }
            or CssFunctionValue
            or CssCalcSize { SizingBasis: CssKeyword { Name: "auto" or "content" or "min-content" or "max-content" or "fit-content" } })
        {
            return false;
        }

        return BlockLayout.ResolveLength(mainValue, containerHeight, _viewport, allowAuto: true) is not null;
    }

    /// <summary>
    /// Re-lay the item's box at its final main+cross sizes. After main-axis
    /// distribution the child's content width is decided, so a final block
    /// pass at that width settles its descendants' frames.
    /// </summary>
    private void LayoutItemContents(Item item, FlexContainerProps props)
    {
        var child = item.Box;
        // MainSize / CrossSize are already content-box sizes (see step 1), so
        // they map straight to the block pass's content width/height — no
        // padding subtraction here (that's what double-counted before).
        var (contentWidth, contentHeight) = props.Axes.MainIsHorizontal
            ? (item.MainSize, item.CrossSize)
            : (item.CrossSize, item.MainSize);
        // CSS Flexbox §9.8: a post-flexing main size is definite when the
        // container main size or the item's flex basis is definite. A cross
        // size is definite when the item's cross size is definite, or when a
        // stretched auto cross size filled a definite or auto-sized line.
        bool heightDefinite;
        if (BlockLayout.IsGridContainer(child.Style)
            || child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" })
        {
            // Track distribution and vertical line layout need the final available size.
            heightDefinite = true;
        }
        else if (props.Axes.MainIsHorizontal)
        {
            var align = (item.Props.AlignSelf ?? props.Align).Value;
            var (autoStart, autoEnd) = AutoMargins(child, props.Axes.MainIsHorizontal, mainAxis: false);
            heightDefinite = item.DefiniteCross is not null
                || PreferredRatio(child) is not null
                || align == AlignItems.Stretch && !autoStart && !autoEnd
                && ChildCrossSizeIsAuto(child, props);
        }
        else
        {
            heightDefinite = item.MainDefinite || PreferredRatio(child) is not null;
        }

        _block.LayoutItem(child, Math.Max(0, contentWidth),
            heightDefinite ? Math.Max(0, contentHeight) : null, subgrid: default);
    }

    /// <summary>
    /// Resolve the leading offset + between-item gap for <c>justify-content</c>.
    /// The <c>gap</c> property is honoured as a minimum between items: the
    /// space-* distributions add on top.
    /// </summary>
    private static (double Leading, double Between) ResolveMainAxisSpacing(FlexAlignment<JustifyContent> justify, double free, int itemCount, double gap)
    {
        return justify.Resolve(free) switch
        {
            JustifyContent.FlexEnd => (free, gap),
            JustifyContent.Center => (free / 2d, gap),
            JustifyContent.SpaceBetween when itemCount > 1
                => (0, gap + free / (itemCount - 1)),
            JustifyContent.SpaceAround when itemCount > 0
                => (free / (itemCount * 2d), gap + free / itemCount),
            JustifyContent.SpaceEvenly when itemCount > 0
                => (free / (itemCount + 1d), gap + free / (itemCount + 1d)),
            _ => (0, gap), // flex-start (and space-* with degenerate item counts)
        };
    }

    internal static (double X, double Y) StaticPosition(Box.Box container, Box.Box child, Size viewport)
    {
        var width = container.Frame.Width - container.Border.Horizontal - container.Padding.Horizontal;
        var height = container.Frame.Height - container.Border.Vertical - container.Padding.Vertical;
        var props = FlexParser.ParseContainer(container.Style, width, height, viewport);
        var horizontal = props.Axes.MainIsHorizontal;
        var outerWidth = child.Frame.Width + child.Margin.Horizontal;
        var outerHeight = child.Frame.Height + child.Margin.Vertical;
        var free = horizontal ? width - outerWidth : height - outerHeight;
        // CSS Flexbox §4.1 aligns the static position as a sole item.
        // Distributed values have no neighbouring gaps in this calculation.
        var main = props.Justify.Value switch
        {
            JustifyContent.SpaceAround or JustifyContent.SpaceEvenly => free / 2,
            JustifyContent.SpaceBetween => 0,
            _ => ResolveMainAxisSpacing(props.Justify, free, 1, 0).Leading,
        };
        if (props.Axes.MainIsReversed)
        {
            main = free - main;
        }

        var align = FlexParser.ParseItem(child.Style).AlignSelf ?? props.Align;
        var size = horizontal ? height : width;
        var outer = horizontal ? outerHeight : outerWidth;
        var cross = ResolveCrossOffset(align.Resolve(size - outer), size - outer, props, child);
        if (props.Axes.CrossIsReversed)
        {
            cross = size - outer - cross;
        }

        return horizontal ? (main, cross) : (cross, main);
    }

    private static double ResolveCrossOffset(AlignItems align, double free, FlexContainerProps props, Box.Box child)
    {
        var reverseCross = props.Wrap == FlexWrap.WrapReverse;
        return align switch
        {
            AlignItems.FlexEnd => free,
            AlignItems.Start or AlignItems.Baseline => reverseCross ? free : 0,
            AlignItems.End or AlignItems.LastBaseline => reverseCross ? 0 : free,
            AlignItems.SelfStart => FlexParser.SelfStartIsCrossEnd(child.Style, props.Axes) ? free : 0,
            AlignItems.SelfEnd => FlexParser.SelfStartIsCrossEnd(child.Style, props.Axes) ? 0 : free,
            AlignItems.Center => free / 2d,
            AlignItems.Stretch => 0, // already resized to lineCross above
            _ => 0,
        };
    }

    /// <summary>
    /// Resolve the leading offset + between-line spacing for
    /// <c>align-content</c> (CSS Flexbox §8.4). Mirrors
    /// <see cref="ResolveMainAxisSpacing"/>: the cross gap is a minimum and
    /// the space-* distributions add on top. <c>stretch</c> consumed its free
    /// space growing the lines, so any remainder packs like flex-start.
    /// </summary>
    private static (double Leading, double Between) ResolveCrossAxisSpacing(AlignContent align, double free, int lineCount, double gap, bool reverseCross)
    {
        align = align switch
        {
            AlignContent.Start => reverseCross ? AlignContent.FlexEnd : AlignContent.FlexStart,
            AlignContent.End => reverseCross ? AlignContent.FlexStart : AlignContent.FlexEnd,
            _ => align,
        };

        return align switch
        {
            AlignContent.FlexEnd => (free, gap),
            AlignContent.Center => (free / 2d, gap),
            AlignContent.SpaceBetween when lineCount > 1
                => (0, gap + free / (lineCount - 1)),
            AlignContent.SpaceAround when lineCount > 0
                => (free / (lineCount * 2d), gap + free / lineCount),
            AlignContent.SpaceEvenly when lineCount > 0
                => (free / (lineCount + 1d), gap + free / (lineCount + 1d)),
            _ => (0, gap), // flex-start, stretch, degenerate space-*
        };
    }

    private void ResolveBoxModel(Box.Box box, double containerWidth)
    {
        // An anonymous flex item (a bare-text run wrapper) inherits the
        // container's ComputedStyle for text properties, but box-model
        // properties are not inherited — they take their initial value of 0.
        // Without this it would pick up the container's own padding/border (e.g.
        // a padded button), double-applying it and over-sizing the item.
        if (box.Kind == BoxKind.AnonymousBlock)
        {
            box.Margin = Edges.Zero;
            box.Padding = Edges.Zero;
            box.Border = Edges.Zero;
            return;
        }

        // CSS 2.1 §8.3/§8.4 — percentage margins/padding resolve against the
        // containing block's width on all four sides (vertical included).
        var basis = IntrinsicSizes.PercentageBasis(containerWidth);
        box.Margin = new Edges(
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginTop, basis, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginRight, basis, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginBottom, basis, _viewport) ?? 0,
            BlockLayout.ResolveLength(box.Style, PropertyId.MarginLeft, basis, _viewport) ?? 0);

        box.Padding = BlockLayout.ResolvePadding(box.Style, basis, _viewport);

        box.Border = _block.ResolveBoxBorder(box);
    }
}
