using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Grid;

/// <summary>
/// CSS Grid layout (CSS Grid Layout Module Level 1/2, simplified).
/// Supports explicit <c>grid-template-columns</c> and <c>grid-template-rows</c>
/// track lists (<c>&lt;length&gt;</c>, <c>&lt;percentage&gt;</c>, <c>calc()</c>,
/// <c>fr</c>, <c>auto</c>, <c>min-content</c>/<c>max-content</c>,
/// <c>minmax()</c>, <c>fit-content()</c>, <c>repeat()</c> with integer and
/// <c>auto-fill</c>/<c>auto-fit</c> counts); explicit item placement via
/// <c>grid-row</c>/<c>grid-column</c> line numbers (negative lines count from
/// the end of the explicit grid) and <c>span N</c>; <c>grid-template-areas</c>
/// with <c>grid-area</c> named placement (non-rectangular templates are
/// dropped, per spec invalidity); row and column auto-placement, sparse or
/// <c>dense</c>, that flows around explicitly placed items (css-grid-2 §8.5);
/// <c>gap</c>; and box
/// alignment via <c>justify-items/self</c> and <c>align-items/self</c>.
/// Track sizing follows a simplified §11: fixed and content-sized tracks get
/// their base sizes, tracks then grow toward growth limits (maximize), free
/// space is split across <c>fr</c> tracks proportionally with minimum floors
/// (§11.7), and leftover space stretches <c>auto</c> tracks when
/// <c>justify-content</c>/<c>align-content</c> is <c>normal</c>/<c>stretch</c>.
/// </summary>
/// <remarks>
/// Parent tracks do not yet use intrinsic contributions from subgrid descendants.
/// <c>fit-content(l)</c> is approximated as
/// <c>min(max-content, l)</c> (no separate min-content floor). Outside an
/// auto minimum in a definite grid, the min-content contribution of an item
/// is approximated by its max-content size.
/// Coordinate convention matches <see cref="BlockLayout"/> / flex: each item's
/// <see cref="Box.Box.Frame"/> is in the container's content-box space.
/// </remarks>
internal sealed partial class GridLayout
{
    // CSS Grid 2 §5.4: bound expansion before allocating tracks or indexing line names.
    internal const int TrackLimit = 10_000;

    private readonly BlockLayout _block;
    private readonly Size _viewport;
    private readonly double? _probeContainer;

    public GridLayout(BlockLayout block, Size viewport, double? probeContainer = null)
    {
        _block = block;
        _viewport = viewport;
        _probeContainer = probeContainer;
    }

    public double Layout(Box.Box container, double containerWidth, double? explicitHeight, SubgridTracks subgrid)
    {
        // CSS Grid §9: absolutely/fixed-positioned children are not grid items
        // — they're excluded from placement/sizing and positioned later by
        // PositionLayout. Mirror FlexLayout so a hidden `position: fixed`
        // overlay doesn't occupy a grid cell.
        var items = new List<Box.Box>(container.Children.Count);
        foreach (var c in BoxOrder.OrderModified(container.Children, static child => child.Style))
        {
            if (!BlockLayout.IsOutOfFlow(c.Style))
            {
                items.Add(c);
            }
        }

        var n = items.Count;

        var style = container.Style;
        var mode = Keyword(style, PropertyId.WritingMode);
        var vertical = IsVertical(mode);
        var rtl = Keyword(style, PropertyId.Direction) == "rtl";
        var reverseX = Reversed(mode, rtl, horizontal: true);
        var reverseY = Reversed(mode, rtl, horizontal: false);
        if (style?.Get(PropertyId.Display) is CssKeyword { Name: "grid-lanes" or "inline-grid-lanes" })
        {
            return LayoutLanes(container, style, items, containerWidth, explicitHeight, subgrid, vertical, reverseX, reverseY);
        }

        // Size physical widths before measuring content heights. In vertical
        // writing modes the horizontal tracks are CSS rows, the vertical tracks columns.
        var horizontalGap = vertical ? PropertyId.RowGap : PropertyId.ColumnGap;
        var verticalGap = vertical ? PropertyId.ColumnGap : PropertyId.RowGap;
        var horizontalContent = vertical ? PropertyId.AlignContent : PropertyId.JustifyContent;
        var verticalContent = vertical ? PropertyId.JustifyContent : PropertyId.AlignContent;

        // Under a max-content probe the container's inline size is indefinite
        // (css-grid-2 §5.2): percentage tracks and gaps are cyclic, and track
        // sizing has no free space to maximize, flex or stretch into. Sizing
        // against the probe instead would hand it back as the content width.
        var availableWidth = IntrinsicSizes.PercentageBasis(containerWidth);
        var columnGap = ResolveGap(style, horizontalGap, availableWidth ?? 0);
        // A percentage row gap against an auto height counts as 0 while the
        // rows are sized (css-align-3 §8.1).
        var rowGap = ResolveGap(style, verticalGap, explicitHeight ?? 0);

        // --- Explicit grid: track lists + named areas -----------------------
        var areas = style?.Get(PropertyId.GridTemplateAreas) as CssGridAreas;
        var columns = style?.Get(vertical ? PropertyId.GridTemplateRows : PropertyId.GridTemplateColumns);
        var rows = style?.Get(vertical ? PropertyId.GridTemplateColumns : PropertyId.GridTemplateRows);
        var colDefs = ParseTrackDefs(columns, new(container, true, availableWidth), columnGap, out var colRepeats);
        var rowDefs = ParseTrackDefs(rows, new(container, false, explicitHeight), rowGap, out var rowRepeats);

        // Area-only tracks extend the explicit grid for line numbering, but
        // their sizes come from the grid-auto-* pattern (§7.1, §7.6).
        var explicitCols = subgrid.Columns?.Count ?? Math.Max(colDefs.Count, (vertical ? areas?.Rows : areas?.Columns) ?? 0);
        var explicitRows = subgrid.Rows?.Count ?? Math.Max(rowDefs.Count, (vertical ? areas?.Columns : areas?.Rows) ?? 0);

        // --- Per-item placement specs (§8.3/§8.5) ---------------------------
        var colLineNames = ReadLineNames(columns, colRepeats, subgrid.Columns, areas, isRow: vertical);
        var rowLineNames = ReadLineNames(rows, rowRepeats, subgrid.Rows, areas, isRow: !vertical);
        var colSpec = ResolvePlacements(items, explicitCols, colLineNames, vertical, subgrid.Columns.HasValue, out var colOrigin);
        var rowSpec = ResolvePlacements(items, explicitRows, rowLineNames, !vertical, subgrid.Rows.HasValue, out var rowOrigin);

        // §8.5 is written for row flow; column flow runs it with the axes
        // swapped, so "rows" below are the flow axis and "columns" the cross axis.
        var (columnFlow, dense) = ReadAutoFlow(style);
        columnFlow ^= vertical;
        var (flowSpec, crossSpec, explicitCross) = columnFlow
            ? (colSpec, rowSpec, rowOrigin + explicitRows)
            : (rowSpec, colSpec, colOrigin + explicitCols);

        // Initial cross-axis count: explicit tracks, definite cross-axis
        // placements, and the widest auto-placed span.
        var crossCount = Math.Max(1, explicitCross);
        for (var i = 0; i < n; i++)
        {
            var end = crossSpec[i].Start.GetValueOrDefault() + crossSpec[i].Span;
            if (end > crossCount)
            {
                crossCount = end;
            }
        }

        var placements = PlaceItems(n, flowSpec, crossSpec, dense, ref crossCount, out var flowCount);
        int numCols, numRows;
        if (columnFlow)
        {
            for (var i = 0; i < n; i++)
            {
                var p = placements[i];
                placements[i] = new ItemPlacement { Col = p.Row, ColSpan = p.RowSpan, Row = p.Col, RowSpan = p.ColSpan };
            }

            (numCols, numRows) = (flowCount, crossCount);
        }
        else
        {
            (numCols, numRows) = (crossCount, flowCount);
        }

        numCols = n == 0 ? explicitCols : Math.Max(numCols, colOrigin + explicitCols);
        numRows = n == 0 ? explicitRows : Math.Max(numRows, rowOrigin + explicitRows);

        if (!subgrid.IsStandalone)
        {
            numCols = subgrid.Columns?.Count ?? numCols;
            numRows = subgrid.Rows?.Count ?? numRows;
            for (var i = 0; i < n; i++)
            {
                ref var placement = ref placements[i];
                placement.Col = Math.Min(placement.Col, numCols - 1);
                placement.ColSpan = Math.Min(placement.ColSpan, numCols - placement.Col);
                placement.Row = Math.Min(placement.Row, numRows - 1);
                placement.RowSpan = Math.Min(placement.RowSpan, numRows - placement.Row);
            }
        }

        // Full per-axis track arrays, implicit tracks taking grid-auto-* sizes.
        var colTracks = BuildTrackArray(colDefs, colOrigin, numCols, style?.Get(vertical ? PropertyId.GridAutoRows : PropertyId.GridAutoColumns), availableWidth);
        var rowTracks = BuildTrackArray(rowDefs, rowOrigin, numRows, style?.Get(vertical ? PropertyId.GridAutoColumns : PropertyId.GridAutoRows), explicitHeight);

        // repeat(auto-fit): tracks with no items collapse to zero (and their
        // gap goes with them).
        CollapseEmptyAutoFitTracks(colTracks, placements, isColumn: true);
        CollapseEmptyAutoFitTracks(rowTracks, placements, isColumn: false);

        // --- Box model, alignment, inline-axis contributions -----------------
        var pad = new (double H, double V)[n];
        var autoMargin = new (bool Left, bool Right, bool Top, bool Bottom)[n];
        var jAlign = new Align[n];
        var aAlign = new Align[n];
        var fixedW = new double?[n];
        (bool Columns, bool Rows)[]? subgridItems = null;
        (double Min, double Max)?[]? verticalInlineSizes = null;
        var maxContentW = new double[n];
        BaselineGroups? columnBaselines = null;
        BaselineGroups? rowBaselines = null;

        double? RatioWidth(int i, double? height)
        {
            var item = items[i];
            if (item.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
                && TryGetGridRatio(item, out var ratio, out var natural)
                && (jAlign[i] != Align.Stretch || autoMargin[i].Left || autoMargin[i].Right
                    || SelfAlignmentKeyword(style, item, !vertical, out _) != "stretch")
                && (height ?? _block.ClampedHeight(item, null)) is { } h)
            {
                return natural ? h * ratio : IntrinsicSizes.RatioContentWidth(item, h, ratio);
            }

            return null;
        }

        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            var axes = SubgridAxes(item);
            if (axes.Columns || axes.Rows)
            {
                (subgridItems ??= new (bool, bool)[n])[i] = axes;
            }

            ResolveBoxModel(item);
            pad[i] = (item.Padding.Horizontal + item.Border.Horizontal,
                      item.Padding.Vertical + item.Border.Vertical);
            autoMargin[i] = AutoMargins(item);
            jAlign[i] = ResolveAlignment(style, item, inline: !vertical, horizontal: true, reverseX);
            aAlign[i] = ResolveAlignment(style, item, inline: vertical, horizontal: false, reverseY);

            var p = placements[i];
            if (IsBaseline(jAlign[i]))
            {
                if (axes.Columns || autoMargin[i].Left || autoMargin[i].Right
                    || HasBaselineCycle(item, PropertyId.Width, colTracks, p.Col, p.ColSpan, availableWidth))
                {
                    jAlign[i] = jAlign[i] == Align.LastBaseline ? Align.End : Align.Start;
                }
                else
                {
                    columnBaselines ??= new BaselineGroups(n, horizontal: true, reverseX);
                }
            }

            if (IsBaseline(aAlign[i]))
            {
                if (axes.Rows || autoMargin[i].Top || autoMargin[i].Bottom
                    || HasBaselineCycle(item, PropertyId.Height, rowTracks, p.Row, p.RowSpan, explicitHeight))
                {
                    aAlign[i] = aAlign[i] == Align.LastBaseline ? Align.End : Align.Start;
                }
                else
                {
                    rowBaselines ??= new BaselineGroups(n, horizontal: false, reverseY);
                }
            }

            // Definite preferred sizes contribute the content box. The
            // outside edges are added separately when sizing the tracks.
            fixedW[i] = BlockLayout.ContentBoxSize(item,
                BlockLayout.ResolveLength(item.Style, PropertyId.Width, null, _viewport, allowAuto: true), horizontal: true)
                ?? RatioWidth(i, null);
            if (IsVertical(Keyword(item.Style, PropertyId.WritingMode)) && item is not ImageBox
                && !BlockLayout.IsFlexContainer(item.Style) && !BlockLayout.IsGridContainer(item.Style)
                && !Table.TableLayout.IsTable(item))
            {
                var sizes = _block.VerticalIntrinsicInlineSizes(item, containerWidth);
                (verticalInlineSizes ??= new (double Min, double Max)?[n])[i] = sizes;
                var height = _block.ClampedHeight(item, null);
                if (fixedW[i] is { } width && IsBaseline(jAlign[i]))
                {
                    _block.LayoutVerticalItem(item, height ?? sizes.Max, width, containerWidth, measure: true);
                }

                maxContentW[i] = fixedW[i] ?? _block.LayoutVerticalItem(item, height ?? sizes.Max, null, containerWidth, measure: true);
            }
            else
            {
                maxContentW[i] = fixedW[i] ?? MeasureMaxContent(item, null);
                if (fixedW[i] is null && item.Style?.Get(PropertyId.MinHeight) is not CssKeyword { Name: "auto" }
                    && _block.ClampHeight(item, 0, null) is > 0 and var floor
                    && RatioWidth(i, floor) is { } transferred)
                {
                    maxContentW[i] = Math.Max(maxContentW[i], transferred);
                }
            }

            if (!axes.Columns)
            {
                var max = _block.ClampWidth(item, maxContentW[i], maxContentW[i], IntrinsicSizes.ProbeWidth);
                maxContentW[i] = max;
                if (fixedW[i].HasValue)
                {
                    fixedW[i] = max;
                }
            }
        }

        var stretchCols = IsStretchContent(style, horizontalContent);
        double[] colSizes = [], colX = [];
        double? intrinsicWidth = null;
        void SizeColumns()
        {
            if (subgrid.Columns is { } parentColumns)
            {
                var gap = style?.Get(horizontalGap) is CssKeyword { Name: "normal" } ? (double?)null : columnGap;
                (colX, colSizes, _) = parentColumns.Geometry(container.Margin.Left + container.Border.Left + container.Padding.Left,
                    container.Margin.Right + container.Border.Right + container.Padding.Right, gap);
                return;
            }

            var colContrib = new double[numCols];
            var outside = new double[n];
            var outer = new double[n];
            columnBaselines?.Clear();
            for (var i = 0; i < n; i++)
            {
                // A percentage margin is cyclic here and contributes 0
                // (css-sizing-3 §5.2.1).
                var margin = ResolveMargins(items[i], null);
                outside[i] = pad[i].H + margin.Horizontal;
                outer[i] = maxContentW[i] + outside[i];
                if (IsBaseline(jAlign[i]))
                {
                    columnBaselines!.Add(i, placements[i], jAlign[i], items[i], maxContentW[i] + pad[i].H, margin);
                }
            }

            if (columnBaselines is not null)
            {
                for (var i = 0; i < n; i++)
                {
                    var shim = columnBaselines.Shim(i);
                    outside[i] += shim;
                    outer[i] += shim;
                }
            }

            DistributeContributions(colContrib, maxContentContrib: null, colTracks, placements, rows: false, outer, columnGap);
            colSizes = SizeTracks(colTracks, colContrib, autoMinContrib: null, availableWidth, columnGap, stretchCols);
            if (NeedsMinimumContributions(colTracks, colContrib, colSizes, availableWidth, columnGap))
            {
                var colMin = new double[numCols];
                for (var i = 0; i < n; i++)
                {
                    var minWidth = verticalInlineSizes?[i] is not null
                        ? maxContentW[i]
                        : MinimumContentWidth(items[i], fixedW[i], maxContentW[i]);
                    outer[i] = minWidth + outside[i];
                }

                DistributeContributions(colMin, colContrib, colTracks, placements, rows: false, outer, columnGap);

                colSizes = SizeTracks(colTracks, colContrib, colMin, availableWidth, columnGap, stretchCols);
            }

            colX = TrackPositions(colSizes, colTracks, columnGap, out var totalWidth);
            // §5.2: min/max-content probes need the tracks and gutters,
            // including empty tracks, before content alignment moves them.
            if (availableWidth is null or 0)
            {
                intrinsicWidth = totalWidth;
            }

            DistributeContent(colX, colTracks, availableWidth, totalWidth, style, horizontalContent, reverseX);
        }

        // --- Item inline sizes, block-axis contributions ---------------------
        var inline = new double[n];
        var effJ = new Align[n];
        void SizeInline(int i)
        {
            var item = items[i];
            var p = placements[i];
            var cellW = SpanExtent(colX, colSizes, p.Col, p.ColSpan);

            // §6.1: margins resolve against the grid area's inline size in
            // both axes and come out of the space the item can fill.
            item.Margin = ResolveMargins(item, cellW);
            if (item.Kind != BoxKind.AnonymousBlock)
            {
                item.Padding = BlockLayout.ResolvePadding(item.Style, cellW, _viewport);
                pad[i] = (item.Padding.Horizontal + item.Border.Horizontal, item.Padding.Vertical + item.Border.Vertical);
            }

            var availInline = Math.Max(0, cellW - pad[i].H - item.Margin.Horizontal);

            // §6.6: stretch applies only when the item's width is auto and
            // neither inline margin is auto; otherwise the item takes its
            // fit-content size.
            var explicitW = BlockLayout.ContentBoxSize(item, BlockLayout.ResolveLength(item.Style, PropertyId.Width, cellW, _viewport, allowAuto: true), horizontal: true)
                ?? fixedW[i];
            var inlineAutoMargin = autoMargin[i].Left || autoMargin[i].Right;
            if (subgridItems?[i].Columns == true)
            {
                inline[i] = availInline;
                effJ[i] = Align.Stretch;
            }
            else if (explicitW is { } w)
            {
                inline[i] = w;
                effJ[i] = NonStretch(jAlign[i]);
            }
            else if (_block.TryResolveIntrinsicWidth(item.Style?.Get(PropertyId.Width), item, availInline, cellW, out var intrinsic))
            {
                inline[i] = intrinsic;
                effJ[i] = NonStretch(jAlign[i]);
            }
            else if (jAlign[i] == Align.Stretch && !inlineAutoMargin)
            {
                inline[i] = availInline;
                effJ[i] = Align.Stretch;
            }
            else
            {
                // A replaced item or text input has no soft wrap opportunity.
                // Its fit-content size cannot fall below its intrinsic width.
                inline[i] = item is ImageBox || Inline.InlineLayout.IsTextEntryInput(item.Element)
                    ? maxContentW[i] : Math.Min(maxContentW[i], availInline);
                effJ[i] = NonStretch(jAlign[i]);
            }

            if (subgridItems?[i].Columns != true)
            {
                inline[i] = _block.ClampWidth(item, inline[i], availInline, cellW);
            }
        }

        SubgridTracks ParentTracks(int i, double[]? rowPositions, double[]? rowLengths)
        {
            if (subgridItems is null)
            {
                return default;
            }

            var p = placements[i];
            var axes = subgridItems[i];
            ParentTrackSpan? columns = axes.Columns
                ? new ParentTrackSpan(colX, colSizes, p.Col, p.ColSpan) { LineNames = colLineNames, ExplicitStart = colOrigin, NominalGap = columnGap }
                : null;
            ParentTrackSpan? rows = axes.Rows && rowPositions is not null && rowLengths is not null
                ? new ParentTrackSpan(rowPositions, rowLengths, p.Row, p.RowSpan) { LineNames = rowLineNames, ExplicitStart = rowOrigin, NominalGap = rowGap }
                : null;
            return new SubgridTracks { Columns = columns, Rows = rows };
        }

        SizeColumns();
        var blockContent = new double[n];
        var hasExplicitH = new bool[n];
        var effA = new Align[n];
        var rowContrib = new double[numRows];
        var outerHeights = new double[n];
        // A size-contained grid sizes its rows as if it had no items
        // (css-contain-2 §3.1); the items are then laid out in those rows.
        var emptyRows = explicitHeight is null && IntrinsicSizes.SizedAsEmpty(container);
        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            SizeInline(i);

            // Block (row-axis) natural content size, measured at the chosen
            // inline width. An explicit height wins; a percentage height has
            // no definite grid-area basis here so it collapses to auto.
            var explicitH = _block.ClampedHeight(item, null);
            if (subgridItems?[i].Rows != true && explicitH is { } h)
            {
                blockContent[i] = h;
                hasExplicitH[i] = true;
            }
            else if (verticalInlineSizes?[i] is { } sizes)
            {
                blockContent[i] = _block.ClampHeight(item, sizes.Max, null);
            }
            else
            {
                var content = _block.LayoutItem(item, inline[i], null, ParentTracks(i, null, null), measure: true, reuseHeight: !IsBaseline(aAlign[i]));
                blockContent[i] = _block.TransferredHeight(item, inline[i], null, content) ?? _block.ClampHeight(item, content, null);
            }
            effA[i] = subgridItems?[i].Rows == true ? Align.Stretch : (explicitH.HasValue || autoMargin[i].Top || autoMargin[i].Bottom) ? NonStretch(aAlign[i]) : aAlign[i];

            outerHeights[i] = blockContent[i] + pad[i].V + item.Margin.Vertical;
            if (IsBaseline(effA[i]))
            {
                if (hasExplicitH[i] && verticalInlineSizes?[i] is null)
                {
                    _block.LayoutItem(item, inline[i], blockContent[i], ParentTracks(i, null, null), measure: true);
                }

                rowBaselines!.Add(i, placements[i], effA[i], item, blockContent[i] + pad[i].V, item.Margin);
            }
        }

        if (!emptyRows)
        {
            if (rowBaselines is not null)
            {
                for (var i = 0; i < n; i++)
                {
                    outerHeights[i] += rowBaselines.Shim(i);
                }
            }

            DistributeContributions(rowContrib, maxContentContrib: null, rowTracks, placements, rows: true, outerHeights, rowGap);
        }

        double[] rowY, rowSizes;
        double totalHeight;
        if (subgrid.Rows is { } parentRows)
        {
            var gap = style?.Get(verticalGap) is CssKeyword { Name: "normal" } ? (double?)null : rowGap;
            (rowY, rowSizes, totalHeight) = parentRows.Geometry(container.Margin.Top + container.Border.Top + container.Padding.Top,
                container.Margin.Bottom + container.Border.Bottom + container.Padding.Bottom, gap);
        }
        else
        {
            var stretchRows = IsStretchContent(style, verticalContent);
            rowSizes = SizeTracks(rowTracks, rowContrib, autoMinContrib: null, explicitHeight, rowGap, stretchRows);
            if (explicitHeight is null && Array.Exists(rowTracks, static track => track.DeferredSize is not null && !track.Collapsed))
            {
                // CSS Grid 2 §7.2.1: freeze the intrinsic height before resolving
                // percentages. Spanning items now share space with fixed tracks.
                TrackPositions(rowSizes, rowTracks, rowGap, out var intrinsicHeight);
                explicitHeight = intrinsicHeight;
                rowGap = ResolveGap(style, verticalGap, intrinsicHeight);
                foreach (ref var track in rowTracks.AsSpan())
                {
                    if (!track.Collapsed && track.DeferredSize is { } value)
                    {
                        TryParseTrackDef(value, intrinsicHeight, out track);
                    }
                }

                if (!emptyRows)
                {
                    Array.Clear(rowContrib);
                    DistributeContributions(rowContrib, maxContentContrib: null, rowTracks, placements, rows: true, outerHeights, rowGap);
                }

                rowSizes = SizeTracks(rowTracks, rowContrib, autoMinContrib: null, explicitHeight, rowGap, stretchRows);
            }

            if (!emptyRows && NeedsMinimumContributions(rowTracks, rowContrib, rowSizes, explicitHeight, rowGap))
            {
                var rowMin = new double[numRows];
                for (var i = 0; i < n; i++)
                {
                    var minHeight = !hasExplicitH[i] && verticalInlineSizes?[i] is { } sizes
                        ? sizes.Min
                        : MinimumContentHeight(items[i], blockContent[i], hasExplicitH[i]);
                    outerHeights[i] = minHeight + pad[i].V + items[i].Margin.Vertical + (rowBaselines?.Shim(i) ?? 0);
                }

                DistributeContributions(rowMin, rowContrib, rowTracks, placements, rows: true, outerHeights, rowGap);

                rowSizes = SizeTracks(rowTracks, rowContrib, rowMin, explicitHeight, rowGap, stretchRows);
            }

            rowY = TrackPositions(rowSizes, rowTracks, rowGap, out totalHeight);
            if (explicitHeight is null && style?.Get(verticalGap) is CssPercentage)
            {
                // Then it resolves against the content box the rows produced.
                rowGap = ResolveGap(style, verticalGap, totalHeight);
                rowY = TrackPositions(rowSizes, rowTracks, rowGap, out _);
            }

            DistributeContent(rowY, rowTracks, explicitHeight, totalHeight, style, verticalContent, reverseY);
        }

        // §12.1 step 3: with the rows sized, a percentage height resolves
        // against the item's grid area. Content that depends on that height,
        // such as an image with max-height:100%, can change the item's
        // max-content width, so re-measure it and re-size the columns once.
        var areaHeight = new double?[n];
        var columnsChanged = false;
        for (var i = 0; i < n; i++)
        {
            var p = placements[i];
            var cellHeight = SpanExtent(rowY, rowSizes, p.Row, p.RowSpan);
            if (subgridItems?[i].Rows == true)
            {
                // A nested row subgrid can transfer its children's definite
                // row sizes into its standalone column contributions.
                if (!subgridItems[i].Columns && fixedW[i] is null && subgrid.Columns is null)
                {
                    var height = Math.Max(0, cellHeight - pad[i].V - items[i].Margin.Vertical);
                    var measured = MeasureMaxContent(items[i], height, ParentTracks(i, rowY, rowSizes));
                    measured = _block.ClampWidth(items[i], measured, measured, IntrinsicSizes.ProbeWidth);
                    columnsChanged |= measured != maxContentW[i];
                    maxContentW[i] = measured;
                }
                continue;
            }
            areaHeight[i] = PercentageHeight(items[i], cellHeight);
            if (areaHeight[i] is null && fixedW[i] is null && effA[i] == Align.Stretch
                && items[i].Style?.Get(PropertyId.Height) is CssKeyword { Name: "auto" }
                && TryGetGridRatio(items[i], out _, out _))
            {
                // Explicit row-axis stretch supplies a definite height for
                // an otherwise auto-sized item with a preferred ratio.
                var height = Math.Max(0, cellHeight - pad[i].V - items[i].Margin.Vertical);
                areaHeight[i] = _block.ClampHeight(items[i], height, cellHeight);
            }
            if (areaHeight[i] is { } h && fixedW[i] is null)
            {
                // A resolvable percentage height can now supply the auto
                // width of a non-stretched item with a preferred ratio.
                fixedW[i] = RatioWidth(i, h);
                var measured = fixedW[i] ?? (verticalInlineSizes?[i] is not null
                    ? _block.LayoutVerticalItem(items[i], h, null, containerWidth, measure: true)
                    : MeasureMaxContent(items[i], h));
                measured = _block.ClampWidth(items[i], measured, measured, IntrinsicSizes.ProbeWidth);
                columnsChanged |= measured != maxContentW[i] || fixedW[i].HasValue;
                maxContentW[i] = measured;
            }
        }

        if (columnsChanged)
        {
            SizeColumns();
            for (var i = 0; i < n; i++)
            {
                SizeInline(i);
            }
        }

        if (container.ColumnRows is { } breaks)
        {
            breaks.Starts.Clear();
            breaks.Items.Clear();
            if (rowGap == 0 && rowY.Length > 1)
            {
                RecordColumnBreaks(breaks, rowY, items, placements);
            }
        }

        // --- Final placement --------------------------------------------------
        columnBaselines?.Clear();
        rowBaselines?.Clear();
        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            var p = placements[i];
            var cellW = SpanExtent(colX, colSizes, p.Col, p.ColSpan);
            var cellH = SpanExtent(rowY, rowSizes, p.Row, p.RowSpan);

            var margin = item.Margin;
            var contentW = inline[i];
            // In rows sized as if empty, a stretched item spanning an auto
            // row keeps its content-based minimum height (css-grid-2 §6.6).
            var contentH = areaHeight[i]
                ?? (effA[i] == Align.Stretch
                    ? Math.Max(emptyRows && SpansAutoMin(rowTracks, p.Row, p.RowSpan) ? blockContent[i] : 0, cellH - pad[i].V - margin.Vertical)
                    : blockContent[i]);
            if (subgridItems?[i].Rows != true)
            {
                contentH = _block.ClampHeight(item, contentH, cellH);
            }

            if (verticalInlineSizes?[i] is { } sizes)
            {
                if (areaHeight[i] is null && !hasExplicitH[i] && effA[i] != Align.Stretch)
                {
                    var availableHeight = Math.Max(0, cellH - pad[i].V - margin.Vertical);
                    contentH = _block.ClampHeight(item, Math.Min(sizes.Max, Math.Max(sizes.Min, availableHeight)), cellH);
                }

                if (effJ[i] != Align.Stretch && fixedW[i] is null
                    && BlockLayout.ResolveLength(item.Style, PropertyId.Width, cellW, _viewport, allowAuto: true) is null)
                {
                    var measured = _block.LayoutVerticalItem(item, contentH, null, cellW, measure: true);
                    contentW = _block.ClampWidth(item, measured, cellW - pad[i].H - margin.Horizontal, cellW);
                }

                _block.LayoutVerticalItem(item, contentH, contentW, cellW, measure: false);
            }
            else
            {
                _block.LayoutItem(item, contentW, contentH, ParentTracks(i, rowY, rowSizes));
            }

            var outerW = contentW + pad[i].H;
            var outerH = contentH + pad[i].V;
            var auto = autoMargin[i];
            var x = PlaceOnAxis(colX[p.Col], cellW, outerW, containerWidth, margin.Left, margin.Right,
                auto.Left, auto.Right, effJ[i], reverseX);
            var y = PlaceOnAxis(rowY[p.Row], cellH, outerH, explicitHeight ?? totalHeight, margin.Top, margin.Bottom,
                auto.Top, auto.Bottom, areaHeight[i] is null ? effA[i] : NonStretch(aAlign[i]), reverseY);
            item.Frame = new Rect(x, y, outerW, outerH);
            if (IsBaseline(effJ[i]))
            {
                columnBaselines!.Add(i, p, effJ[i], item, outerW, margin);
            }

            if (IsBaseline(effA[i]))
            {
                rowBaselines!.Add(i, p, effA[i], item, outerH, margin);
            }
        }

        columnBaselines?.AlignItems(items);
        rowBaselines?.AlignItems(items);

        container.GridPositioningTracks = new PositioningTracks(
            new PositioningAxis(colX, colSizes, colLineNames, explicitCols, colOrigin, reverseX, vertical, colRepeats, subgrid.Columns.HasValue),
            new PositioningAxis(rowY, rowSizes, rowLineNames, explicitRows, rowOrigin, reverseY, !vertical, rowRepeats, subgrid.Rows.HasValue),
            intrinsicWidth);
        return explicitHeight ?? totalHeight;
    }

    internal sealed record PositioningTracks(PositioningAxis Horizontal, PositioningAxis Vertical, double? IntrinsicWidth)
    {
        public string? ResolvedTrackList(ComputedStyle style, string propertyName)
        {
            var rows = propertyName.Equals("grid-template-rows", StringComparison.OrdinalIgnoreCase);
            if (!rows && !propertyName.Equals("grid-template-columns", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var template = style.Get(rows ? PropertyId.GridTemplateRows : PropertyId.GridTemplateColumns);
            var axis = Horizontal.IsRow == rows ? Horizontal : Vertical;
            return GridLineNames.ResolvedTrackList(template, axis);
        }

        public Rect ContainingArea(ComputedStyle? childStyle, Rect paddingBox, Edges padding)
        {
            var (left, right) = Horizontal.ResolveEdges(childStyle, paddingBox.Width, padding.Left, padding.Right);
            var (top, bottom) = Vertical.ResolveEdges(childStyle, paddingBox.Height, padding.Top, padding.Bottom);
            return new Rect(paddingBox.X + left, paddingBox.Y + top, right - left, bottom - top);
        }
    }

    internal readonly record struct PositioningAxis(
        double[] Positions, double[] Sizes, GridLineNames? Names, int ExplicitTracks, int ExplicitStart,
        bool Reversed, bool IsRow, int AutoRepeats = 1, bool IsSubgrid = false)
    {
        public (double Start, double End) ResolveEdges(ComputedStyle? style, double extent, double before, double after)
        {
            Classify(style?.Get(IsRow ? PropertyId.GridRowStart : PropertyId.GridColumnStart),
                Names, ExplicitTracks, isStart: true, out var startKind, out var startNumber, out var startName);
            Classify(style?.Get(IsRow ? PropertyId.GridRowEnd : PropertyId.GridColumnEnd),
                Names, ExplicitTracks, isStart: false, out var endKind, out var endNumber, out var endName);

            var start = startKind == LineKind.Line ? LineIndex(startNumber) : (int?)null;
            var end = endKind == LineKind.Line ? LineIndex(endNumber) : (int?)null;
            if (start is { } startIndex && endKind == LineKind.Span)
            {
                end = SpanEdge(startIndex, endName, endNumber, forward: true);
            }
            if (end is { } endIndex && startKind == LineKind.Span)
            {
                start = SpanEdge(endIndex, startName, startNumber, forward: false);
            }

            // Lines outside the laid-out grid act like auto. An abspos
            // descendant must never create implicit tracks.
            if (!HasLine(start))
            {
                start = null;
            }
            if (!HasLine(end))
            {
                end = null;
            }
            if (start > end)
            {
                (start, end) = (end, start);
            }
            if (start == end)
            {
                end = null;
            }

            var contentOffset = Reversed ? after : before;
            var logicalStart = start is { } s ? contentOffset + StartEdge(s + ExplicitStart) : 0;
            var logicalEnd = end is { } e ? contentOffset + EndEdge(e + ExplicitStart) : extent;
            logicalEnd = Math.Max(logicalStart, logicalEnd);
            return Reversed ? (extent - logicalEnd, extent - logicalStart) : (logicalStart, logicalEnd);
        }

        private int LineIndex(int number) => number > 0 ? number - 1 : ExplicitTracks + 1 + number;

        private bool HasLine(int? line) => Positions.Length > 0 && line >= -ExplicitStart && line <= Positions.Length - ExplicitStart;

        private int SpanEdge(int anchor, string? name, int count, bool forward)
            => name is null ? anchor + (forward ? count : -count)
                : GridLineNames.FindSpanEdge(Names, name, count, anchor, ExplicitTracks, forward);

        // The two edges of an interior line bound its gutter.
        private double StartEdge(int line) => line < Positions.Length ? Positions[line] : Positions[^1] + Sizes[^1];
        private double EndEdge(int line) => line > 0 ? Positions[line - 1] + Sizes[line - 1] : Positions[0];
    }

    // ====================================================================
    // Placement (css-grid-1 §8)
    // ====================================================================

    private readonly record struct AxisSpec(int? Start, int Span);

    private static AxisSpec[] ResolvePlacements(List<Box.Box> items, int explicitTracks, GridLineNames? names,
        bool isRow, bool subgrid, out int origin)
    {
        // Negative line indices designate implicit tracks before line 1.
        // Resolve all named spans from the explicit origin, then move the
        // placement cursor and the explicit grid into the implicit grid.
        var specs = new AxisSpec[items.Count];
        var first = subgrid ? 0 : -TrackLimit;
        var last = subgrid ? explicitTracks : Math.Max(explicitTracks, TrackLimit);
        origin = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var spec = ResolveAxisSpec(items[i].Style, explicitTracks, names, isRow, first, last);
            specs[i] = spec;
            origin = Math.Max(origin, -spec.Start.GetValueOrDefault());
        }

        if (origin != 0)
        {
            foreach (ref var spec in specs.AsSpan())
            {
                spec = spec with { Start = spec.Start + origin };
            }
        }

        return specs;
    }

    // CSS Grid 2 §12: break between rows while keeping spanning items intact.
    private static void RecordColumnBreaks(ColumnRows breaks, double[] rowY, List<Box.Box> items, ItemPlacement[] placements)
    {
        var lastSpannedRow = new int[rowY.Length];
        foreach (var cell in placements)
        {
            lastSpannedRow[cell.Row] = Math.Max(lastSpannedRow[cell.Row], cell.Row + cell.RowSpan - 1);
        }

        var groups = new int[rowY.Length];
        var through = -1;
        for (var row = 0; row < rowY.Length; row++)
        {
            if (row > through)
            {
                breaks.Starts.Add(rowY[row]);
            }

            groups[row] = breaks.Starts.Count - 1;
            through = Math.Max(through, lastSpannedRow[row]);
        }

        for (var i = 0; i < items.Count; i++)
        {
            breaks.Items[items[i]] = groups[placements[i].Row];
        }
    }

    private struct ItemPlacement
    {
        public int Col;
        public int ColSpan;
        public int Row;
        public int RowSpan;
    }

    private static bool IsVertical(string? mode) => mode is "vertical-lr" or "vertical-rl" or "sideways-lr" or "sideways-rl";

    private static bool Reversed(string? mode, bool rtl, bool horizontal)
        => horizontal
            ? IsVertical(mode) ? mode is "vertical-rl" or "sideways-rl" : rtl
            : IsVertical(mode) && (rtl ^ (mode == "sideways-lr"));

    private static double PlaceOnAxis(double trackStart, double cell, double outer, double container,
        double before, double after, bool autoBefore, bool autoAfter, Align align, bool reverse)
    {
        var freeArea = cell - before - after;
        return reverse
            ? container - trackStart - after - PlaceInArea(align, autoAfter, autoBefore, freeArea, outer) - outer
            : trackStart + before + PlaceInArea(align, autoBefore, autoAfter, freeArea, outer);
    }

    private static (bool Columns, bool Rows) SubgridAxes(Box.Box item)
    {
        var style = item.Style;
        if (!BlockLayout.IsGridContainer(style) || IntrinsicSizes.HasLayoutContainment(item)
            || HasPaintContainment(style!.Get(PropertyId.Contain)) || item.Element?.LocalName == "fieldset")
        {
            return default;
        }

        var columns = GridLineNames.IsSubgrid(style.Get(PropertyId.GridTemplateColumns));
        var rows = GridLineNames.IsSubgrid(style.Get(PropertyId.GridTemplateRows));
        return IsVertical(Keyword(style, PropertyId.WritingMode)) ? (rows, columns) : (columns, rows);

        static bool HasPaintContainment(CssValue value) => value is CssKeyword { Name: "paint" }
            || value is CssValueList list && list.Values.Any(static v => v is CssKeyword { Name: "paint" });
    }

    private enum LineKind : byte { Auto, Line, Span }

    /// <summary>
    /// Resolve one axis of grid-row/grid-column into a (start, span) pair.
    /// Handles line numbers (negative lines count back from the end of the
    /// explicit grid), <c>span N</c>, <c>auto</c>, and area names from
    /// grid-template-areas (start longhand → area start line, end longhand →
    /// area end line, per the *-start/*-end implicit line names).
    /// </summary>
    private static AxisSpec ResolveAxisSpec(ComputedStyle? style, int explicitTracks, GridLineNames? names, bool isRow,
        int first, int last)
    {
        Classify(style?.Get(isRow ? PropertyId.GridRowStart : PropertyId.GridColumnStart), names, explicitTracks, isStart: true, out var sk, out var sn, out var startName);
        Classify(style?.Get(isRow ? PropertyId.GridRowEnd : PropertyId.GridColumnEnd), names, explicitTracks, isStart: false, out var ek, out var en, out var endName);

        int Index(int number) => number > 0 ? number - 1 : explicitTracks + 1 + number;

        // §5.4 and §9: clamp the area, including a span crossing the
        // boundary. An area wholly outside occupies the nearest track.
        AxisSpec Between(long a, long b)
        {
            var start = (int)Math.Clamp(Math.Min(a, b), first, last - 1);
            var end = (int)Math.Clamp(Math.Max(a, b), start + 1, last);
            return new AxisSpec(start, end - start);
        }

        if (sk == LineKind.Line)
        {
            var start = Index(sn);
            if (ek == LineKind.Line)
            {
                return Between(start, Index(en));
            }

            var end = endName is null ? (long)start + (ek == LineKind.Span ? en : 1)
                : GridLineNames.FindSpanEdge(names, endName, en, start, explicitTracks, forward: true);
            return Between(start, end);
        }

        if (ek == LineKind.Line)
        {
            var end = Index(en);
            var start = startName is null ? (long)end - (sk == LineKind.Span ? sn : 1)
                : GridLineNames.FindSpanEdge(names, startName, sn, end, explicitTracks, forward: false);
            return Between(start, end);
        }

        var span = sk == LineKind.Span ? startName is null ? sn : 1 : ek == LineKind.Span && endName is null ? en : 1;
        return new AxisSpec(null, Math.Min(span, last));
    }

    private static GridLineNames? ReadLineNames(CssValue? template, int autoRepeats, ParentTrackSpan? parent, CssGridAreas? areas, bool isRow)
    {
        var names = GridLineNames.FromTemplate(template, autoRepeats, parent);
        if (areas is not null)
        {
            names ??= new GridLineNames();
            foreach (var (name, area) in areas.Areas)
            {
                names.Add(name + "-start", (isRow ? area.RowStart : area.ColumnStart) + 1);
                names.Add(name + "-end", (isRow ? area.RowEnd : area.ColumnEnd) + 1);
            }
        }

        return names;
    }

    private static void Classify(CssValue? value, GridLineNames? names, int explicitTracks, bool isStart, out LineKind kind, out int number, out string? spanName)
    {
        kind = LineKind.Auto;
        number = 0;
        spanName = null;
        switch (value)
        {
            case CssNumber num when (int)num.Value != 0:
                kind = LineKind.Line;
                number = (int)num.Value;
                return;
            case CssValueList list:
                {
                    var sawSpan = false;
                    int? count = null;
                    string? name = null;
                    foreach (var v in list.Values)
                    {
                        switch (v)
                        {
                            case CssKeyword { Name: "span" }:
                                sawSpan = true;
                                break;
                            case CssNumber m:
                                count = (int)m.Value;
                                break;
                            case CssKeyword keyword:
                                name = keyword.Ident;
                                break;
                        }
                    }

                    if (sawSpan && (count > 0 || count is null && name is not null))
                    {
                        kind = LineKind.Span;
                        number = count ?? 1;
                        spanName = name;
                    }
                    else if (!sawSpan && name is not null && count is { } ordinal && ordinal != 0)
                    {
                        kind = LineKind.Line;
                        number = GridLineNames.Resolve(names, name, ordinal, explicitTracks);
                    }

                    return;
                }
            case CssKeyword { Name: "auto" }:
                return;
            case CssKeyword k:
                {
                    kind = LineKind.Line;
                    number = names?.FirstEdge(k.Ident, isStart)
                        ?? GridLineNames.Resolve(names, k.Ident, 1, explicitTracks);
                    return;
                }
        }
    }

    /// <summary>Reads <c>grid-auto-flow</c>: <c>[ row | column ] || dense</c> (css-grid-2 §7.7).</summary>
    private static (bool Column, bool Dense) ReadAutoFlow(ComputedStyle? style)
    {
        var column = false;
        var dense = false;
        var value = style?.Get(PropertyId.GridAutoFlow);
        IReadOnlyList<CssValue> words = value is CssValueList list ? list.Values : value is null ? [] : [value];
        foreach (var v in words)
        {
            column |= v is CssKeyword { Name: "column" };
            dense |= v is CssKeyword { Name: "dense" };
        }

        return (column, dense);
    }

    /// <summary>
    /// Auto-placement (css-grid-2 §8.5), written for row flow: rows are the
    /// flow axis and grow as needed. Column flow passes its column specs as
    /// <paramref name="rowSpec"/> and swaps the result. Definite items are
    /// placed first, then items locked to a row, then the rest from the
    /// auto-placement cursor. <paramref name="numCols"/> grows when items
    /// locked to a row need implicit columns.
    /// </summary>
    private static ItemPlacement[] PlaceItems(int n, AxisSpec[] rowSpec, AxisSpec[] colSpec, bool dense, ref int numCols, out int numRows)
    {
        var placements = new ItemPlacement[n];
        var placed = new bool[n];
        var occ = new List<bool[]>(8); // row-major occupancy, one bool[] per row
        var cols = numCols;

        bool Fits(int r, int rs, int c, int cs)
        {
            for (var rr = r; rr < Math.Min(r + rs, occ.Count); rr++)
            {
                var row = occ[rr];
                for (var cc = c; cc < Math.Min(c + cs, row.Length); cc++)
                {
                    if (row[cc])
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        void Mark(int i, int r, int rs, int c, int cs)
        {
            while (occ.Count < r + rs)
            {
                occ.Add(new bool[cols]);
            }

            cols = Math.Max(cols, c + cs);
            for (var rr = r; rr < r + rs; rr++)
            {
                if (occ[rr].Length < cols)
                {
                    var grown = occ[rr];
                    Array.Resize(ref grown, cols);
                    occ[rr] = grown;
                }

                Array.Fill(occ[rr], true, c, cs);
            }
            placements[i] = new ItemPlacement { Col = c, ColSpan = cs, Row = r, RowSpan = rs };
            placed[i] = true;
        }

        // Step 1: both axes definite.
        for (var i = 0; i < n; i++)
        {
            if (colSpec[i].Start is not { } col || rowSpec[i].Start is not { } row)
            {
                continue;
            }

            Mark(i, row, rowSpec[i].Span, col, colSpec[i].Span);
        }

        // Step 2: items locked to a row take the first free columns, past
        // earlier items of this step in that row unless dense. Fresh columns
        // past the grid are free, so the search always ends.
        Dictionary<int, int>? rowCursor = null;
        for (var i = 0; i < n; i++)
        {
            if (placed[i] || rowSpec[i].Start is not { } r)
            {
                continue;
            }

            rowCursor ??= new Dictionary<int, int>();
            var rs = rowSpec[i].Span;
            var cs = colSpec[i].Span;
            var c = dense ? 0 : rowCursor.GetValueOrDefault(r);
            while (!Fits(r, rs, c, cs))
            {
                c++;
            }

            Mark(i, r, rs, c, cs);
            rowCursor[r] = c + cs;
        }

        // Step 4: the remaining items, from the auto-placement cursor. Dense
        // packing restarts the cursor at the grid start for every item.
        var cursorRow = 0;
        var cursorCol = 0;
        for (var i = 0; i < n; i++)
        {
            if (placed[i])
            {
                continue;
            }

            if (dense)
            {
                cursorRow = 0;
                cursorCol = 0;
            }

            var rs = rowSpec[i].Span;
            var cs = colSpec[i].Span;
            if (colSpec[i].Start is { } c)
            {
                // Definite column: move down a row if the cursor already passed
                // it, then down to the first row whose cells are free.
                if (c < cursorCol) { cursorRow++; }
                while (!Fits(cursorRow, rs, c, cs))
                {
                    cursorRow++;
                }

                Mark(i, cursorRow, rs, c, cs);
                cursorCol = c;
            }
            else
            {
                for (var r = cursorRow; ; r++)
                {
                    var startC = r == cursorRow ? cursorCol : 0;
                    var found = -1;
                    for (var candidate = startC; candidate + cs <= cols; candidate++)
                    {
                        if (Fits(r, rs, candidate, cs))
                        {
                            found = candidate;
                            break;
                        }
                    }
                    if (found < 0)
                    {
                        continue; // next row (fresh rows are empty, so this terminates)
                    }

                    Mark(i, r, rs, found, cs);
                    cursorRow = r;
                    cursorCol = found;
                    break;
                }
            }
        }

        numCols = cols;
        numRows = occ.Count;
        return placements;
    }

    // ====================================================================
    // Track-list parsing
    // ====================================================================

    private enum SizeKind : byte { Px, Fr, Auto, MinContent, MaxContent, FitContent }

    private struct TrackDef
    {
        public CssValue? DeferredSize;
        public double Min;
        public double Max;
        public SizeKind MinKind;
        public SizeKind MaxKind;
        public bool AutoFit;   // produced by repeat(auto-fit, ...)
        public bool Collapsed; // auto-fit track with no items
    }

    private static TrackDef AutoDef() => new() { MinKind = SizeKind.Auto, MaxKind = SizeKind.Auto };

    /// <summary>
    /// Parse a grid-template-rows/columns value into track definitions. The
    /// value arrives after var()/calc() substitution, so percentages and
    /// symbolic calc() resolve against the available space on this axis.
    /// </summary>
    private List<TrackDef> ParseTrackDefs(CssValue? value, RepeatAxis axis, double gap, out int autoRepeats)
    {
        autoRepeats = 1;
        var defs = new List<TrackDef>();
        if (value is null || value is CssKeyword { Name: "none" } || GridLineNames.IsSubgrid(value))
        {
            return defs;
        }

        var repeatAt = -1;
        List<TrackDef>? repeatBody = null;
        var autoFit = false;
        AppendTrackDefs(value, defs, axis.Available, ref repeatAt, ref repeatBody, ref autoFit);

        if (repeatBody is { Count: > 0 })
        {
            var count = AutoRepeatCount(value, defs, repeatBody, repeatAt, axis, gap);
            autoRepeats = count;
            var expanded = new List<TrackDef>(Math.Min(TrackLimit, defs.Count + count * repeatBody.Count));
            for (var i = 0; i < repeatAt; i++)
            {
                expanded.Add(defs[i]);
            }

            for (var r = 0; r < count && expanded.Count < TrackLimit; r++)
            {
                for (var b = 0; b < repeatBody.Count && expanded.Count < TrackLimit; b++)
                {
                    var d = repeatBody[b];
                    d.AutoFit = autoFit;
                    expanded.Add(d);
                }
            }
            for (var i = repeatAt; i < defs.Count && expanded.Count < TrackLimit; i++)
            {
                expanded.Add(defs[i]);
            }

            return expanded;
        }
        return defs;
    }

    private void AppendTrackDefs(CssValue value, List<TrackDef> defs, double? basis, ref int repeatAt, ref List<TrackDef>? repeatBody, ref bool autoFit)
    {
        if (defs.Count >= TrackLimit)
        {
            return;
        }

        switch (value)
        {
            case CssValueList list:
                foreach (var v in list.Values)
                {
                    AppendTrackDefs(v, defs, basis, ref repeatAt, ref repeatBody, ref autoFit);
                }

                break;
            case CssFunctionValue { Name: "repeat" } f when f.Arguments.Count >= 2:
                if (f.Arguments[0] is CssNumber { Value: var cnt } && cnt >= 1)
                {
                    var body = new List<TrackDef>();
                    var bAt = -1;
                    List<TrackDef>? bBody = null;
                    var bFit = false;
                    for (var a = 1; a < f.Arguments.Count; a++)
                    {
                        AppendTrackDefs(f.Arguments[a], body, basis, ref bAt, ref bBody, ref bFit);
                    }

                    var count = (int)Math.Min(cnt, TrackLimit);
                    for (var r = 0; r < count && defs.Count < TrackLimit; r++)
                    {
                        for (var b = 0; b < body.Count && defs.Count < TrackLimit; b++)
                        {
                            defs.Add(body[b]);
                        }
                    }
                }
                else if (f.Arguments[0] is CssKeyword { Name: "auto-fill" or "auto-fit" } k && repeatBody is null)
                {
                    // Only one auto-repeat is valid per track list (§7.2.3.1).
                    repeatBody = new List<TrackDef>();
                    var bAt = -1;
                    List<TrackDef>? bBody = null;
                    var bFit = false;
                    for (var a = 1; a < f.Arguments.Count; a++)
                    {
                        AppendTrackDefs(f.Arguments[a], repeatBody, basis, ref bAt, ref bBody, ref bFit);
                    }

                    repeatAt = defs.Count;
                    autoFit = k.Name == "auto-fit";
                }
                break;
            default:
                if (TryParseTrackDef(value, basis, out var def))
                {
                    defs.Add(def);
                }

                break;
        }
    }

    private bool TryParseTrackDef(CssValue value, double? basis, out TrackDef def)
    {
        def = default;
        switch (value)
        {
            case CssFunctionValue { Name: "minmax" } f when f.Arguments.Count == 2:
                {
                    var (minK, minV) = ParseSizePart(f.Arguments[0], basis, isMin: true);
                    var (maxK, maxV) = ParseSizePart(f.Arguments[1], basis, isMin: false);
                    // §7.2.5: if max < min, max is treated as min.
                    if (minK == SizeKind.Px && maxK == SizeKind.Px && maxV < minV)
                    {
                        maxV = minV;
                    }

                    def = new TrackDef { MinKind = minK, Min = minV, MaxKind = maxK, Max = maxV };
                    if (basis is null && (f.Arguments[0] is CssPercentage or CssCalc || f.Arguments[1] is CssPercentage or CssCalc))
                    {
                        def.DeferredSize = value;
                    }

                    return true;
                }
            case CssFunctionValue { Name: "fit-content" } f when f.Arguments.Count == 1:
                {
                    var limit = ResolvePx(f.Arguments[0], basis);
                    def = limit is { } px
                        ? new TrackDef { MinKind = SizeKind.Auto, MaxKind = SizeKind.FitContent, Max = px }
                        : AutoDef();
                    if (basis is null && limit is null && f.Arguments[0] is CssPercentage or CssCalc)
                    {
                        def.DeferredSize = value;
                    }

                    return true;
                }
            case CssDimension { Unit: "fr" } d:
                def = new TrackDef { MinKind = SizeKind.Auto, MaxKind = SizeKind.Fr, Max = Math.Max(0, d.Value) };
                return true;
            case CssKeyword { Name: "auto" }:
                def = AutoDef();
                return true;
            case CssKeyword { Name: "min-content" }:
                def = new TrackDef { MinKind = SizeKind.MinContent, MaxKind = SizeKind.MinContent };
                return true;
            case CssKeyword { Name: "max-content" }:
                def = new TrackDef { MinKind = SizeKind.MaxContent, MaxKind = SizeKind.MaxContent };
                return true;
            default:
                {
                    // Lengths, percentages, numbers, symbolic calc(). Anything else
                    // (line-name blocks, unknown keywords) contributes no track.
                    var px = ResolvePx(value, basis);
                    if (px is { } v)
                    {
                        def = new TrackDef { MinKind = SizeKind.Px, Min = v, MaxKind = SizeKind.Px, Max = v };
                        return true;
                    }
                    // A percentage (or calc with %) against an indefinite size
                    // behaves as auto (css-grid-1 §7.2.1) — the track must still
                    // occupy its slot, or later tracks shift and negative line
                    // numbers resolve against the wrong count.
                    if (value is CssPercentage or CssCalc)
                    {
                        def = AutoDef();
                        def.DeferredSize = value;
                        return true;
                    }
                    return false;
                }
        }
    }

    private (SizeKind Kind, double Value) ParseSizePart(CssValue value, double? basis, bool isMin)
    {
        switch (value)
        {
            case CssDimension { Unit: "fr" } d:
                // fr is invalid as a minimum; degrade to auto.
                return isMin ? (SizeKind.Auto, 0) : (SizeKind.Fr, Math.Max(0, d.Value));
            case CssKeyword { Name: "auto" }:
                return (SizeKind.Auto, 0);
            case CssKeyword { Name: "min-content" }:
                return (SizeKind.MinContent, 0);
            case CssKeyword { Name: "max-content" }:
                return (SizeKind.MaxContent, 0);
            default:
                return ResolvePx(value, basis) is { } px ? (SizeKind.Px, px) : (SizeKind.Auto, 0);
        }
    }

    /// <summary>Clamp calculated track breadths when their percentage basis is known.</summary>
    private double? ResolvePx(CssValue value, double? basis)
    {
        var size = BlockLayout.ResolveLength(value, basis, _viewport, allowAuto: true);
        return size is { } px ? Math.Max(0, px) : null;
    }

    private TrackDef[] BuildTrackArray(List<TrackDef> explicitDefs, int origin, int count, CssValue? auto, double? basis)
    {
        var tracks = new TrackDef[count];
        var assigned = Math.Min(explicitDefs.Count, count - origin);
        explicitDefs.CopyTo(0, tracks, origin, assigned);
        if (assigned == count)
        {
            return tracks;
        }

        var trailing = origin + assigned;
        if (auto is not CssValueList { Values.Count: > 0 } pattern)
        {
            var size = auto is not null && TryParseTrackDef(auto, basis, out var def) ? def : AutoDef();
            Array.Fill(tracks, size, 0, origin);
            Array.Fill(tracks, size, trailing, count - trailing);
            return tracks;
        }

        // §7.6: the first track after the template takes the first size.
        // Immediately before line 1 the pattern ends with the last size.
        var period = pattern.Values.Count;
        for (var i = 0; i < origin; i++)
        {
            var index = origin - 1 - i;
            tracks[index] = i >= period ? tracks[index + period] : Parse(pattern.Values[period - 1 - i]);
        }

        for (var i = trailing; i < count; i++)
        {
            tracks[i] = i - trailing >= period ? tracks[i - period] : Parse(pattern.Values[i - trailing]);
        }

        return tracks;

        TrackDef Parse(CssValue value) => TryParseTrackDef(value, basis, out var size) ? size : AutoDef();
    }

    private static void CollapseEmptyAutoFitTracks(TrackDef[] tracks, ItemPlacement[] placements, bool isColumn)
    {
        var any = false;
        for (var t = 0; t < tracks.Length; t++)
        {
            if (tracks[t].AutoFit) { any = true; break; }
        }

        if (!any)
        {
            return;
        }

        var used = new bool[tracks.Length];
        for (var i = 0; i < placements.Length; i++)
        {
            var start = isColumn ? placements[i].Col : placements[i].Row;
            var end = start + (isColumn ? placements[i].ColSpan : placements[i].RowSpan);
            if (end > tracks.Length)
            {
                end = tracks.Length;
            }

            for (var t = start; t < end; t++)
            {
                used[t] = true;
            }
        }
        for (var t = 0; t < tracks.Length; t++)
        {
            if (tracks[t].AutoFit && !used[t])
            {
                tracks[t].Collapsed = true;
            }
        }
    }

    // ====================================================================
    // Track sizing (css-grid-1 §11, simplified)
    // ====================================================================

    /// <summary>
    /// Size one axis's tracks. Base sizes come from fixed parts and content
    /// contributions; tracks then grow toward their growth limits (§11.5
    /// maximize), free space is distributed to fr tracks proportionally with
    /// their minimum floors (§11.7), and remaining space stretches auto tracks
    /// (§11.8) when the content-distribution keyword is normal/stretch. With an
    /// indefinite available size each track resolves to its growth limit:
    /// its content size for an intrinsic track, and its share of the largest
    /// content size per fr for a flexible track.
    /// </summary>
    private static double[] SizeTracks(TrackDef[] defs, double[] contrib, double[]? autoMinContrib, double? available, double gap, bool stretchAuto)
    {
        var n = defs.Length;
        var sizes = new double[n];
        var limits = new double[n];
        var active = 0;
        double totalFr = 0;
        for (var i = 0; i < n; i++)
        {
            ref readonly var d = ref defs[i];
            if (d.Collapsed)
            {
                continue;
            }

            active++;
            double baseSize, limit;
            if (d.MaxKind == SizeKind.Fr)
            {
                // The fr track's floor: a definite minimum from minmax(), or
                // the items' minimum contributions for an auto minimum. The
                // first pass approximates the auto minimum as 0.
                baseSize = d.MinKind switch
                {
                    SizeKind.Px => d.Min,
                    SizeKind.Auto when autoMinContrib is not null => autoMinContrib[i],
                    _ => 0,
                };
                limit = double.PositiveInfinity;
                totalFr += d.Max;
            }
            else if (d.MaxKind == SizeKind.FitContent)
            {
                baseSize = InflexibleBase(d, contrib[i], autoMinContrib?[i]);
                // The fit-content argument caps the maximum, never the
                // automatic minimum (CSS Grid §7.2).
                limit = Math.Max(baseSize, Math.Min(contrib[i], d.Max));
            }
            else
            {
                baseSize = InflexibleBase(d, contrib[i], autoMinContrib?[i]);
                limit = d.MaxKind == SizeKind.Px ? d.Max : contrib[i];
                if (limit < baseSize)
                {
                    limit = baseSize;
                }
            }
            sizes[i] = baseSize;
            limits[i] = limit;
        }

        if (available is not { } avail)
        {
            // Indefinite available size: every track resolves to its growth
            // limit; intrinsic tracks take their content size. Flexible
            // tracks keep their proportions: the flex fraction is the largest
            // content size per fr among them (§12.7).
            double fraction = 0;
            for (var i = 0; i < n; i++)
            {
                if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Fr)
                {
                    sizes[i] = Math.Max(sizes[i], contrib[i]);
                    fraction = Math.Max(fraction, sizes[i] / Math.Max(1, defs[i].Max));
                }
            }

            for (var i = 0; i < n; i++)
            {
                if (defs[i].Collapsed)
                {
                    continue;
                }

                sizes[i] = defs[i].MaxKind == SizeKind.Fr
                    ? Math.Max(sizes[i], fraction * defs[i].Max)
                    : limits[i];
            }
            return sizes;
        }

        var free = avail - gap * Math.Max(0, active - 1);
        for (var i = 0; i < n; i++)
        {
            if (!defs[i].Collapsed)
            {
                free -= sizes[i];
            }
        }

#if STARLING_BLOOD_ENGINE
        if (free > 1e-9 && n > 0 && TryDistributeTracks(defs, sizes, limits, free, stretchAuto))
        {
            return sizes;
        }
#endif

        // §11.5 maximize: grow non-fr tracks toward their growth limits,
        // distributing free space equally (re-distributing as tracks freeze).
        while (free > 1e-9)
        {
            var growable = 0;
            for (var i = 0; i < n; i++)
            {
                if (!defs[i].Collapsed && defs[i].MaxKind != SizeKind.Fr && sizes[i] < limits[i] - 1e-9)
                {
                    growable++;
                }
            }

            if (growable == 0)
            {
                break;
            }

            var share = free / growable;
            double distributed = 0;
            for (var i = 0; i < n; i++)
            {
                if (defs[i].Collapsed || defs[i].MaxKind == SizeKind.Fr || sizes[i] >= limits[i] - 1e-9)
                {
                    continue;
                }

                var grow = Math.Min(share, limits[i] - sizes[i]);
                sizes[i] += grow;
                distributed += grow;
            }
            free -= distributed;
            if (distributed <= 1e-9)
            {
                break;
            }
        }

        // §11.7 expand flexible tracks: split the leftover across fr tracks in
        // proportion to their factors, never below each track's floor.
        if (totalFr > 0 && free > 1e-9)
        {
            var frSpace = free;
            for (var i = 0; i < n; i++)
            {
                if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Fr)
                {
                    frSpace += sizes[i];
                }
            }

            var frozen = new bool[n];
            while (true)
            {
                double factors = 0, reserved = 0;
                for (var i = 0; i < n; i++)
                {
                    if (defs[i].Collapsed || defs[i].MaxKind != SizeKind.Fr)
                    {
                        continue;
                    }

                    if (frozen[i])
                    {
                        reserved += sizes[i];
                    }
                    else
                    {
                        factors += defs[i].Max;
                    }
                }
                if (factors <= 0)
                {
                    break;
                }

                var unit = (frSpace - reserved) / Math.Max(1, factors);
                if (unit < 0)
                {
                    unit = 0;
                }

                var froze = false;
                for (var i = 0; i < n; i++)
                {
                    if (defs[i].Collapsed || defs[i].MaxKind != SizeKind.Fr || frozen[i])
                    {
                        continue;
                    }

                    if (sizes[i] > defs[i].Max * unit + 1e-9) { frozen[i] = true; froze = true; }
                }
                if (froze)
                {
                    continue;
                }

                for (var i = 0; i < n; i++)
                {
                    if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Fr && !frozen[i])
                    {
                        var target = Math.Max(sizes[i], defs[i].Max * unit);
                        free -= target - sizes[i];
                        sizes[i] = target;
                    }
                }

                break;
            }
        }

        // §11.8 stretch auto tracks with whatever is left.
        if (stretchAuto && free > 1e-9)
        {
            var autoCount = 0;
            for (var i = 0; i < n; i++)
            {
                if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Auto)
                {
                    autoCount++;
                }
            }

            if (autoCount > 0)
            {
                var per = free / autoCount;
                for (var i = 0; i < n; i++)
                {
                    if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Auto)
                    {
                        sizes[i] += per;
                    }
                }
            }
        }

        return sizes;
    }

#if STARLING_BLOOD_ENGINE
    private static bool TryDistributeTracks(TrackDef[] defs, double[] sizes, double[] limits, double free, bool stretchAuto)
    {
        // The library can return failure after writing into its buffers.
        // Preserve the base sizes for the managed fallback in that case.
        var n = sizes.Length;
        Span<double> workspace = n <= 64 ? stackalloc double[2 * n] : new double[2 * n];
        var result = workspace[..n];
        var factors = workspace[n..];
        for (var i = 0; i < n; i++)
        {
            ref readonly var d = ref defs[i];
            result[i] = sizes[i];
            factors[i] = d.MaxKind switch
            {
                SizeKind.Fr when !d.Collapsed => d.Max,
                SizeKind.Auto when !d.Collapsed && stretchAuto => -2,
                _ => -1,
            };
        }

        if (!Starling.Codecs.BloodNative.TryGridDistribute(result, limits, factors, free))
        {
            return false;
        }

        result.CopyTo(sizes);
        return true;
    }
#endif

    /// <summary>The base size <see cref="SizeTracks"/> gives a track without a flexible maximum.</summary>
    private static double InflexibleBase(TrackDef d, double contrib, double? autoMinContrib)
    {
        if (d.MaxKind == SizeKind.FitContent)
        {
            return autoMinContrib ?? Math.Min(contrib, d.Max);
        }

        return d.MinKind switch
        {
            SizeKind.Px => d.Min,
            SizeKind.Auto when autoMinContrib is { } min => min,
            _ => contrib,
        };
    }

    /// <summary>
    /// Spread each item's outer size in <paramref name="outer"/> across the
    /// tracks it spans. Items that cross a flexible track go last, so they see
    /// the other tracks' final contributions (css-grid-1 §11.5 step 4).
    /// <paramref name="maxContentContrib"/> is null for the max-content pass.
    /// In the minimum pass it holds the max-content result, which sets the
    /// base of a track without an auto minimum.
    /// </summary>
    private static void DistributeContributions(double[] contrib, double[]? maxContentContrib, TrackDef[] tracks,
        ItemPlacement[] placements, bool rows, double[] outer, double gap)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var flexiblePass = pass == 1;
            for (var i = 0; i < outer.Length; i++)
            {
                var start = rows ? placements[i].Row : placements[i].Col;
                var span = rows ? placements[i].RowSpan : placements[i].ColSpan;
                if (SpansFlexible(tracks, start, span) != flexiblePass)
                {
                    continue;
                }

                if (flexiblePass)
                {
                    DistributeToFlexible(contrib, maxContentContrib, tracks, start, span, outer[i], gap);
                }
                else
                {
                    DistributeContribution(contrib, tracks, start, span, outer[i], gap);
                }
            }
        }
    }

    private static bool SpansFlexible(TrackDef[] tracks, int start, int span)
    {
        for (var t = start; t < start + span && t < tracks.Length; t++)
        {
            if (!tracks[t].Collapsed && tracks[t].MaxKind == SizeKind.Fr)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// css-grid-1 §11.5 step 4: an item that crosses a flexible track grows
    /// only the flexible tracks. The other spanned tracks keep their base
    /// sizes. The flexible tracks share what those tracks and the gaps leave
    /// of the item's size, in proportion to their flex factors.
    /// </summary>
    private static void DistributeToFlexible(double[] contrib, double[]? maxContentContrib, TrackDef[] tracks, int start, int span, double outer, double gap)
    {
        var end = Math.Min(start + span, tracks.Length);
        var remaining = outer;
        var spanned = 0;
        var flexible = 0;
        double factors = 0;
        for (var t = start; t < end; t++)
        {
            ref readonly var d = ref tracks[t];
            if (d.Collapsed)
            {
                continue;
            }

            spanned++;
            if (d.MaxKind == SizeKind.Fr)
            {
                flexible++;
                factors += d.Max;
            }
            else
            {
                remaining -= maxContentContrib is null
                    ? InflexibleBase(d, contrib[t], autoMinContrib: null)
                    : InflexibleBase(d, maxContentContrib[t], contrib[t]);
            }
        }

        remaining -= gap * Math.Max(0, spanned - 1);
        if (remaining <= 0)
        {
            return;
        }

        for (var t = start; t < end; t++)
        {
            ref readonly var d = ref tracks[t];
            if (d.Collapsed || d.MaxKind != SizeKind.Fr)
            {
                continue;
            }

            var share = factors > 0 ? remaining * d.Max / factors : remaining / flexible;
            if (share > contrib[t])
            {
                contrib[t] = share;
            }
        }
    }

    /// <summary>
    /// Spread an item's outer contribution across the tracks it spans when
    /// none of them is flexible: fixed tracks absorb their definite part, and
    /// the remainder splits equally among the intrinsic tracks in the span.
    /// </summary>
    private static void DistributeContribution(double[] contrib, TrackDef[] tracks, int start, int span, double outer, double gap)
    {
        var end = start + span;
        if (end > tracks.Length)
        {
            end = tracks.Length;
        }

        if (start >= end)
        {
            return;
        }

        if (end - start == 1)
        {
            if (outer > contrib[start])
            {
                contrib[start] = outer;
            }

            return;
        }

        var remaining = outer - gap * (end - start - 1);
        var intrinsic = 0;
        for (var t = start; t < end; t++)
        {
            ref readonly var d = ref tracks[t];
            if (d.Collapsed)
            {
                continue;
            }

            if (d.MinKind == SizeKind.Px && d.MaxKind == SizeKind.Px)
            {
                remaining -= d.Min;
            }
            else
            {
                intrinsic++;
            }
        }
        if (intrinsic == 0 || remaining <= 0)
        {
            return;
        }

        var share = remaining / intrinsic;
        for (var t = start; t < end; t++)
        {
            ref readonly var d = ref tracks[t];
            if (d.Collapsed || (d.MinKind == SizeKind.Px && d.MaxKind == SizeKind.Px))
            {
                continue;
            }

            if (share > contrib[t])
            {
                contrib[t] = share;
            }
        }
    }

    /// <summary>Track start offsets; collapsed tracks take no size and no gap.</summary>
    private static double[] TrackPositions(double[] sizes, TrackDef[] defs, double gap, out double total)
    {
        var pos = new double[sizes.Length];
        var cursor = 0d;
        var anyVisible = false;
        for (var i = 0; i < sizes.Length; i++)
        {
            pos[i] = cursor;
            if (defs[i].Collapsed)
            {
                continue;
            }

            anyVisible = true;
            cursor += sizes[i] + gap;
        }
        total = anyVisible ? cursor - gap : 0;
        return pos;
    }

    /// <summary>
    /// css-align-3 §5.3: moves the tracks by the free space a definite
    /// container leaves around them. Overflow is unsafe, so a negative free
    /// space centres or end-aligns tracks past the start edge. The space-*
    /// values fall back to start when there is no free space to share.
    /// </summary>
    private static void DistributeContent(double[] pos, TrackDef[] defs, double? available, double total,
        ComputedStyle? style, PropertyId property, bool reverse, bool reverseFlow = false)
    {
        if (available is not { } size)
        {
            return;
        }

        var visible = 0;
        foreach (var def in defs)
        {
            if (!def.Collapsed)
            {
                visible++;
            }
        }

        var keyword = ResolveFlow(AlignmentKeyword(style, property, out var safe), reverseFlow);
        var free = size - total;
        if (safe && free < 0)
        {
            return;
        }

        var share = free > 0 ? free : 0;
        var (offset, between) = keyword switch
        {
            "center" => (free / 2, 0d),
            "end" => (free, 0d),
            "left" when reverse => (free, 0d),
            "right" when !reverse => (free, 0d),
            "space-between" when visible > 1 => (0d, share / (visible - 1)),
            "space-around" when visible > 0 => (share / visible / 2, share / visible),
            "space-evenly" => (share / (visible + 1), share / (visible + 1)),
            _ => (0d, 0d),
        };
        if (offset == 0 && between == 0)
        {
            return;
        }

        var before = 0;
        for (var i = 0; i < pos.Length; i++)
        {
            pos[i] += offset + (before * between);
            if (!defs[i].Collapsed)
            {
                before++;
            }
        }
    }

    /// <summary>Extent of a grid area along one axis, internal gaps included.</summary>
    private static bool SpansAutoMin(TrackDef[] tracks, int start, int span)
    {
        for (var t = start; t < start + span && t < tracks.Length; t++)
        {
            if (tracks[t].MinKind == SizeKind.Auto)
            {
                return true;
            }
        }

        return false;
    }

    private static double SpanExtent(double[] pos, double[] sizes, int start, int span)
    {
        var last = start + span - 1;
        if (last >= pos.Length)
        {
            last = pos.Length - 1;
        }

        if (start > last)
        {
            start = last;
        }

        return last == start ? sizes[start] : pos[last] - pos[start] + sizes[last];
    }

    // ====================================================================
    // Alignment, measurement, box model (unchanged behavior)
    // ====================================================================

    /// <summary>Self-alignment of a grid item along one axis.</summary>
    private enum Align { Stretch, Start, Center, End, SafeCenter, SafeEnd, FirstBaseline, LastBaseline }

    private static bool IsBaseline(Align align) => align is Align.FirstBaseline or Align.LastBaseline;

    // CSS Grid §11.3–4: decide fallback before track sizing, even if the
    // percentage later resolves against a definite grid area.
    private bool HasBaselineCycle(Box.Box item, PropertyId size, TrackDef[] tracks, int start, int span, double? available)
    {
        if (BlockLayout.ResolveLength(item.Style, size, null, _viewport, allowAuto: true) is not null
            || BlockLayout.ResolveLength(item.Style, size, 0, _viewport, allowAuto: true) is null)
        {
            return false;
        }

        for (var i = start; i < start + span; i++)
        {
            var track = tracks[i];
            if (track.MaxKind == SizeKind.Fr ? available is null : track.MinKind != SizeKind.Px || track.MaxKind != SizeKind.Px)
            {
                return true;
            }
        }

        return false;
    }

    // CSS Align §9: measure from the start margin edge for first baselines,
    // the end edge for last. The extra space also contributes to track sizing.
    private sealed class BaselineGroups(int count, bool horizontal, bool reverse)
    {
        private readonly Dictionary<(int Track, bool Last), double> _maxima = [];
        private readonly (int Track, bool Last, double Distance)?[] _members = new (int, bool, double)?[count];

        public void Clear()
        {
            _maxima.Clear();
            Array.Clear(_members);
        }

        public void Add(int index, ItemPlacement p, Align align, Box.Box item, double extent, Edges margin)
        {
            var last = align == Align.LastBaseline;
            var track = horizontal ? p.Col : p.Row;
            if (last)
            {
                track += (horizontal ? p.ColSpan : p.RowSpan) - 1;
            }

            var baseline = item.TextBaseline(last, horizontal) ?? (horizontal ? extent / 2 : extent);
            var distance = reverse != last
                ? (horizontal ? margin.Right : margin.Bottom) + extent - baseline
                : (horizontal ? margin.Left : margin.Top) + baseline;
            _members[index] = (track, last, distance);
            if (!_maxima.TryGetValue((track, last), out var max) || distance > max)
            {
                _maxima[(track, last)] = distance;
            }
        }

        public double Shim(int index) => _members[index] is { } member
            ? _maxima[(member.Track, member.Last)] - member.Distance : 0;

        public void AlignItems(List<Box.Box> items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (_members[i] is not { } member)
                {
                    continue;
                }

                var delta = reverse != member.Last ? -Shim(i) : Shim(i);
                var frame = items[i].Frame;
                items[i].Frame = horizontal ? frame with { X = frame.X + delta } : frame with { Y = frame.Y + delta };
            }
        }
    }

    private static string? ResolveFlow(string? keyword, bool reverseFlow) => keyword switch
    {
        "flow-start" or "flex-start" => reverseFlow ? "end" : "start",
        "flow-end" or "flex-end" => reverseFlow ? "start" : "end",
        _ => keyword,
    };

    private static string? SelfAlignmentKeyword(ComputedStyle? container, Box.Box item, bool inline, out bool safe)
    {
        var keyword = AlignmentKeyword(item.Style, inline ? PropertyId.JustifySelf : PropertyId.AlignSelf, out safe);
        return keyword is null or "auto"
            ? AlignmentKeyword(container, inline ? PropertyId.JustifyItems : PropertyId.AlignItems, out safe)
            : keyword;
    }

    private static Align ResolveAlignment(ComputedStyle? container, Box.Box item, bool inline, bool horizontal,
        bool reverse, bool reverseFlow = false, bool stacking = false)
    {
        var keyword = SelfAlignmentKeyword(container, item, inline, out var safe);
        if (keyword is null or "normal" or "legacy")
        {
            if (stacking)
            {
                return reverseFlow ? Align.End : Align.Start;
            }

            // A natural size or a transferred block size takes precedence over
            // the implicit stretch from normal alignment (css-grid-2 §6.2).
            return HasNaturalSize(item) || (!inline && IntrinsicSizes.TryGetPreferredRatio(item.Style, out _))
                ? Align.Start : Align.Stretch;
        }

        if (keyword is "self-start" or "self-end")
        {
            // The grid area uses the container's writing mode. The self-*
            // positions refer to the item's own start and end on this axis.
            var mode = Keyword(item.Style, PropertyId.WritingMode);
            var rtl = Keyword(item.Style, PropertyId.Direction) == "rtl";
            var opposite = Reversed(mode, rtl, horizontal) != reverse;
            keyword = (keyword == "self-end") != opposite ? "end" : "start";
        }
        else if (keyword is "left" or "right")
        {
            keyword = (keyword == "right") != reverse ? "end" : "start";
        }

        return ResolveFlow(keyword, reverseFlow) switch
        {
            "center" => safe ? Align.SafeCenter : Align.Center,
            "start" => Align.Start,
            "end" => safe ? Align.SafeEnd : Align.End,
            "baseline" or "first baseline" => Align.FirstBaseline,
            "last baseline" => Align.LastBaseline,
            _ => Align.Stretch,
        };
    }

    private static string? AlignmentKeyword(ComputedStyle? style, PropertyId id, out bool safe)
    {
        if (style?.Get(id) is CssValueList { Values: [CssKeyword { Name: "safe" or "unsafe" or "legacy" } prefix, CssKeyword position] })
        {
            safe = prefix.Name == "safe";
            return position.Name;
        }

        safe = false;
        return Keyword(style, id);
    }

    private static bool HasNaturalSize(Box.Box item)
        => item is ImageBox { Natural: NaturalDimensions.Size };

    private static bool TryGetGridRatio(Box.Box item, out double ratio, out bool natural)
    {
        if (item is ImageBox image)
        {
            var contained = IntrinsicSizes.ContainedWidth(item).HasValue || IntrinsicSizes.ContainedHeight(item).HasValue;
            var hasRatio = IntrinsicSizes.TryGetReplacedRatio(image, contained, out ratio, out var fromStyle);
            natural = !fromStyle;
            return hasRatio;
        }

        natural = false;
        return IntrinsicSizes.TryGetPreferredRatio(item.Style, out ratio);
    }

    private static string? Keyword(ComputedStyle? style, PropertyId id)
        => style?.Get(id) switch
        {
            CssKeyword keyword => keyword.Name.ToLowerInvariant(),
            CssValueList { Values: [CssKeyword { Name: "first" }, CssKeyword { Name: "baseline" }] } => "first baseline",
            CssValueList { Values: [CssKeyword { Name: "last" }, CssKeyword { Name: "baseline" }] } => "last baseline",
            _ => null,
        };

    /// <summary>align-content/justify-content normal|stretch (the initial) stretches auto tracks.</summary>
    private static bool IsStretchContent(ComputedStyle? style, PropertyId id)
        => Keyword(style, id) is null or "normal" or "stretch";

    /// <summary>
    /// Offset of an item's border box within the space its margins leave in
    /// the grid area. Auto margins absorb positive free space first and then
    /// alignment does not apply (css-grid-2 §10.2); with no free space they
    /// are 0.
    /// </summary>
    private static double PlaceInArea(Align align, bool autoStart, bool autoEnd, double space, double outer)
    {
        if (!autoStart && !autoEnd)
        {
            return AlignOffset(align, space, outer);
        }

        var free = Math.Max(0, space - outer);
        return autoStart && autoEnd ? free / 2d : autoStart ? free : 0;
    }

    private static (bool Left, bool Right, bool Top, bool Bottom) AutoMargins(Box.Box item)
    {
        if (item.Kind == BoxKind.AnonymousBlock || item.Style is not { } style)
        {
            return default;
        }

        return (
            style.Get(PropertyId.MarginLeft) is CssKeyword { Name: "auto" },
            style.Get(PropertyId.MarginRight) is CssKeyword { Name: "auto" },
            style.Get(PropertyId.MarginTop) is CssKeyword { Name: "auto" },
            style.Get(PropertyId.MarginBottom) is CssKeyword { Name: "auto" });
    }

    /// <summary>
    /// An item's used margins with <c>auto</c> as 0. Percentages on all four
    /// sides resolve against <paramref name="areaWidth"/>, the grid area's
    /// inline size (css-grid-2 §6.1), or as 0 when it is null.
    /// </summary>
    private Edges ResolveMargins(Box.Box item, double? areaWidth)
    {
        if (item.Kind == BoxKind.AnonymousBlock)
        {
            return Edges.Zero;
        }

        return new Edges(
            BlockLayout.ResolveLength(item.Style, PropertyId.MarginTop, areaWidth ?? 0, _viewport) ?? 0,
            BlockLayout.ResolveLength(item.Style, PropertyId.MarginRight, areaWidth ?? 0, _viewport) ?? 0,
            BlockLayout.ResolveLength(item.Style, PropertyId.MarginBottom, areaWidth ?? 0, _viewport) ?? 0,
            BlockLayout.ResolveLength(item.Style, PropertyId.MarginLeft, areaWidth ?? 0, _viewport) ?? 0);
    }

    private static double AlignOffset(Align align, double cell, double outer) => align switch
    {
        Align.Center => (cell - outer) / 2d,
        Align.End or Align.LastBaseline => cell - outer,
        Align.SafeCenter => Math.Max(0, cell - outer) / 2d,
        Align.SafeEnd => Math.Max(0, cell - outer),
        _ => 0, // Start and Stretch both anchor at the cell start.
    };

    /// <summary>
    /// Max-content inline size of an item: lay it out at an effectively
    /// infinite width and take its rightmost content edge (mirrors
    /// <see cref="Flex.FlexLayout"/>'s shrink-to-fit measurement).
    /// </summary>
    private double MeasureMaxContent(Box.Box item, double? height, SubgridTracks inherited = default)
    {
        const double measureWidth = IntrinsicSizes.ProbeWidth;
        if (item is ImageBox image)
        {
            return _block.ReplacedSize(image, measureWidth).Width;
        }

        // The probe is fixed, so a clean subtree measures the same again. Not
        // probing also keeps the item's final-layout reuse key, which the
        // probe would clear.
        if (height is null && inherited.IsStandalone && !item.SubtreeDirty && item.CachedGridMaxContentWidth is { } cached)
        {
            return cached;
        }

        _block.LayoutItem(item, measureWidth, height, inherited, measure: true);
        var width = UsedContentWidth(item, maxContent: true);
        if (height is null && inherited.IsStandalone)
        {
            item.CachedGridMaxContentWidth = width;
        }

        return width;
    }

    /// <summary>
    /// §12.5.1/§12.7: in a definite grid an auto minimum takes the items'
    /// minimum contributions. The first pass approximates them by the
    /// max-content contributions for intrinsic tracks and by 0 for flexible
    /// ones. A flexible or fit-content track below its max-content
    /// contribution can still need a larger automatic minimum.
    /// </summary>
    private static bool NeedsMinimumContributions(TrackDef[] defs, double[] contrib, double[] sizes, double? available, double gap)
    {
        if (available is { } avail)
        {
            TrackPositions(sizes, defs, gap, out var total);
            if (total > avail + 0.5)
            {
                return true;
            }
        }

        for (var i = 0; i < defs.Length; i++)
        {
            if (!defs[i].Collapsed && defs[i].MaxKind is SizeKind.Fr or SizeKind.FitContent
                && defs[i].MinKind == SizeKind.Auto && contrib[i] > sizes[i])
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Content-box height behind an item's minimum contribution (css-grid-2
    /// §6.6): a fixed height, a specified min-height, 0 for a scroll
    /// container, otherwise its content height.
    /// </summary>
    private double MinimumContentHeight(Box.Box item, double contentHeight, bool explicitHeight)
    {
        var style = item.Style;
        if (explicitHeight || item.Kind == BoxKind.AnonymousBlock || style is null)
        {
            return contentHeight;
        }

        if (style.Get(PropertyId.MinHeight) is not CssKeyword { Name: "auto" })
        {
            // A percentage min-height is cyclic here and resolves against 0.
            var minHeight = BlockLayout.ContentBoxSize(item, BlockLayout.ResolveHeight(style, PropertyId.MinHeight, null, _viewport, allowAuto: true), horizontal: false);
            return Math.Max(0, minHeight ?? 0);
        }

        return style.Get(PropertyId.OverflowY) is CssKeyword { Name: "hidden" or "scroll" or "auto" } ? 0 : contentHeight;
    }

    /// <summary>
    /// Content-box width behind an item's minimum contribution (css-grid-2
    /// §6.6, §12.5.1): a fixed width, a specified min-width, 0 for a scroll
    /// container, otherwise its min-content width.
    /// </summary>
    private double MinimumContentWidth(Box.Box item, double? fixedWidth, double maxContentWidth)
    {
        if (fixedWidth is { } fixedW)
        {
            return fixedW;
        }

        var style = item.Style;
        if (style is null)
        {
            return maxContentWidth;
        }

        if (style.Get(PropertyId.MinWidth) is not CssKeyword { Name: "auto" })
        {
            // A percentage min-width is cyclic here and resolves against 0.
            var minWidth = BlockLayout.ContentBoxSize(item, BlockLayout.ResolveLength(style, PropertyId.MinWidth, null, _viewport), horizontal: true);
            return Math.Max(0, minWidth ?? 0);
        }

        if (style.Get(PropertyId.OverflowX) is CssKeyword { Name: "hidden" or "scroll" or "auto" })
        {
            return 0;
        }

        if (item is ImageBox || Inline.InlineLayout.IsTextEntryInput(item.Element))
        {
            // css-sizing-3 §5.2.2: a replaced element or text input whose width
            // or max-width is a percentage is compressible, so it contributes
            // no minimum.
            return style.Get(PropertyId.Width) is CssPercentage or CssCalc
                || style.Get(PropertyId.MaxWidth) is CssPercentage or CssCalc
                ? 0
                : maxContentWidth;
        }

        _block.LayoutItem(item, 0d, null, subgrid: default, measure: true);
        return Math.Min(maxContentWidth, UsedContentWidth(item));
    }

    /// <summary>
    /// Content height of an item whose <c>height</c> is a percentage (or a
    /// calc() with one) of its grid area, clamped by min/max-height and
    /// converted to the content box per <c>box-sizing</c>. Null when the
    /// height does not depend on the grid area.
    /// </summary>
    private double? PercentageHeight(Box.Box item, double areaHeight)
    {
        var style = item.Style;
        if (BlockLayout.ResolveHeight(style, PropertyId.Height, null, _viewport, allowAuto: true) is not null
            || BlockLayout.ResolveHeight(style, PropertyId.Height, areaHeight, _viewport, allowAuto: true) is not { } height)
        {
            return null;
        }

        if (style?.Get(PropertyId.MaxHeight) is not CssKeyword { Name: "none" }
            && BlockLayout.ResolveHeight(style, PropertyId.MaxHeight, areaHeight, _viewport, allowAuto: true) is { } max)
        {
            height = Math.Min(height, max);
        }

        var min = BlockLayout.ResolveHeight(style, PropertyId.MinHeight, areaHeight, _viewport, allowAuto: true) ?? 0;
        return BlockLayout.ContentBoxSize(item, Math.Max(height, min), horizontal: false);
    }

    private static Align NonStretch(Align align) => align == Align.Stretch ? Align.Start : align;

    /// <summary>
    /// Content width of a measured item, in its own content-box space.
    /// A flex item carries its content on its children's positioned frames,
    /// so read the extent of their margin boxes: centered or end-aligned
    /// children sit far from the start of the measurement box, and that offset
    /// is not content. Any other item reports its content extent.
    /// </summary>
    private static double UsedContentWidth(Box.Box box, bool maxContent = false)
    {
        if (IntrinsicSizes.ContainedWidth(box) is { } contained)
        {
            return contained;
        }

        if (box.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(box.Style))
        {
            double start = double.PositiveInfinity, end = 0;
            foreach (var child in box.Children)
            {
                // Out of flow, so not content; its frame is from the last
                // positioning pass, not this measurement.
                if (child is not TextBox && BlockLayout.IsOutOfFlow(child.Style))
                {
                    continue;
                }

                start = Math.Min(start, child.Frame.X - child.Margin.Left);
                end = Math.Max(end, child.Frame.X + child.Frame.Width + child.Margin.Right);
            }

            return Math.Max(0, end - Math.Max(0, start));
        }

        return IntrinsicSizes.ContentExtent(box, maxContent: maxContent);
    }

    private double ResolveGap(ComputedStyle? style, PropertyId id, double basis)
    {
        if (style is null)
        {
            return 0;
        }

        return style.Get(id) switch
        {
            CssKeyword { Name: "normal" } => 0,
            CssLength len => BlockLayout.ToPx(len, _viewport),
            CssPercentage pct => basis * pct.Value / 100d,
            CssNumber n => n.Value,
            _ => 0,
        };
    }

    private void ResolveBoxModel(Box.Box box)
    {
        // Anonymous items (bare-text wrappers) take initial box-model values;
        // they must not inherit the container's padding/border via style.
        if (box.Kind == BoxKind.AnonymousBlock)
        {
            box.Margin = Edges.Zero;
            box.Padding = Edges.Zero;
            box.Border = Edges.Zero;
            return;
        }

        // Percentage padding is cyclic during intrinsic track sizing. Its
        // basis becomes definite once the grid area's inline size is known.
        box.Padding = BlockLayout.ResolvePadding(box.Style, 0, _viewport);

        box.Border = _block.ResolveBoxBorder(box);

        box.Margin = ResolveMargins(box, null);
    }
}
