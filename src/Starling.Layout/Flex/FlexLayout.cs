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
internal sealed class FlexLayout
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

    private double LayoutCore(Box.Box container, double containerWidth, double? explicitHeight, bool measureWidth)
    {
        container.FirstFlexLineBreak = ColumnLayout.Break.Allowed;
        container.LastFlexLineBreak = ColumnLayout.Break.Allowed;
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
            return explicitHeight ?? 0;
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
            var basis = ResolveBasis(child, itemProps, props, containerWidth, explicitHeight, mainIsDefinite);
            var minMain = ResolveMinMainSize(child, props, containerWidth, explicitHeight, basis);
            var maxMain = ResolveMaxMainSize(child, props, containerWidth, explicitHeight);
            items[i] = new Item
            {
                Box = child,
                Props = itemProps,
                Basis = basis,
                // Hypothetical main size = flex base size clamped by the used
                // min/max main sizes (CSS Flexbox §9.7 step 1; min wins over
                // max, CSS 2.1 §10.4). Line breaking and free-space
                // distribution work from this, so an item with `min-width`
                // larger than its content doesn't get over-grown neighbours,
                // and a `max-width` item (x.com's 600px-max primary column in
                // a 920px slot) hands its slack to siblings instead of
                // overflowing the row.
                MainSize = Math.Max(double.IsNaN(minMain) ? 0 : minMain, Math.Min(basis, maxMain)),
                MinMain = minMain,
                MaxMain = maxMain,
                CrossLimits = ResolveCrossLimits(child, props, containerWidth, explicitHeight),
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
        var wrapLimit = !props.Axes.MainIsHorizontal && props.IsWrap && !mainIsDefinite
            ? BlockLayout.ContentBoxSize(container, BlockLayout.ResolveMaxLength(container.Style, PropertyId.MaxHeight, null, _viewport), horizontal: false)
            : null;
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
            if (props.ContentAlign == AlignContent.Stretch && free > 0)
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
                props.ContentAlign, free, lines.Count, props.CrossGap, props.Wrap == FlexWrap.WrapReverse);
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
                    var itemBefore = ColumnLayout.BreakValue(item, PropertyId.BreakBefore);
                    var itemAfter = ColumnLayout.BreakValue(item, PropertyId.BreakAfter);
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
                var before = ColumnLayout.BreakValue(item, PropertyId.BreakBefore);
                var boundary = before > precedingBreak ? before : precedingBreak;
                precedingBreak = ColumnLayout.BreakValue(item, PropertyId.BreakAfter);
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

        const double epsilon = 0.5;
        var i = 0;
        while (i < items.Length)
        {
            var start = i;
            var lineMain = items[i].MainOuter;
            i++;
            while (i < items.Length)
            {
                var next = props.MainGap + items[i].MainOuter;
                if (lineMain + next > mainSize + epsilon)
                {
                    break;
                }

                lineMain += next;
                i++;
            }
            lines.Add((start, i - start));
        }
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
            if (double.IsNaN(items[i].MinMain))
            {
                items[i].MinMain = shrinking
                    ? Math.Min(Math.Min(items[i].Basis, MeasureContentMinSize(items[i].Box, props, containerWidth)), items[i].MaxMain)
                    : 0;
            }
        }

        ResolveFlexibleLengths(items, start, end, justifyMain, gapTotal);

        // Cross size of each item, then the line's natural cross extent.
        var maxCrossOuter = 0d;
        var first = new BaselineGroup();
        var last = new BaselineGroup();
        for (var i = start; i < end; i++)
        {
            ref var item = ref items[i];
            var crossSelf = MeasureCrossSize(item.Box, props, item.MainSize, containerWidth, crossSize);
            item.CrossSize = item.ClampCross(crossSelf);
            var extent = item.CrossSize + item.CrossPad;
            var outer = extent + item.CrossMargin;
            var align = item.Props.AlignSelf ?? props.Align;
            var horizontal = props.Axes.MainIsHorizontal;
            if (align is not (AlignItems.Baseline or AlignItems.LastBaseline)
                || AutoMargins(item.Box, horizontal, mainAxis: false) != (false, false)
                || (item.Box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" }) == horizontal)
            {
                maxCrossOuter = Math.Max(maxCrossOuter, outer);
                continue;
            }

            // §9.4: baseline participants cannot stretch, so their final layout is available now.
            LayoutItemContents(item, props);
            var isLast = align == AlignItems.LastBaseline;
            var baseline = item.Box.TextBaseline(isLast, !horizontal) ?? (horizontal ? extent : extent / 2);
            var margin = item.Box.Margin;
            var fromNearEdge = (horizontal ? margin.Top : margin.Left) + baseline;
            var distance = props.Axes.CrossIsReversed ? outer - fromNearEdge : fromNearEdge;
            ref var group = ref (isLast ? ref last : ref first);
            group.Include(distance, outer - distance);
            item.BaselineOffset = distance;
        }

        maxCrossOuter = Math.Max(maxCrossOuter, Math.Max(first.Extent, last.Extent));
        var usedMain = gapTotal;
        for (var i = start; i < end; i++)
        {
            usedMain += items[i].MainOuter;
            if (items[i].BaselineOffset is { } distance)
            {
                var isLast = (items[i].Props.AlignSelf ?? props.Align) == AlignItems.LastBaseline;
                items[i].BaselineOffset = isLast ? -last.After - distance : first.Before - distance;
            }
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
        // §8.3). Stretch grows auto-cross items to the line. A percentage
        // cross size that resolved to `auto` (indefinite container cross, see
        // MeasureCrossSize) is auto for stretch too.
        var crossIndefinite = props.Axes.MainIsHorizontal && double.IsNaN(crossSize);
        for (var i = start; i < end; i++)
        {
            // An item with an auto cross margin does not stretch (§8.1).
            var (crossAutoStart, crossAutoEnd) = AutoMargins(items[i].Box, props.Axes.MainIsHorizontal, mainAxis: false);
            if ((items[i].Props.AlignSelf ?? props.Align) == AlignItems.Stretch
                && !crossAutoStart && !crossAutoEnd
                && ChildCrossSizeIsAuto(items[i].Box, props, crossIndefinite))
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
            : ResolveMainAxisSpacing(props.Justify, justifyMain, usedMain, count, props.MainGap);

        var cursor = leadingMain;
        for (var i = start; i < end; i++)
        {
            var item = items[i];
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

            var align = item.Props.AlignSelf ?? props.Align;
            var crossOuter = crossExtent + item.CrossMargin;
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
                crossInLine = align == AlignItems.LastBaseline ? lineCrossSize + offset : offset;
            }
            else
            {
                crossInLine = ResolveCrossOffset(align, lineCrossSize, crossOuter, props.Wrap == FlexWrap.WrapReverse);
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

                var clamped = Math.Max(items[i].MinMain, Math.Min(target, items[i].MaxMain));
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
    private double ResolveMaxMainSize(Box.Box child, FlexContainerProps props, double containerWidth, double? containerHeight)
    {
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null)
        {
            return double.PositiveInfinity;
        }

        var maxProp = props.Axes.MainIsHorizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight;
        var basisPx = props.Axes.MainIsHorizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
        var max = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveMaxLength(child.Style, maxProp, basisPx, _viewport), horizontal: maxProp == PropertyId.MaxWidth);
        return max is { } m ? Math.Max(0, m) : double.PositiveInfinity;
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
        var min = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveLength(child.Style, minProp, basis, _viewport), horizontal) ?? 0;
        var max = BlockLayout.ContentBoxSize(child, BlockLayout.ResolveMaxLength(child.Style, maxProp, basis, _viewport), horizontal) ?? double.PositiveInfinity;
        min = Math.Max(0, min);
        return (min, Math.Max(min, max));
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
        public double MinMain;
        /// <summary>Used maximum main size (max-width for row, max-height for
        /// column); <see cref="double.PositiveInfinity"/> when `none`. The item
        /// never grows past this.</summary>
        public double MaxMain;
        public (double Min, double Max) CrossLimits;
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
    private double ResolveBasis(Box.Box child, FlexItemProps itemProps, FlexContainerProps props, double containerWidth, double? containerHeight, bool mainIsDefinite)
    {
        if (BlockLayout.ContentBoxSize(child, itemProps.Basis, props.Axes.MainIsHorizontal) is { } basis)
        {
            return Math.Max(0, basis);
        }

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
            if (value is not null && BlockLayout.ContentBoxSize(child,
                BlockLayout.ResolveLength(value, percentageBasis, _viewport, allowAuto: true), horizontal) is { } definite)
            {
                return Math.Max(0, definite);
            }

            if (horizontal && _block.TryResolveIntrinsicWidth(value, child, containerWidth, containerWidth, out var intrinsic))
            {
                return intrinsic;
            }

            double content;
            if (percentageBasis is { } available && value is CssKeyword { Name: "stretch" } or CssCalcSize { SizingBasis: CssKeyword { Name: "stretch" } })
            {
                var edges = horizontal ? child.Margin.Horizontal + child.Border.Horizontal + child.Padding.Horizontal
                    : child.Margin.Vertical + child.Border.Vertical + child.Padding.Vertical;
                content = Math.Max(0, available - edges);
            }
            else if (IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio)
                && DefiniteCrossSize(child, itemProps, props, containerWidth, containerHeight) is { } cross)
            {
                content = horizontal ? IntrinsicSizes.RatioContentWidth(child, cross, ratio) : IntrinsicSizes.RatioContentHeight(child, cross, ratio);
            }
            else
            {
                content = MeasureContentMainSize(child, props, containerWidth);
            }

            return value is CssCalcSize calculation ? BlockLayout.ApplySize(child, calculation, content, percentageBasis, horizontal) : content;
        }
    }

    /// <summary>
    /// The item's definite content-box cross size, or null: an explicit cross
    /// size, or the stretched cross size in a single-line container whose own
    /// cross size is definite (Flexbox §9.8 item 1).
    /// </summary>
    private double? DefiniteCrossSize(Box.Box child, FlexItemProps itemProps, FlexContainerProps props, double containerWidth, double? containerHeight)
    {
        var crossProperty = props.Axes.MainIsHorizontal ? PropertyId.Height : PropertyId.Width;
        var containerCross = props.Axes.MainIsHorizontal ? containerHeight : IntrinsicSizes.PercentageBasis(containerWidth);
        if (BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, crossProperty, containerCross, _viewport, allowAuto: true), !props.Axes.MainIsHorizontal) is { } explicitCross)
        {
            return Math.Max(0, explicitCross);
        }

        var (autoStart, autoEnd) = AutoMargins(child, props.Axes.MainIsHorizontal, mainAxis: false);
        if (props.IsWrap || containerCross is not { } available || autoStart || autoEnd
            || (itemProps.AlignSelf ?? props.Align) != AlignItems.Stretch
            || child.Style?.Get(crossProperty) is not CssKeyword { Name: "auto" })
        {
            return null;
        }

        var inset = props.Axes.MainIsHorizontal
            ? child.Padding.Vertical + child.Border.Vertical + child.Margin.Vertical
            : child.Padding.Horizontal + child.Border.Horizontal + child.Margin.Horizontal;
        return Math.Max(0, available - inset);
    }

    /// <summary>
    /// The item's used minimum main size (CSS Flexbox §4.5). An explicit
    /// <c>min-width</c>/<c>min-height</c> (length or percentage) wins; when it is
    /// <c>auto</c> the automatic minimum applies — the content-based minimum,
    /// capped by a definite main size and the maximum main size.
    /// Anonymous items (bare text runs) get no minimum.
    /// Returns NaN when that content-based minimum is left to MeasureLine.
    /// </summary>
    private double ResolveMinMainSize(Box.Box child, FlexContainerProps props, double containerWidth, double? containerHeight, double basis)
    {
        if (child.Kind == BoxKind.AnonymousBlock || child.Style is null)
        {
            return 0;
        }

        var minProp = props.Axes.MainIsHorizontal ? PropertyId.MinWidth : PropertyId.MinHeight;
        var ratioAutoMain = IntrinsicSizes.TryGetPreferredRatio(child.Style, out _)
            && child.Style.Get(props.Axes.MainIsHorizontal ? PropertyId.Width : PropertyId.Height) is CssKeyword { Name: "auto" };
        var minimum = child.Style.Get(minProp);
        var mainBasis = props.Axes.MainIsHorizontal ? IntrinsicSizes.PercentageBasis(containerWidth) : containerHeight;
        if (minimum is not (CssKeyword { Name: "auto" } or CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } }))
        {
            var explicitMin = BlockLayout.ContentBoxSize(
                child, BlockLayout.ResolveLength(child.Style, minProp, mainBasis, _viewport), props.Axes.MainIsHorizontal);
            if (explicitMin is { } m)
            {
                return Math.Max(0, m);
            }

            // A cyclic percentage minimum resolves against zero.
            if (mainBasis is null)
            {
                return 0;
            }
        }

        double ApplyMinimum(double automatic) => minimum is CssCalcSize calculation
            ? BlockLayout.ApplySize(child, calculation, automatic, mainBasis, props.Axes.MainIsHorizontal)
            : automatic;

        // Flexbox §4.5: the automatic minimum applies only to an item that is
        // not a scroll container. A scrolling item (the classic nowrap + hidden
        // + text-overflow:ellipsis label) shrinks freely; overflow: clip, as on
        // an input, makes no scroll container.
        var overflowProp = props.Axes.MainIsHorizontal ? PropertyId.OverflowX : PropertyId.OverflowY;
        if (child.Style.Get(overflowProp) is CssKeyword { Name: not ("visible" or "clip") })
        {
            return ApplyMinimum(0);
        }

        // An item with a preferred aspect ratio and an auto main size has no
        // specified size suggestion, so its content size suggestion is not
        // capped at a basis transferred through the ratio. Size containment
        // makes that content size zero (css-contain-2 §3.1).
        if (ratioAutoMain)
        {
            return ApplyMinimum(IntrinsicSizes.ContainedHeight(child) is not null ? 0 : MeasureContentMinSize(child, props, containerWidth));
        }

        // With flex-basis auto the base size is the specified size or the
        // max-content size, neither below the automatic minimum, so the minimum
        // only matters when the line shrinks: MeasureLine resolves it then
        // (NaN marks it pending).
        if (minimum is not CssCalcSize && child.Style.Get(PropertyId.FlexBasis) is CssKeyword { Name: "auto" or "content" })
        {
            return double.NaN;
        }

        // §4.5: the content size suggestion, capped by the specified size
        // suggestion and the maximum main size, not by the flex base size.
        var mainProperty = props.Axes.MainIsHorizontal ? PropertyId.Width : PropertyId.Height;
        var specified = BlockLayout.ContentBoxSize(
            child, BlockLayout.ResolveLength(child.Style, mainProperty, mainBasis, _viewport, allowAuto: true), props.Axes.MainIsHorizontal);
        var content = MeasureContentMinSize(child, props, containerWidth);
        return ApplyMinimum(Math.Min(Math.Min(content, specified ?? double.PositiveInfinity), ResolveMaxMainSize(child, props, containerWidth, containerHeight)));
    }

    /// <summary>
    /// Approximate the child's min-content main size: for row direction, lay it
    /// out at zero available width so soft-wrap opportunities all break, leaving
    /// the widest unbreakable run (or the full run under <c>white-space: nowrap</c>);
    /// for column, the natural content height at the container width.
    /// </summary>
    private double MeasureContentMinSize(Box.Box child, FlexContainerProps props, double containerWidth)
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
            // re-laying + re-measuring every descendant. (Column direction below
            // returns a height that depends on containerWidth, so it is not
            // cached here.)
            if (!child.SubtreeDirty && child.CachedMinContentWidth is { } cached)
            {
                return cached;
            }

            if (child.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(child.Style))
            {
                var flexMin = MinContentWidth(child);
                child.CachedMinContentWidth = flexMin;
                return flexMin;
            }

            // A replaced item's min-content width is its natural width.
            double min;
            if (child is ImageBox image)
            {
                min = _block.ReplacedSize(image, containerWidth).Width;
            }
            else
            {
                _block.LayoutItem(child, 0d, null, subgrid: default, measure: true);
                min = IntrinsicSizes.ContentExtent(child);
            }

            child.CachedMinContentWidth = min;
            return min;
        }
        // Column: the caller consumes only the returned content height, so a
        // clean subtree may replay it (reuseHeight) instead of re-laying.
        return _block.LayoutItem(child, ColumnItemWidth(child, containerWidth), null, subgrid: default, measure: true, reuseHeight: true);
    }

    /// <summary>
    /// Approximate the child's max-content main size. For row direction we
    /// run a block measurement pass at very wide width and take the consumed
    /// width; for column we just run block layout at the available width and
    /// return its consumed height. This matches what
    /// <see cref="Inline.InlineLayout"/> does for inline-block shrink-to-fit.
    /// </summary>
    private double MeasureContentMainSize(Box.Box child, FlexContainerProps props, double containerWidth)
    {
        if (props.Axes.MainIsHorizontal)
        {
            return NaturalWidth(child, containerWidth);
        }
        // Column direction: measure the child's natural height at its own
        // content width. Return-value-only consumer → replayable.
        return _block.LayoutItem(child, ColumnItemWidth(child, containerWidth), null, subgrid: default, measure: true, reuseHeight: true);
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
    internal double NaturalWidth(Box.Box box, double containerWidth)
    {
        if (IntrinsicSizes.ContainedWidth(box) is { } contained)
        {
            return contained;
        }

        if (box is ImageBox image)
        {
            return _block.ReplacedSize(image, containerWidth).Width;
        }

        if (box.Kind == BoxKind.AnonymousBlock || !BlockLayout.IsFlexContainer(box.Style))
        {
            // Max-content width is measured at a fixed huge width, so it too is
            // stable while the subtree is unchanged — cache it for clean items.
            if (!box.SubtreeDirty && box.CachedMaxContentWidth is { } cached)
            {
                return cached;
            }

            const double measureWidth = 1_000_000d;
            _block.LayoutItem(box, measureWidth, null, subgrid: default, measure: true);
            var natural = IntrinsicSizes.ContentExtent(box, maxContent: true);
            box.CachedMaxContentWidth = natural;
            return natural;
        }

        // Nested flex container — compute structurally. Measuring the items
        // rewrites their frames, so the container's last final layout no
        // longer describes its subtree and must not be replayed.
        box.ItemLaidConstraint = null;
        var props = FlexParser.ParseContainer(
            box.Style,
            widthBasis: IntrinsicSizes.PercentageBasis(containerWidth) ?? 0,
            heightBasis: 0,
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
            if (props.BalanceLines > 1)
            {
                return LayoutCore(box, IntrinsicSizes.ProbeWidth, null, measureWidth: true);
            }

            // Row flex: sum of items' outer natural widths + (n-1) * MainGap.
            double sum = 0;
            foreach (var item in items)
            {
                ResolveBoxModel(item, containerWidth);
                sum += ItemNaturalWidth(item, props, containerWidth)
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
            var outer = ItemNaturalWidth(item, props, basis)
                        + item.Padding.Horizontal + item.Border.Horizontal
                        + item.Margin.Horizontal;
            if (outer > max)
            {
                max = outer;
            }
        }
        if (props.IsWrap)
        {
            var height = _block.ClampedHeight(box, null);
            if (height.HasValue || props.BalanceLines > 1 || BlockLayout.ResolveMaxLength(box.Style, PropertyId.MaxHeight, null, _viewport).HasValue)
            {
                return LayoutCore(box, max, height, measureWidth: true);
            }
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
    internal double MinContentWidth(Box.Box box)
    {
        // Percentages are cyclic under an intrinsic size and behave as auto.
        const double basis = IntrinsicSizes.ProbeWidth;
        // Measuring the items rewrites their frames; see NaturalWidth.
        box.ItemLaidConstraint = null;
        var props = FlexParser.ParseContainer(box.Style, widthBasis: 0, heightBasis: 0, _viewport);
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
            var outer = ItemMinContentWidth(item)
                        + item.Padding.Horizontal + item.Border.Horizontal + item.Margin.Horizontal;
            sum += outer;
            max = Math.Max(max, outer);
            count++;
        }

        return props.Axes.MainIsHorizontal && !props.IsWrap && count > 0 ? sum + props.MainGap * (count - 1) : max;
    }

    // css-sizing-3 §5.1: a definite preferred width is the contribution;
    // otherwise the item's min-content width. min/max-width clamp it.
    private double ItemMinContentWidth(Box.Box item)
    {
        if (item.Kind == BoxKind.AnonymousBlock || item.Style is null)
        {
            return _block.MinContentWidth(item);
        }

        var preferred = BlockLayout.ContentBoxSize(
            item, BlockLayout.ResolveLength(item.Style, PropertyId.Width, null, _viewport, allowAuto: true), horizontal: true);
        var width = preferred ?? _block.MinContentWidth(item);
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

    /// <summary>
    /// A single flex item's natural (max-content) inner width: its explicit
    /// <c>width</c>, else <see cref="NaturalWidth"/> for the content size. In
    /// a row a <c>flex-basis</c> length caps it when the item cannot grow, but
    /// not below its minimum main size, and floors it when the item cannot
    /// shrink (css-flexbox-1 §9.9.1, §4.5). In a column the basis sizes the
    /// height, so it does not apply. min-width and max-width clamp the result
    /// (css-sizing-3 §5.1).
    /// </summary>
    private double ItemNaturalWidth(Box.Box item, FlexContainerProps props, double containerWidth)
    {
        if (item.Style is null)
        {
            return NaturalWidth(item, containerWidth);
        }

        var explicitWidth = BlockLayout.ContentBoxSize(
            item, BlockLayout.ResolveLength(item.Style, PropertyId.Width, IntrinsicSizes.PercentageBasis(containerWidth), _viewport, allowAuto: true), horizontal: true);
        var width = Math.Max(0, explicitWidth ?? NaturalWidth(item, containerWidth));
        var itemProps = FlexParser.ParseItem(item.Style);
        if (props.Axes.MainIsHorizontal && BlockLayout.ContentBoxSize(item, itemProps.Basis, horizontal: true) is { } basis)
        {
            basis = Math.Max(0, basis);
            if (itemProps.Grow == 0)
            {
                var minMain = ResolveMinMainSize(item, props, containerWidth, containerHeight: null, basis);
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
    private double MeasureCrossSize(Box.Box child, FlexContainerProps props, double itemMainSize, double containerWidth, double containerCross)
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
        var explicitCross = BlockLayout.ContentBoxSize(
            child, BlockLayout.ResolveLength(child.Style, crossProperty, crossBasis, _viewport, allowAuto: true), !props.Axes.MainIsHorizontal);
        if (explicitCross is { } c)
        {
            return Math.Max(0, c);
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
            return _block.TransferredHeight(child, itemMainSize, double.IsNaN(containerCross) ? null : containerCross, content) ?? content;
        }
        else if (IntrinsicSizes.TryGetPreferredRatio(child.Style, out var ratio)
            && BlockLayout.ResolveLength(child.Style, PropertyId.Height, percentageBasis: null, _viewport, allowAuto: true) is not null)
        {
            // A definite height transfers into the auto width.
            return IntrinsicSizes.RatioContentWidth(child, itemMainSize, ratio);
        }
        else
        {
            if (child is ImageBox image)
            {
                return Math.Min(containerWidth, _block.ReplacedSize(image, containerWidth).Width);
            }

            // The probe is fixed, so a clean subtree measures the same again.
            // Not probing also keeps the item's final-layout reuse key, which
            // the probe would clear.
            if (child.SubtreeDirty || child.CachedFlexProbeWidth is not { } probed)
            {
                const double measureWidth = 1_000_000d;
                _block.LayoutItem(child, measureWidth, null, subgrid: default, measure: true);
                probed = IntrinsicSizes.ContentExtent(child, maxContent: true);
                child.CachedFlexProbeWidth = probed;
            }

            return Math.Min(containerWidth, probed);
        }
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

    private static bool ChildCrossSizeIsAuto(Box.Box child, FlexContainerProps props, bool crossIndefinite)
    {
        var crossProperty = props.Axes.MainIsHorizontal ? PropertyId.Height : PropertyId.Width;
        if (child.Style is null)
        {
            return true;
        }

        var value = child.Style.Get(crossProperty);
        if (value is CssKeyword { Name: "auto" })
        {
            return true;
        }
        // A percentage cross size against an indefinite container cross resolves
        // to auto (CSS 2.1 §10.5), so it stretches like an auto item would.
        return crossIndefinite && value is CssPercentage;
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
        // The item's used cross/main sizes are definite by the time we get
        // here (resolved by main-axis distribution + align-items: stretch),
        // so descendants with `height: 100%` should see the item's content
        // height as their containing block — not collapse to 0. Without this
        // a flex chain like  navbar(height:60) > brand(height:100%) >
        // logo(height:100%, background-image)  renders the logo as zero.
        _block.LayoutItem(child, Math.Max(0, contentWidth), Math.Max(0, contentHeight), subgrid: default);
    }

    /// <summary>
    /// Resolve the leading offset + between-item gap for <c>justify-content</c>.
    /// The <c>gap</c> property is honoured as a minimum between items: the
    /// space-* distributions add on top.
    /// </summary>
    private static (double Leading, double Between) ResolveMainAxisSpacing(JustifyContent justify, double mainSize, double usedMain, int itemCount, double gap)
    {
        var free = Math.Max(0, mainSize - usedMain);
        return justify switch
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
        var main = props.Justify switch
        {
            JustifyContent.FlexEnd => free,
            JustifyContent.Center => free / 2,
            JustifyContent.SpaceAround or JustifyContent.SpaceEvenly => Math.Max(0, free) / 2,
            _ => 0,
        };
        if (props.Axes.MainIsReversed)
        {
            main = free - main;
        }

        var align = FlexParser.ParseItem(child.Style).AlignSelf ?? props.Align;
        var size = horizontal ? height : width;
        var outer = horizontal ? outerHeight : outerWidth;
        var cross = ResolveCrossOffset(align, size, outer, props.Wrap == FlexWrap.WrapReverse);
        if (props.Axes.CrossIsReversed)
        {
            cross = size - outer - cross;
        }

        return horizontal ? (main, cross) : (cross, main);
    }

    private static double ResolveCrossOffset(AlignItems align, double lineCross, double itemCross, bool reverseCross)
    {
        var free = lineCross - itemCross;
        return align switch
        {
            AlignItems.FlexEnd => free,
            AlignItems.Start or AlignItems.Baseline => reverseCross ? free : 0,
            AlignItems.End or AlignItems.LastBaseline => reverseCross ? 0 : free,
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

        if (free < 0)
        {
            free = 0;
        }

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

    private struct BaselineGroup()
    {
        // A baseline outside the margin box gives one edge a negative distance.
        public double Before = double.NegativeInfinity;
        public double After = double.NegativeInfinity;
        public readonly double Extent => Before + After;

        public void Include(double before, double after)
        {
            Before = Math.Max(Before, before);
            After = Math.Max(After, after);
        }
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
