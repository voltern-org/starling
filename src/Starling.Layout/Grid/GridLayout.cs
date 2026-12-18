using System.Runtime.InteropServices;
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
/// Out of scope (degrade gracefully): implicit
/// tracks before line 1 (negative resolved indices clamp to 0), and intrinsic
/// parent track contributions from subgrid descendants. <c>fit-content(l)</c> is approximated as
/// <c>min(max-content, l)</c> (no separate min-content floor). Outside an
/// auto minimum in a definite grid, the min-content contribution of an item
/// is approximated by its max-content size.
/// Coordinate convention matches <see cref="BlockLayout"/> / flex: each item's
/// <see cref="Box.Box.Frame"/> is in the container's content-box space.
/// </remarks>
internal sealed class GridLayout
{
    // CSS Grid 2 §5.4: bound expansion before allocating tracks or indexing line names.
    internal const int TrackLimit = 10_000;

    private readonly BlockLayout _block;
    private readonly Size _viewport;

    public GridLayout(BlockLayout block, Size viewport)
    {
        _block = block;
        _viewport = viewport;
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
        var reverseX = vertical ? mode is "vertical-rl" or "sideways-rl" : rtl;
        var reverseY = vertical && (rtl ^ (mode == "sideways-lr"));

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
        var areas = ParseAreas(style?.Get(PropertyId.GridTemplateAreas));
        var columns = style?.Get(vertical ? PropertyId.GridTemplateRows : PropertyId.GridTemplateColumns);
        var rows = style?.Get(vertical ? PropertyId.GridTemplateColumns : PropertyId.GridTemplateRows);
        var colDefs = ParseTrackDefs(columns, availableWidth, availableWidth, columnGap, out var colRepeats);
        var rowDefs = ParseTrackDefs(rows, explicitHeight, explicitHeight, rowGap, out var rowRepeats);

        // grid-template-areas implies that many explicit (auto-sized) tracks.
        if (areas is not null)
        {
            while (colDefs.Count < (vertical ? areas.Rows : areas.Cols))
            {
                colDefs.Add(AutoDef());
            }

            while (rowDefs.Count < (vertical ? areas.Cols : areas.Rows))
            {
                rowDefs.Add(AutoDef());
            }
        }
        var explicitCols = subgrid.Columns?.Count ?? colDefs.Count;
        var explicitRows = subgrid.Rows?.Count ?? rowDefs.Count;

        // --- Per-item placement specs (§8.3/§8.5) ---------------------------
        var colLineNames = ReadLineNames(columns, colRepeats, subgrid.Columns, areas, isRow: vertical);
        var rowLineNames = ReadLineNames(rows, rowRepeats, subgrid.Rows, areas, isRow: !vertical);
        var colSpec = new AxisSpec[n];
        var rowSpec = new AxisSpec[n];
        for (var i = 0; i < n; i++)
        {
            colSpec[i] = ResolveAxisSpec(items[i].Style, explicitCols, colLineNames, isRow: vertical).WithinGridLimit(explicitCols);
            rowSpec[i] = ResolveAxisSpec(items[i].Style, explicitRows, rowLineNames, isRow: !vertical).WithinGridLimit(explicitRows);
        }

        // §8.5 is written for row flow; column flow runs it with the axes
        // swapped, so "rows" below are the flow axis and "columns" the cross axis.
        var (columnFlow, dense) = ReadAutoFlow(style);
        columnFlow ^= vertical;
        var (flowSpec, crossSpec, explicitCross) = columnFlow
            ? (colSpec, rowSpec, explicitRows)
            : (rowSpec, colSpec, explicitCols);

        // Initial cross-axis count: explicit tracks, definite cross-axis
        // placements, and the widest auto-placed span.
        var crossCount = Math.Max(1, explicitCross);
        for (var i = 0; i < n; i++)
        {
            var end = crossSpec[i].Start >= 0 ? crossSpec[i].Start + crossSpec[i].Span : crossSpec[i].Span;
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

        numCols = n == 0 ? explicitCols : Math.Max(numCols, explicitCols);
        numRows = n == 0 ? explicitRows : Math.Max(numRows, explicitRows);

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
        var colTracks = BuildTrackArray(colDefs, numCols, ImplicitDef(style, vertical ? PropertyId.GridAutoRows : PropertyId.GridAutoColumns, availableWidth));
        var rowTracks = BuildTrackArray(rowDefs, numRows, ImplicitDef(style, vertical ? PropertyId.GridAutoColumns : PropertyId.GridAutoRows, explicitHeight));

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
        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            var axes = SubgridAxes(item);
            if (axes.Columns || axes.Rows)
            {
                (subgridItems ??= new (bool, bool)[n])[i] = axes;
            }

            ResolveBoxModel(item, containerWidth);
            pad[i] = (item.Padding.Horizontal + item.Border.Horizontal,
                      item.Padding.Vertical + item.Border.Vertical);
            autoMargin[i] = AutoMargins(item);
            jAlign[i] = ResolveInlineAlign(style, item);
            aAlign[i] = ResolveBlockAlign(style, item);
            if (vertical)
            {
                (jAlign[i], aAlign[i]) = (aAlign[i], jAlign[i]);
            }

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

            // Max-content contribution: an explicit fixed width wins; percent
            // and calc widths (cyclic vs. the track) measure like auto.
            fixedW[i] = FixedWidth(item.Style);
            if (IsVertical(Keyword(item.Style, PropertyId.WritingMode)) && item is not ImageBox
                && !BlockLayout.IsFlexContainer(item.Style) && !BlockLayout.IsGridContainer(item.Style)
                && !Table.TableLayout.IsTable(item))
            {
                var sizes = _block.VerticalIntrinsicInlineSizes(item, containerWidth);
                (verticalInlineSizes ??= new (double Min, double Max)?[n])[i] = sizes;
                var height = BlockLayout.ContentBoxSize(item,
                    BlockLayout.ResolveHeight(item.Style, PropertyId.Height, null, _viewport, allowAuto: true), horizontal: false);
                if (fixedW[i] is { } width && IsBaseline(jAlign[i]))
                {
                    _block.LayoutVerticalItem(item, height ?? sizes.Max, width, containerWidth, measure: true);
                }

                maxContentW[i] = fixedW[i] ?? _block.LayoutVerticalItem(item, height ?? sizes.Max, null, containerWidth, measure: true);
            }
            else
            {
                maxContentW[i] = fixedW[i] ?? MeasureMaxContent(item, null);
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

            DistributeContent(colX, colTracks, availableWidth, totalWidth, Keyword(style, horizontalContent));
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
            var availInline = Math.Max(0, cellW - pad[i].H - item.Margin.Horizontal);

            // §6.6: stretch applies only when the item's width is auto and
            // neither inline margin is auto; otherwise the item takes its
            // fit-content size.
            var explicitW = BlockLayout.ContentBoxSize(item, BlockLayout.ResolveLength(item.Style, PropertyId.Width, cellW, _viewport, allowAuto: true), horizontal: true);
            var inlineAutoMargin = autoMargin[i].Left || autoMargin[i].Right;
            if (subgridItems?[i].Columns == true)
            {
                inline[i] = availInline;
                effJ[i] = Align.Stretch;
            }
            else if (explicitW is { } w)
            {
                inline[i] = w;
                effJ[i] = jAlign[i] == Align.Stretch ? Align.Start : jAlign[i];
            }
            else if (jAlign[i] == Align.Stretch && !inlineAutoMargin)
            {
                inline[i] = availInline;
                effJ[i] = Align.Stretch;
            }
            else
            {
                inline[i] = Math.Min(maxContentW[i], availInline);
                effJ[i] = NonStretch(jAlign[i]);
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
            ParentTrackSpan? columns = axes.Columns ? new ParentTrackSpan(colX, colSizes, p.Col, p.ColSpan) { LineNames = colLineNames } : null;
            ParentTrackSpan? rows = axes.Rows && rowPositions is not null && rowLengths is not null
                ? new ParentTrackSpan(rowPositions, rowLengths, p.Row, p.RowSpan) { LineNames = rowLineNames } : null;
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
            var explicitH = BlockLayout.ContentBoxSize(item, BlockLayout.ResolveHeight(item.Style, PropertyId.Height, null, _viewport, allowAuto: true), horizontal: false);
            if (subgridItems?[i].Rows != true && explicitH is { } h)
            {
                blockContent[i] = h;
                hasExplicitH[i] = true;
            }
            else if (verticalInlineSizes?[i] is { } sizes)
            {
                blockContent[i] = sizes.Max;
            }
            else
            {
                var content = _block.LayoutItem(item, inline[i], null, ParentTracks(i, null, null), measure: true);
                blockContent[i] = _block.TransferredHeight(item, inline[i], null, content) ?? content;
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

            DistributeContent(rowY, rowTracks, explicitHeight, totalHeight, Keyword(style, verticalContent));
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
            areaHeight[i] = subgridItems?[i].Rows == true ? null : PercentageHeight(items[i], SpanExtent(rowY, rowSizes, p.Row, p.RowSpan));
            if (areaHeight[i] is { } h && fixedW[i] is null)
            {
                var measured = verticalInlineSizes?[i] is not null
                    ? _block.LayoutVerticalItem(items[i], h, null, containerWidth, measure: true)
                    : MeasureMaxContent(items[i], h);
                columnsChanged |= measured != maxContentW[i];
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
            var contentW = effJ[i] == Align.Stretch ? Math.Max(0, cellW - pad[i].H - margin.Horizontal) : inline[i];
            // In rows sized as if empty, a stretched item spanning an auto
            // row keeps its content-based minimum height (css-grid-2 §6.6).
            var contentH = areaHeight[i]
                ?? (effA[i] == Align.Stretch
                    ? Math.Max(emptyRows && SpansAutoMin(rowTracks, p.Row, p.RowSpan) ? blockContent[i] : 0, cellH - pad[i].V - margin.Vertical)
                    : blockContent[i]);
            if (verticalInlineSizes?[i] is { } sizes)
            {
                if (areaHeight[i] is null && !hasExplicitH[i] && effA[i] != Align.Stretch)
                {
                    var availableHeight = Math.Max(0, cellH - pad[i].V - margin.Vertical);
                    contentH = Math.Min(sizes.Max, Math.Max(sizes.Min, availableHeight));
                }

                if (effJ[i] != Align.Stretch
                    && BlockLayout.ResolveLength(item.Style, PropertyId.Width, cellW, _viewport, allowAuto: true) is null)
                {
                    contentW = _block.LayoutVerticalItem(item, contentH, null, cellW, measure: true);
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
            new PositioningAxis(colX, colSizes, colLineNames, explicitCols, reverseX, IsRow: vertical),
            new PositioningAxis(rowY, rowSizes, rowLineNames, explicitRows, reverseY, IsRow: !vertical),
            intrinsicWidth);
        return explicitHeight ?? totalHeight;
    }

    internal sealed record PositioningTracks(PositioningAxis Horizontal, PositioningAxis Vertical, double? IntrinsicWidth)
    {
        public Rect ContainingArea(ComputedStyle? childStyle, Rect paddingBox, Edges padding)
        {
            var (left, right) = Horizontal.ResolveEdges(childStyle, paddingBox.Width, padding.Left, padding.Right);
            var (top, bottom) = Vertical.ResolveEdges(childStyle, paddingBox.Height, padding.Top, padding.Bottom);
            return new Rect(paddingBox.X + left, paddingBox.Y + top, right - left, bottom - top);
        }
    }

    internal readonly record struct PositioningAxis(
        double[] Positions, double[] Sizes, GridLineNames? Names, int ExplicitTracks, bool Reversed, bool IsRow)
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
            var logicalStart = start is { } s ? contentOffset + StartEdge(s) : 0;
            var logicalEnd = end is { } e ? contentOffset + EndEdge(e) : extent;
            logicalEnd = Math.Max(logicalStart, logicalEnd);
            return Reversed ? (extent - logicalEnd, extent - logicalStart) : (logicalStart, logicalEnd);
        }

        private int LineIndex(int number) => number > 0 ? number - 1 : ExplicitTracks + 1 + number;

        private bool HasLine(int? line) => Positions.Length > 0 && line >= 0 && line <= Positions.Length;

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

    /// <summary>One axis of an item's placement: 0-based start line (-1 = auto) and span.</summary>
    private struct AxisSpec
    {
        public int Start;
        public int Span;

        public readonly AxisSpec WithinGridLimit(int explicitTracks)
        {
            // CSS Grid §5.4 allows a finite implicit grid. Keep every
            // explicit track and at least 10,000 tracks on this axis.
            var limit = Math.Max(TrackLimit, explicitTracks);
            if (Start >= limit)
            {
                return new AxisSpec { Start = limit - 1, Span = 1 };
            }

            return new AxisSpec { Start = Start, Span = Math.Min(Span, limit - Math.Max(0, Start)) };
        }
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
    private static AxisSpec ResolveAxisSpec(ComputedStyle? style, int explicitTracks, GridLineNames? names, bool isRow)
    {
        Classify(style?.Get(isRow ? PropertyId.GridRowStart : PropertyId.GridColumnStart), names, explicitTracks, isStart: true, out var sk, out var sn, out var startName);
        Classify(style?.Get(isRow ? PropertyId.GridRowEnd : PropertyId.GridColumnEnd), names, explicitTracks, isStart: false, out var ek, out var en, out var endName);

        // Resolve a 1-based (possibly negative) line number to a 0-based index;
        // negative lines count from the end of the explicit grid. Indices
        // before line 1 clamp to 0 (no leading implicit tracks).
        int L(int lineNumber)
        {
            var idx = lineNumber > 0 ? lineNumber - 1 : explicitTracks + 1 + lineNumber;
            return idx < 0 ? 0 : idx;
        }

        if (sk == LineKind.Line && ek == LineKind.Line)
        {
            var start = L(sn);
            var end = L(en);
            return new AxisSpec { Start = Math.Min(start, end), Span = Math.Max(1, Math.Abs(end - start)) };
        }
        if (sk == LineKind.Line && ek == LineKind.Span)
        {
            var start = L(sn);
            var span = endName is null ? en : GridLineNames.FindSpanEdge(names, endName, en, start, explicitTracks, forward: true) - start;
            return new AxisSpec { Start = start, Span = Math.Max(1, span) };
        }

        if (sk == LineKind.Line)
        {
            return new AxisSpec { Start = L(sn), Span = 1 };
        }

        if (sk == LineKind.Span && ek == LineKind.Line)
        {
            var b = L(en);
            var a = startName is null ? b - sn : GridLineNames.FindSpanEdge(names, startName, sn, b, explicitTracks, forward: false);
            if (a < 0)
            {
                a = 0;
            }

            return new AxisSpec { Start = a, Span = Math.Max(1, b - a) };
        }
        if (ek == LineKind.Line)
        {
            var b = L(en);
            var a = b > 0 ? b - 1 : 0;
            return new AxisSpec { Start = a, Span = 1 };
        }
        if (sk == LineKind.Span)
        {
            return new AxisSpec { Start = -1, Span = startName is null ? sn : 1 };
        }

        if (ek == LineKind.Span)
        {
            return new AxisSpec { Start = -1, Span = endName is null ? en : 1 };
        }

        return new AxisSpec { Start = -1, Span = 1 };
    }

    private static GridLineNames? ReadLineNames(CssValue? template, int autoRepeats, ParentTrackSpan? parent, AreaMap? areas, bool isRow)
    {
        var names = GridLineNames.FromTemplate(template, autoRepeats, parent);
        if (areas is not null)
        {
            names ??= new GridLineNames();
            foreach (var (name, area) in areas.Areas)
            {
                names.Add(name + "-start", (isRow ? area.R0 : area.C0) + 1);
                names.Add(name + "-end", (isRow ? area.R1 : area.C1) + 2);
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
            if (colSpec[i].Start < 0 || rowSpec[i].Start < 0)
            {
                continue;
            }

            Mark(i, rowSpec[i].Start, Math.Max(1, rowSpec[i].Span), colSpec[i].Start, Math.Max(1, colSpec[i].Span));
        }

        // Step 2: items locked to a row take the first free columns, past
        // earlier items of this step in that row unless dense. Fresh columns
        // past the grid are free, so the search always ends.
        Dictionary<int, int>? rowCursor = null;
        for (var i = 0; i < n; i++)
        {
            if (placed[i] || rowSpec[i].Start < 0)
            {
                continue;
            }

            rowCursor ??= new Dictionary<int, int>();
            var r = rowSpec[i].Start;
            var rs = Math.Max(1, rowSpec[i].Span);
            var cs = Math.Max(1, colSpec[i].Span);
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

            var rs = Math.Max(1, rowSpec[i].Span);
            var cs = Math.Max(1, colSpec[i].Span);
            if (colSpec[i].Start >= 0)
            {
                // Definite column: move down a row if the cursor already passed
                // it, then down to the first row whose cells are free.
                var c = colSpec[i].Start;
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
                    for (var c = startC; c + cs <= cols; c++)
                    {
                        if (Fits(r, rs, c, cs)) { found = c; break; }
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
    // grid-template-areas (css-grid-1 §7.3)
    // ====================================================================

    private readonly record struct AreaRect(int R0, int R1, int C0, int C1, int CellCount);

    private sealed class AreaMap
    {
        public readonly Dictionary<string, AreaRect> Areas = new(StringComparer.Ordinal);
        public int Rows;
        public int Cols;
    }

    /// <summary>
    /// Parse grid-template-areas strings into named rectangles. If any name's
    /// cells do not form a filled rectangle the whole declaration is invalid
    /// (§7.3) and null is returned (no named areas).
    /// </summary>
    private static AreaMap? ParseAreas(CssValue? value)
    {
        AreaMap? map = null;
        if (value is CssString single)
        {
            map = new AreaMap();
            AddRow(map, single.Value);
        }
        else if (value is CssValueList list)
        {
            for (var i = 0; i < list.Values.Count; i++)
            {
                if (list.Values[i] is CssString row)
                {
                    AddRow(map ??= new AreaMap(), row.Value);
                }
            }
        }

        if (map is null || map.Cols == 0)
        {
            return null;
        }

        // A name's cell count must fill its bounding box.
        foreach (var rect in map.Areas.Values)
        {
            if (rect.CellCount != (rect.R1 - rect.R0 + 1) * (rect.C1 - rect.C0 + 1))
            {
                return null;
            }
        }
        return map;

        static void AddRow(AreaMap map, ReadOnlySpan<char> text)
        {
            var names = map.Areas.GetAlternateLookup<ReadOnlySpan<char>>();
            var row = map.Rows++;
            var column = 0;
            // An empty separator set splits on Unicode whitespace.
            foreach (var range in text.SplitAny(ReadOnlySpan<char>.Empty))
            {
                var name = text[range];
                if (name.IsEmpty)
                {
                    continue;
                }

                if (name[0] != '.')
                {
                    ref var rect = ref CollectionsMarshal.GetValueRefOrAddDefault(names, name, out var exists);
                    rect = exists
                        ? new AreaRect(rect.R0, row, Math.Min(rect.C0, column), Math.Max(rect.C1, column), rect.CellCount + 1)
                        : new AreaRect(row, row, column, column, 1);
                }
                column++;
            }
            map.Cols = Math.Max(map.Cols, column);
        }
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
    /// symbolic calc() resolve here against <paramref name="percentBasis"/>.
    /// An auto-fill/auto-fit repeat() expands to a count derived from the
    /// definite <paramref name="autoRepeatAvailable"/> size including gaps.
    /// </summary>
    private List<TrackDef> ParseTrackDefs(CssValue? value, double? percentBasis, double? autoRepeatAvailable, double gap, out int autoRepeats)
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
        AppendTrackDefs(value, defs, percentBasis, ref repeatAt, ref repeatBody, ref autoFit);

        if (repeatBody is { Count: > 0 })
        {
            var count = AutoRepeatCount(defs, repeatBody, autoRepeatAvailable, gap);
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

    /// <summary>Resolve a definite track size to pixels (percentages against the basis; symbolic calc() too).</summary>
    private double? ResolvePx(CssValue value, double? basis) => value switch
    {
        CssLength len => BlockLayout.ToPx(len, _viewport),
        CssPercentage pct => basis is { } b ? b * pct.Value / 100d : null,
        CssNumber n => n.Value,
        CssCalc calc => BlockLayout.ResolveCalcPx(calc, basis, _viewport),
        _ => null,
    };

    /// <summary>
    /// repeat(auto-fill|auto-fit) count (§7.2.3.2): the largest number of body
    /// copies that fits the definite available size, gaps included; minimum 1.
    /// </summary>
    private static int AutoRepeatCount(List<TrackDef> others, List<TrackDef> body, double? available, double gap)
    {
        if (available is not { } avail)
        {
            return 1;
        }

        double bodySum = 0;
        for (var i = 0; i < body.Count; i++)
        {
            var d = DefiniteSize(body[i]);
            if (d < 0)
            {
                return 1; // auto-repeat tracks must have definite sizes
            }

            bodySum += d;
        }
        var k = body.Count;
        var denom = bodySum + gap * k;
        if (denom <= 0)
        {
            return 1;
        }

        double otherSum = 0;
        for (var i = 0; i < others.Count; i++)
        {
            var d = DefiniteSize(others[i]);
            if (d > 0)
            {
                otherSum += d;
            }
        }
        var numer = avail - otherSum - gap * (others.Count - 1);
        return (int)Math.Clamp(Math.Floor(numer / denom + 1e-9), 1, TrackLimit);
    }

    private static double DefiniteSize(TrackDef def)
    {
        if (def.MaxKind is SizeKind.Px or SizeKind.FitContent)
        {
            return def.Max;
        }

        if (def.MinKind == SizeKind.Px)
        {
            return def.Min;
        }

        return -1;
    }

    private static TrackDef[] BuildTrackArray(List<TrackDef> explicitDefs, int count, TrackDef implicitDef)
    {
        var tracks = new TrackDef[count];
        var e = Math.Min(explicitDefs.Count, count);
        for (var i = 0; i < e; i++)
        {
            tracks[i] = explicitDefs[i];
        }

        for (var i = e; i < count; i++)
        {
            tracks[i] = implicitDef;
        }

        return tracks;
    }

    private TrackDef ImplicitDef(ComputedStyle? style, PropertyId id, double? basis)
    {
        var value = style?.Get(id);
        if (value is CssValueList list && list.Values.Count > 0)
        {
            value = list.Values[0]; // grid-auto-* lists cycle; use the first size
        }

        return value is not null && TryParseTrackDef(value, basis, out var def) ? def : AutoDef();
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
                limit = baseSize;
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

    /// <summary>The base size <see cref="SizeTracks"/> gives a track without a flexible maximum.</summary>
    private static double InflexibleBase(TrackDef d, double contrib, double? autoMinContrib)
    {
        if (d.MaxKind == SizeKind.FitContent)
        {
            // fit-content(l) ≈ min(max-content, l).
            return Math.Min(contrib, d.Max);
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
    private static void DistributeContent(double[] pos, TrackDef[] defs, double? available, double total, string? keyword)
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

        var free = size - total;
        var share = free > 0 ? free : 0;
        var (offset, between) = keyword switch
        {
            "center" => (free / 2, 0d),
            "end" or "flex-end" or "right" => (free, 0d),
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

        return pos[last] + sizes[last] - pos[start];
    }

    // ====================================================================
    // Alignment, measurement, box model (unchanged behavior)
    // ====================================================================

    /// <summary>Self-alignment of a grid item along one axis.</summary>
    private enum Align { Stretch, Start, Center, End, FirstBaseline, LastBaseline }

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

    /// <summary>
    /// Inline-axis (column) alignment: <c>justify-self</c> falls back to the
    /// container's <c>justify-items</c> when <c>auto</c>. The grid initial
    /// <c>legacy</c>/<c>normal</c> behaves as <c>stretch</c>, or as
    /// <c>start</c> for a replaced item with a natural size (css-grid-2 §6.2).
    /// </summary>
    private static Align ResolveInlineAlign(ComputedStyle? container, Box.Box item)
    {
        var self = Keyword(item.Style, PropertyId.JustifySelf);
        if (self is null or "auto")
        {
            self = Keyword(container, PropertyId.JustifyItems);
        }

        if (self is null or "normal" or "legacy" && HasNaturalSize(item))
        {
            return Align.Start;
        }

        return MapAlign(self);
    }

    /// <summary>
    /// Block-axis (row) alignment: <c>align-self</c> falls back to the
    /// container's <c>align-items</c> when <c>auto</c>. The grid initial
    /// <c>normal</c> behaves as <c>stretch</c>, or as <c>start</c> for an item
    /// with a preferred aspect ratio (css-align-3 §6.1) or a replaced item
    /// with a natural size (css-grid-2 §6.2).
    /// </summary>
    private static Align ResolveBlockAlign(ComputedStyle? container, Box.Box item)
    {
        var self = Keyword(item.Style, PropertyId.AlignSelf);
        if (self is null or "auto")
        {
            self = Keyword(container, PropertyId.AlignItems);
        }

        if (self is null or "normal"
            && (IntrinsicSizes.TryGetPreferredRatio(item.Style, out _) || HasNaturalSize(item)))
        {
            return Align.Start;
        }

        return MapAlign(self);
    }

    private static bool HasNaturalSize(Box.Box item)
        => item is ImageBox { Natural: NaturalDimensions.Size };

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

    private static Align MapAlign(string? keyword) => keyword switch
    {
        "center" => Align.Center,
        "start" or "flex-start" or "self-start" or "left" => Align.Start,
        "end" or "flex-end" or "self-end" or "right" => Align.End,
        "baseline" or "first baseline" => Align.FirstBaseline,
        "last baseline" => Align.LastBaseline,
        _ => Align.Stretch,
    };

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
        _ => 0, // Start and Stretch both anchor at the cell start.
    };

    /// <summary>An item's definite fixed width (lengths/numbers only; percent and calc measure like auto).</summary>
    private double? FixedWidth(ComputedStyle? style) => style?.Get(PropertyId.Width) switch
    {
        CssLength len => BlockLayout.ToPx(len, _viewport),
        CssNumber n => n.Value,
        _ => null,
    };

    /// <summary>
    /// Max-content inline size of an item: lay it out at an effectively
    /// infinite width and take its rightmost content edge (mirrors
    /// <see cref="Flex.FlexLayout"/>'s shrink-to-fit measurement).
    /// </summary>
    private double MeasureMaxContent(Box.Box item, double? height)
    {
        const double measureWidth = 1_000_000d;
        if (item is ImageBox image)
        {
            return _block.ReplacedSize(image, measureWidth).Width;
        }

        // The probe is fixed, so a clean subtree measures the same again. Not
        // probing also keeps the item's final-layout reuse key, which the
        // probe would clear.
        if (height is null && !item.SubtreeDirty && item.CachedGridMaxContentWidth is { } cached)
        {
            return cached;
        }

        _block.LayoutItem(item, measureWidth, height, subgrid: default, measure: true);
        var width = UsedContentWidth(item, maxContent: true);
        if (height is null)
        {
            item.CachedGridMaxContentWidth = width;
        }

        return width;
    }

    /// <summary>
    /// §12.5.1/§12.7: in a definite grid an auto minimum takes the items'
    /// minimum contributions. The first pass approximates them by the
    /// max-content contributions for intrinsic tracks and by 0 for flexible
    /// ones. That pass is exact unless the tracks overflow the grid or a
    /// flexible track ends up below an item's max-content contribution, so
    /// only then are the minimums measured.
    /// </summary>
    private static bool NeedsMinimumContributions(TrackDef[] defs, double[] contrib, double[] sizes, double? available, double gap)
    {
        if (available is not { } avail)
        {
            return false;
        }

        TrackPositions(sizes, defs, gap, out var total);
        if (total > avail + 0.5)
        {
            return true;
        }

        for (var i = 0; i < defs.Length; i++)
        {
            if (!defs[i].Collapsed && defs[i].MaxKind == SizeKind.Fr && defs[i].MinKind == SizeKind.Auto && contrib[i] > sizes[i] + 0.5)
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
        if (item.Kind == BoxKind.AnonymousBlock || style is null)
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

    private void ResolveBoxModel(Box.Box box, double containerWidth)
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

        var basis = IntrinsicSizes.PercentageBasis(containerWidth);
        box.Padding = BlockLayout.ResolvePadding(box.Style, basis, _viewport);

        box.Border = _block.ResolveBoxBorder(box);

        box.Margin = ResolveMargins(box, null);
    }
}
