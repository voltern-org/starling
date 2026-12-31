// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Globalization;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Tree;

namespace Starling.Layout.Table;

/// <summary>
/// CSS 2.1 §17 table formatting with separated or collapsed borders. The
/// fixed or automatic algorithm sizes columns. Cells can span rows within
/// a row group and columns across the grid. Captions stack above the grid.
/// </summary>
/// <remarks>
/// Frames follow the box tree convention: a row group is placed in the
/// table's content box, a row in its group, and a cell in its row. Row groups
/// and rows take no margin, border or padding.
/// </remarks>
internal sealed partial class TableLayout(BlockLayout block, Size viewport)
{
    // One block layout pass shares cell assignments and border winners across
    // intrinsic measurement and final layout. Row heights depend on the width.
    private readonly Dictionary<Box.Box, Structure> _structures = [];

    private Structure GetStructure(Box.Box table)
    {
        if (!_structures.TryGetValue(table, out var structure))
        {
            structure = Build(table, viewport);
            _structures.Add(table, structure);
        }

        return structure;
    }

    internal static bool IsTable(Box.Box box) => TableBoxes.IsTable(TableBoxes.Display(box));

    private static bool IsRightToLeft(Box.Box table) => table.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };

    private static Rect Mirror(Rect frame, double width) => frame with { X = width - frame.X - frame.Width };

    internal static bool UsesCollapsedBorders(ComputedStyle? style)
        => style?.Get(PropertyId.BorderCollapse) is CssKeyword { Name: "collapse" }
            && style.Get(PropertyId.Display) is CssKeyword { Name: "table" or "inline-table" };

    private sealed record Cell(Box.Box Box, int Column, int Span, int RowSpan)
    {
        public Edges? CollapsedEdges { get; set; }
        public double ContentHeight { get; set; }
        public double MinimumHeight { get; set; }
        public double? Baseline { get; set; }
    }

    private sealed record Row(Box.Box Box, List<Cell> Cells)
    {
        public double Height { get; set; }
        public double Baseline { get; set; }
    }

    /// <summary>A row group, or a run of rows directly in the table when
    /// <see cref="Box"/> is null.</summary>
    private sealed record Group(Box.Box? Box, List<Row> Rows, bool IsBody = true);

    /// <summary>Row groups in display order: the header first and the footer
    /// last (CSS 2.1 §17.2).</summary>
    private sealed record Structure(List<Box.Box> Captions, List<Group> Groups, int ColumnCount)
    {
        public BorderGrid? Borders { get; set; }
    }

    private enum ColumnKind { Auto, Fixed, Percent }

    private sealed record ColumnSizes(double[] Min, double[] Max, double?[] Fixed, double?[] Percent)
    {
        public ColumnKind Kind(int column) => Percent[column] is not null ? ColumnKind.Percent
            : Fixed[column] is not null ? ColumnKind.Fixed : ColumnKind.Auto;
    }

    /// <summary>
    /// The minimum and maximum content-box widths of <paramref name="table"/>:
    /// its columns and the border spacing around them.
    /// </summary>
    internal (double Min, double Max) ContentWidths(Box.Box table)
    {
        var structure = GetStructure(table);
        var hs = Spacing(table).Horizontal;
        var spacing = structure.ColumnCount > 0 ? (structure.ColumnCount + 1) * hs : 0;
        if (UsesFixedLayout(table))
        {
            var sum = FixedColumns(structure, 0, hs).Sum() + spacing;
            return (sum, sum);
        }

        var sizes = MeasureColumns(structure, hs);
        var min = sizes.Min.Sum();
        var max = sizes.Max.Sum();
        var percentTotal = 0d;
        var otherMax = 0d;
        for (var c = 0; c < structure.ColumnCount; c++)
        {
            if (sizes.Percent[c] is { } percent && percent > 0)
            {
                percentTotal += percent;
                max = Math.Max(max, sizes.Max[c] * 100 / percent);
            }
            else
            {
                otherMax += sizes.Max[c];
            }
        }

        // The other columns take what the percentages leave.
        if (percentTotal is > 0 and < 100)
        {
            max = Math.Max(max, otherMax * 100 / (100 - percentTotal));
        }

        return (min + spacing, Math.Max(min, max) + spacing);
    }

    internal double WidthIncludingCaptions(Box.Box table, double contentWidth)
    {
        var width = contentWidth + table.Padding.Horizontal + table.Border.Horizontal;
        foreach (var caption in GetStructure(table).Captions)
        {
            block.ResolveBoxModel(caption, contentWidth);
            var edges = caption.Margin.Horizontal + caption.Border.Horizontal + caption.Padding.Horizontal;
            width = Math.Max(width, block.ContentWidth(caption, contentWidth) + edges);
        }

        return width;
    }

    private static bool BelowGrid(Box.Box caption) => caption.Style?.Get(PropertyId.CaptionSide) is CssKeyword { Name: "bottom" };

    internal static Rect GridBorderBox(Box.Box table, Rect bounds)
    {
        foreach (var child in table.Children)
        {
            if (TableBoxes.Display(child) == "table-caption" && !BlockLayout.IsOutOfFlow(child.Style))
            {
                var extent = child.Frame.Height + child.Margin.Vertical;
                bounds = bounds with { Y = bounds.Y + (BelowGrid(child) ? 0 : extent), Height = bounds.Height - extent };
            }
        }

        return bounds with { Height = Math.Max(0, bounds.Height) };
    }

    /// <summary>
    /// Lays out the captions and the grid of <paramref name="table"/> at the
    /// content-box <paramref name="width"/> and returns the content height.
    /// </summary>
    internal double Layout(Box.Box table, double width, double? specifiedHeight, bool measure)
    {
        var structure = GetStructure(table);
        var (hs, vs) = Spacing(table);
        var count = structure.ColumnCount;
        var available = Math.Max(0, width - ((count + 1) * hs));
        var widths = UsesFixedLayout(table) ? FixedColumns(structure, available, hs) : AutoColumns(structure, available, hs);

        // Distance from the table's inline-start edge to each column.
        var rightToLeft = IsRightToLeft(table);
        var x = new double[count + 1];
        for (var c = 0; c < count; c++)
        {
            x[c + 1] = x[c] + widths[c] + hs;
        }

        var gridWidth = count > 0 ? x[count] - hs : 0;
        var y = LayoutCaptions(below: false, 0);

        if (structure.Groups.Exists(static group => group.Rows.Count > 0))
        {
            y += vs;
        }

        var gridTop = y;
        foreach (var group in structure.Groups)
        {
            foreach (var row in group.Rows)
            {
                MeasureRow(row, x, hs, available, rightToLeft, measure);
            }

            SizeRowSpans(group.Rows, vs);
        }

        DistributeHeight(structure, specifiedHeight, vs);
        var tableHasHeight = specifiedHeight.HasValue;
        foreach (var group in structure.Groups)
        {
            var top = y;
            for (var i = 0; i < group.Rows.Count; i++)
            {
                var row = group.Rows[i];
                var height = row.Height;
                AlignCells(group.Rows, i, vs, tableHasHeight, measure);
                ClearEdges(row.Box);
                row.Box.Frame = group.Box is null
                    ? new Rect(hs, y, gridWidth, height)
                    : new Rect(0, y - top, gridWidth, height);
                y += height + vs;
            }

            if (group.Box is { } groupBox)
            {
                ClearEdges(groupBox);
                groupBox.Frame = new Rect(hs, top, gridWidth, group.Rows.Count > 0 ? y - vs - top : 0);
            }
        }

        PlaceColumns(table, x, hs, gridTop, Math.Max(0, y - vs - gridTop), count, rightToLeft);
        table.TableBorders = structure.Borders?.Segments(structure, x, gridTop);
        return LayoutCaptions(below: true, y);

        double LayoutCaptions(bool below, double cursor)
        {
            foreach (var caption in structure.Captions)
            {
                if (BelowGrid(caption) != below)
                {
                    continue;
                }

                block.ResolveBoxModel(caption, width);
                var content = block.ContentWidth(caption, width);
                var height = block.LayoutAtWidth(caption, content, block.ClampedHeight(caption, null), null, measure, reuseHeight: false, floats: null);
                // Captions sit outside the grid's padding and border.
                var offset = below ? table.Padding.Bottom + table.Border.Bottom : -table.Padding.Top - table.Border.Top;
                caption.Frame = new Rect(caption.Margin.Left - table.Border.Left - table.Padding.Left,
                    cursor + caption.Margin.Top + offset, content + caption.Padding.Horizontal + caption.Border.Horizontal, height);
                cursor += height + caption.Margin.Vertical;
            }

            return cursor;
        }
    }

    /// <summary>
    /// CSS Tables 3 §3.8: a column box spans its grid columns from the top
    /// of the first row to the bottom of the last, without border spacing,
    /// and a column group box spans its columns. <paramref name="x"/> holds
    /// the inline-start offset of each column.
    /// </summary>
    private static void PlaceColumns(Box.Box table, double[] x, double hs, double top, double height, int count, bool rightToLeft)
    {
        foreach (var (box, first, end, groupStart) in ColumnRanges(table))
        {
            ClearEdges(box);
            var area = Area(first, end);
            if (groupStart is { } start)
            {
                box.Frame = area with { X = area.X - Area(start, start).X, Y = 0 };
                continue;
            }

            box.Frame = rightToLeft ? Mirror(area, x[^1] + hs) : area;
            if (rightToLeft && TableBoxes.Display(box) == "table-column-group")
            {
                foreach (var column in box.Children)
                {
                    if (TableBoxes.Display(column) == "table-column")
                    {
                        column.Frame = Mirror(column.Frame, area.Width);
                    }
                }
            }
        }

        Rect Area(int first, int end)
        {
            first = Math.Min(first, count);
            end = Math.Min(end, count);
            return end > first
                ? new Rect(hs + x[first], top, x[end] - x[first] - hs, height)
                : new Rect(hs + x[first], top, 0, 0);
        }
    }

    private static IEnumerable<(Box.Box Box, int First, int End, int? GroupStart)> ColumnRanges(Box.Box table)
    {
        var next = 0;
        foreach (var child in table.Children)
        {
            var first = next;
            switch (TableBoxes.Display(child))
            {
                case "table-column":
                    next += Span(child);
                    yield return (child, first, next, null);
                    break;
                case "table-column-group":
                    foreach (var column in child.Children)
                    {
                        if (TableBoxes.Display(column) == "table-column")
                        {
                            var start = next;
                            next += Span(column);
                            yield return (column, start, next, first);
                        }
                    }

                    if (next == first)
                    {
                        next += Span(child);
                    }

                    yield return (child, first, next, null);
                    break;
            }
        }
    }

    /// <summary>The HTML <c>span</c> attribute of a column or column group.</summary>
    private static int Span(Box.Box box)
        => int.TryParse(box.Element?.GetAttribute("span"), NumberStyles.None, CultureInfo.InvariantCulture, out var span) && span > 0
            ? Math.Min(span, 1000)
            : 1;

    /// <summary>
    /// Measures the cells in their columns and sets the row's minimum height
    /// before distributing the height of spanning cells (CSS 2.1 §17.5.3).
    /// </summary>
    private void MeasureRow(Row row, double[] x, double hs, double available, bool rightToLeft, bool measure)
    {
        row.Baseline = 0;
        row.Height = BlockLayout.ResolveHeight(row.Box.Style, PropertyId.Height, null, viewport, allowAuto: true) ?? 0;
        foreach (var entry in row.Cells)
        {
            var cell = entry.Box;
            var cellWidth = x[entry.Column + entry.Span] - x[entry.Column] - hs;
            ResolveCellEdges(entry, available);
            var inner = Math.Max(0, cellWidth - cell.Padding.Horizontal - cell.Border.Horizontal);
            entry.ContentHeight = block.LayoutItem(cell, inner, null, subgrid: default, measure);
            var specified = BlockLayout.ContentBoxSize(
                cell, BlockLayout.ResolveHeight(cell.Style, PropertyId.Height, null, viewport, allowAuto: true), horizontal: false) ?? 0;
            entry.MinimumHeight = Math.Max(entry.ContentHeight, specified) + cell.Padding.Vertical + cell.Border.Vertical;
            var left = rightToLeft ? x[^1] - x[entry.Column + entry.Span] : x[entry.Column];
            cell.Frame = new Rect(left, 0, cellWidth, 0);
            if (IsBaselineAligned(cell))
            {
                entry.Baseline = cell.Border.Top + cell.Padding.Top + (FirstBaseline(cell) ?? entry.ContentHeight);
                row.Baseline = Math.Max(row.Baseline, entry.Baseline.Value);
            }
        }

        // Baseline-aligned cells share the first row's baseline. The rest of
        // a spanning cell's minimum height is distributed over all its rows.
        foreach (var entry in row.Cells)
        {
            if (entry.Baseline is { } baseline)
            {
                var cell = entry.Box;
                entry.MinimumHeight = Math.Max(entry.MinimumHeight,
                    row.Baseline - baseline + entry.ContentHeight + cell.Padding.Vertical + cell.Border.Vertical);
            }

            row.Height = Math.Max(row.Height, entry.RowSpan == 1 ? entry.MinimumHeight : row.Baseline);
        }
    }

    private static double SpanHeight(List<Row> rows, int start, int span, double spacing)
    {
        var height = (span - 1) * spacing;
        for (var i = start; i < start + span; i++)
        {
            height += rows[i].Height;
        }

        return height;
    }

    private void SizeRowSpans(List<Row> rows, double spacing)
    {
        List<(int Start, Cell Cell)>? spanning = null;
        for (var i = 0; i < rows.Count; i++)
        {
            foreach (var cell in rows[i].Cells)
            {
                if (cell.RowSpan > 1)
                {
                    (spanning ??= []).Add((i, cell));
                }
            }
        }

        if (spanning is null)
        {
            return;
        }

        // Equal spans must keep their original row and column order.
        spanning.Sort(static (left, right) =>
        {
            var bySpan = left.Cell.RowSpan.CompareTo(right.Cell.RowSpan);
            if (bySpan != 0)
            {
                return bySpan;
            }
            var byRow = left.Start.CompareTo(right.Start);
            return byRow != 0 ? byRow : left.Cell.Column.CompareTo(right.Cell.Column);
        });
        Span<double> tracks = rows.Count <= 64 ? stackalloc double[3 * rows.Count] : new double[3 * rows.Count];
        foreach (var (start, cell) in spanning)
        {
            var height = SpanHeight(rows, start, cell.RowSpan, spacing);
            var extra = cell.MinimumHeight - height;
            if (extra <= 0)
            {
                continue;
            }

            var target = Math.Max(0, cell.MinimumHeight - (cell.RowSpan - 1) * spacing);
            DistributeRows(rows, start, cell.RowSpan, tracks, target, HeightMode.Span);
        }
    }

    private void AlignCells(List<Row> rows, int index, double spacing, bool tableHasHeight, bool measure)
    {
        var row = rows[index];
        foreach (var entry in row.Cells)
        {
            var cell = entry.Box;
            var height = SpanHeight(rows, index, entry.RowSpan, spacing);
            cell.Frame = cell.Frame with { Height = height };
            var available = Math.Max(0, height - cell.Padding.Vertical - cell.Border.Vertical);
            if (ResolveCellContents(cell, tableHasHeight))
            {
                var inner = Math.Max(0, cell.Frame.Width - cell.Padding.Horizontal - cell.Border.Horizontal);
                entry.ContentHeight = block.LayoutItem(cell, inner, available, subgrid: default, measure);
            }
            var slack = available - entry.ContentHeight;
            var dy = entry.Baseline is { } baseline ? row.Baseline - baseline
                : cell.Style?.Get(PropertyId.AlignContent) is { } align and not CssKeyword { Name: "normal" }
                ? BlockAlignment.Offset(align, available, entry.ContentHeight)
                : cell.Style?.Get(PropertyId.VerticalAlign) switch
            {
                CssKeyword { Name: "middle" } => Math.Max(0, slack / 2),
                CssKeyword { Name: "bottom" } => Math.Max(0, slack),
                _ => 0,
            };
            if (dy != 0 && !measure)
            {
                BlockLayout.ShiftContent(cell, dy);
                cell.ItemLaidConstraint = null;
            }
        }
    }

    /// <summary>CSS Align 3 §5.1.1. Only normal defers to vertical-align.</summary>
    private static bool IsBaselineAligned(Box.Box cell)
        => cell.Style?.Get(PropertyId.AlignContent) switch
        {
            CssKeyword { Name: "baseline" } or CssValueList { Values: [CssKeyword { Name: "first" }, CssKeyword { Name: "baseline" }] } => true,
            null or CssKeyword { Name: "normal" }
                => cell.Style?.Get(PropertyId.VerticalAlign) is not CssKeyword { Name: "top" or "middle" or "bottom" },
            _ => false,
        };

    /// <summary>
    /// The distance from the content top of <paramref name="box"/> to the
    /// baseline of its first in-flow line, or null when it has none. Text
    /// fragments are rooted at the content box of the block that holds them.
    /// </summary>
    private static double? FirstBaseline(Box.Box box)
    {
        foreach (var child in box.Children)
        {
            if (child is Box.TextBox text)
            {
                if (text.Fragments.Count > 0)
                {
                    return text.Fragments[0].Y + text.Fragments[0].Baseline;
                }

                continue;
            }

            if (BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            // A non-atomic inline shares its parent's coordinates.
            if (child is Box.InlineBox && TableBoxes.Display(child) == "inline")
            {
                if (FirstBaseline(child) is { } inline)
                {
                    return inline;
                }

                continue;
            }

            if (FirstBaseline(child) is { } nested)
            {
                return child.Frame.Y + child.Border.Top + child.Padding.Top + nested;
            }
        }

        return null;
    }

    /// <summary>
    /// CSS 2.1 §17.5.2.1: the first row's cells with a <c>width</c> set their
    /// columns, and the other columns share what is left equally. Without
    /// other columns, the set columns grow in proportion.
    /// </summary>
    private double[] FixedColumns(Structure structure, double available, double hs)
    {
        var widths = new double[structure.ColumnCount];
        var firstRow = structure.Groups.Find(static group => group.Rows.Count > 0)?.Rows[0];
        if (firstRow is null)
        {
            return widths;
        }

        Span<bool> set = widths.Length <= 256 ? stackalloc bool[widths.Length] : new bool[widths.Length];
        set.Clear();
        foreach (var cell in firstRow.Cells)
        {
            ResolveCellEdges(cell, available);
            double? width = cell.Box.Style?.Get(PropertyId.Width) switch
            {
                CssLength length => BorderBoxWidth(cell.Box, BlockLayout.ToPx(length, viewport)),
                CssPercentage percent => BorderBoxWidth(cell.Box, available * percent.Value / 100),
                _ => null,
            };
            if (width is not { } w)
            {
                continue;
            }

            var each = Math.Max(0, w - ((cell.Span - 1) * hs)) / cell.Span;
            for (var c = cell.Column; c < cell.Column + cell.Span; c++)
            {
                widths[c] = each;
                set[c] = true;
            }
        }

        var unset = set.Count(false);
        var remaining = available - widths.Sum();
        if (unset > 0)
        {
            var share = Math.Max(0, remaining) / unset;
            for (var c = 0; c < widths.Length; c++)
            {
                if (!set[c])
                {
                    widths[c] = share;
                }
            }
        }
        else if (remaining > 0)
        {
            Grow(widths, remaining);
        }

        return widths;
    }

    /// <summary>
    /// CSS 2.1 §17.5.2.2, following the browsers' algorithm: every column gets
    /// its minimum, percentage and fixed columns their width, and the auto
    /// columns share the rest in proportion to their maximum widths.
    /// </summary>
    private double[] AutoColumns(Structure structure, double available, double hs)
    {
        var sizes = MeasureColumns(structure, hs);
        if (available <= sizes.Min.Sum())
        {
            return sizes.Min;
        }

        if (sizes.Min.Length <= 128)
        {
            return DistributeColumns(sizes, available, stackalloc int[sizes.Min.Length]);
        }

        var rented = ArrayPool<int>.Shared.Rent(sizes.Min.Length);
        try
        {
            return DistributeColumns(sizes, available, rented);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static double[] DistributeColumns(ColumnSizes sizes, double available, Span<int> autos)
    {
        var widths = new double[sizes.Min.Length];
        var autoCount = 0;
        var autoMax = 0d;
        var hasFixed = false;
        for (var c = 0; c < widths.Length; c++)
        {
            if (sizes.Percent[c] is { } percent)
            {
                widths[c] = Math.Max(sizes.Min[c], available * percent / 100);
            }
            else if (sizes.Fixed[c] is not null)
            {
                widths[c] = sizes.Max[c];
                hasFixed = true;
            }
            else
            {
                widths[c] = sizes.Min[c];
                autos[autoCount++] = c;
                autoMax += sizes.Max[c];
            }
        }
        autos = autos[..autoCount];

        // Too little room: percentage columns give way first, then fixed ones.
        var excess = widths.Sum() - available;
        excess = Shrink(widths, sizes, excess, ColumnKind.Percent);
        Shrink(widths, sizes, excess, ColumnKind.Fixed);

        if (autos.IsEmpty)
        {
            var leftover = available - widths.Sum();
            if (leftover > 0)
            {
                Grow(widths, leftover, hasFixed ? sizes : null);
            }
            return widths;
        }

        var rest = available;
        for (var c = 0; c < widths.Length; c++)
        {
            if (sizes.Kind(c) != ColumnKind.Auto)
            {
                rest -= widths[c];
            }
        }

        if (rest >= autoMax)
        {
            foreach (var c in autos)
            {
                widths[c] = sizes.Max[c] + ((rest - autoMax) * (autoMax > 0 ? sizes.Max[c] / autoMax : 1d / autos.Length));
            }
            return widths;
        }

        // Pin all columns below their minimum using the same budget for
        // this round. Compact the remaining column indices in place.
        while (!autos.IsEmpty)
        {
            var budget = rest;
            var total = autoMax;
            autoMax = 0;
            var remaining = 0;
            foreach (var c in autos)
            {
                var share = total > 0 ? budget * sizes.Max[c] / total : budget / autos.Length;
                if (share < sizes.Min[c])
                {
                    widths[c] = sizes.Min[c];
                    rest -= sizes.Min[c];
                }
                else
                {
                    widths[c] = share;
                    autos[remaining++] = c;
                    autoMax += sizes.Max[c];
                }
            }
            if (remaining == autos.Length)
            {
                break;
            }
            autos = autos[..remaining];
        }
        return widths;
    }

    /// <summary>
    /// The minimum and maximum border-box widths of each column, and the
    /// widths its cells specify. A cell spanning several columns widens them
    /// in proportion to their maximum widths when it needs more room.
    /// </summary>
    private ColumnSizes MeasureColumns(Structure structure, double hs)
    {
        var count = structure.ColumnCount;
        var sizes = new ColumnSizes(new double[count], new double[count], new double?[count], new double?[count]);
        List<Cell>? spanning = null;
        foreach (var group in structure.Groups)
        {
            foreach (var row in group.Rows)
            {
                foreach (var cell in row.Cells)
                {
                    if (cell.Span > 1)
                    {
                        (spanning ??= []).Add(cell);
                        continue;
                    }

                    var (min, max, fixedWidth, percent) = CellWidths(cell);
                    var c = cell.Column;
                    sizes.Min[c] = Math.Max(sizes.Min[c], min);
                    sizes.Max[c] = Math.Max(sizes.Max[c], max);
                    if (fixedWidth is { } f)
                    {
                        sizes.Fixed[c] = Math.Max(sizes.Fixed[c] ?? 0, f);
                    }

                    if (percent is { } p)
                    {
                        sizes.Percent[c] = Math.Max(sizes.Percent[c] ?? 0, p);
                    }
                }
            }
        }

        // A fixed width replaces the content's maximum width, within the minimum.
        for (var c = 0; c < count; c++)
        {
            if (sizes.Fixed[c] is { } f)
            {
                sizes.Max[c] = Math.Max(sizes.Min[c], f);
            }
        }

        if (spanning is null)
        {
            return sizes;
        }

        foreach (var cell in spanning)
        {
            var (min, max, _, _) = CellWidths(cell);
            var gaps = (cell.Span - 1) * hs;
            Spread(sizes.Min, cell, min - gaps, sizes.Max);
            Spread(sizes.Max, cell, max - gaps, sizes.Max);
            for (var c = cell.Column; c < cell.Column + cell.Span; c++)
            {
                sizes.Max[c] = Math.Max(sizes.Max[c], sizes.Min[c]);
            }
        }

        return sizes;
    }

    /// <summary>Widens the columns <paramref name="cell"/> spans so they sum
    /// to at least <paramref name="needed"/>.</summary>
    private static void Spread(double[] widths, Cell cell, double needed, double[] weights)
    {
        var have = 0d;
        var weight = 0d;
        for (var c = cell.Column; c < cell.Column + cell.Span; c++)
        {
            have += widths[c];
            weight += weights[c];
        }

        if (needed <= have)
        {
            return;
        }

        for (var c = cell.Column; c < cell.Column + cell.Span; c++)
        {
            widths[c] += (needed - have) * (weight > 0 ? weights[c] / weight : 1d / cell.Span);
        }
    }

    /// <summary>Takes up to <paramref name="excess"/> from the selected
    /// columns, in proportion to how far each is above its minimum. Returns
    /// the excess that remains.</summary>
    private static double Shrink(double[] widths, ColumnSizes sizes, double excess, ColumnKind kind)
    {
        if (excess <= 0)
        {
            return excess;
        }

        var room = 0d;
        for (var c = 0; c < widths.Length; c++)
        {
            if (sizes.Kind(c) == kind)
            {
                room += widths[c] - sizes.Min[c];
            }
        }

        if (room <= 0)
        {
            return excess;
        }

        var factor = Math.Min(1, excess / room);
        for (var c = 0; c < widths.Length; c++)
        {
            if (sizes.Kind(c) == kind)
            {
                widths[c] -= (widths[c] - sizes.Min[c]) * factor;
            }
        }

        return excess - (room * factor);
    }

    /// <summary>Adds <paramref name="extra"/> to the selected columns in
    /// proportion to their widths, or equally when they have none.</summary>
    private static void Grow(double[] widths, double extra, ColumnSizes? fixedOnly = null)
    {
        var total = 0d;
        var count = 0;
        for (var c = 0; c < widths.Length; c++)
        {
            if (fixedOnly is null || fixedOnly.Kind(c) == ColumnKind.Fixed)
            {
                total += widths[c];
                count++;
            }
        }

        for (var c = 0; c < widths.Length; c++)
        {
            if (fixedOnly is null || fixedOnly.Kind(c) == ColumnKind.Fixed)
            {
                widths[c] += extra * (total > 0 ? widths[c] / total : 1d / count);
            }
        }
    }

    /// <summary>The minimum and maximum border-box widths of a cell, and the
    /// border-box length or the percentage its <c>width</c> specifies.</summary>
    private (double Min, double Max, double? Fixed, double? Percent) CellWidths(Cell entry)
    {
        ResolveCellEdges(entry, IntrinsicSizes.ProbeWidth);
        var cell = entry.Box;
        var edges = cell.Padding.Horizontal + cell.Border.Horizontal;
        var min = block.MinContentWidth(cell) + edges;
        var max = Math.Max(min, block.MaxContentWidth(cell, IntrinsicSizes.ProbeWidth) + edges);
        return cell.Style?.Get(PropertyId.Width) switch
        {
            CssLength length => (min, max, BorderBoxWidth(cell, BlockLayout.ToPx(length, viewport)), null),
            CssPercentage percent => (min, max, null, percent.Value),
            _ => (min, max, null, null),
        };
    }

    /// <summary>Resolves a cell's padding and border. Margins do not apply to
    /// table cells (CSS 2.1 §17.5).</summary>
    private void ResolveCellEdges(Cell entry, double containerWidth)
    {
        var cell = entry.Box;
        block.ResolveBoxModel(cell, containerWidth);
        cell.TableBorders = entry.CollapsedEdges is null ? null : [];
        cell.Border = entry.CollapsedEdges ?? cell.Border;
        cell.Margin = Edges.Zero;
    }

    private static double BorderBoxWidth(Box.Box cell, double width)
        => cell.Style?.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" }
            ? width
            : width + cell.Padding.Horizontal + cell.Border.Horizontal;

    private static void ClearEdges(Box.Box box)
    {
        box.Margin = Edges.Zero;
        box.Padding = Edges.Zero;
        box.Border = Edges.Zero;
    }

    /// <summary>CSS 2.1 §17.5.2: the fixed algorithm applies when
    /// <c>table-layout</c> is <c>fixed</c> and the width is not auto.</summary>
    private static bool UsesFixedLayout(Box.Box table)
        => table.Style?.Get(PropertyId.TableLayout) is CssKeyword { Name: "fixed" }
            && table.Style.Get(PropertyId.Width) is not CssKeyword { Name: "auto" };

    /// <summary>CSS 2.1 §17.6.1: one <c>border-spacing</c> length applies in
    /// both directions; two give the horizontal and the vertical spacing.</summary>
    private (double Horizontal, double Vertical) Spacing(Box.Box table)
        => UsesCollapsedBorders(table.Style) ? (0, 0) : table.Style?.Get(PropertyId.BorderSpacing) switch
        {
            CssValueList { Values: [var horizontal, var vertical] } => (Px(horizontal), Px(vertical)),
            var both => (Px(both), Px(both)),
        };

    private double Px(CssValue? value) => value switch
    {
        CssLength length => Math.Max(0, BlockLayout.ToPx(length, viewport)),
        CssNumber number => Math.Max(0, number.Value),
        _ => 0,
    };

    private static Structure Build(Box.Box table, Size? viewport)
    {
        var captions = new List<Box.Box>();
        var header = new List<Group>();
        var body = new List<Group>();
        var footer = new List<Group>();
        List<Row>? loose = null;
        var columns = 0;
        foreach (var child in table.Children)
        {
            if (BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            var display = TableBoxes.Display(child);
            if (display == "table-row")
            {
                if (loose is null)
                {
                    loose = [];
                    body.Add(new Group(null, loose));
                }

                loose.Add(new Row(child, []));
                continue;
            }

            loose = null;
            switch (display)
            {
                case "table-caption":
                    captions.Add(child);
                    break;
                case "table-header-group" when header.Count == 0:
                    header.Add(BuildGroup(child, isBody: false));
                    break;
                case "table-footer-group" when footer.Count == 0:
                    footer.Add(BuildGroup(child, isBody: false));
                    break;
                case "table-header-group" or "table-footer-group" or "table-row-group":
                    body.Add(BuildGroup(child));
                    break;
            }
        }

        List<Group> groups = [.. header, .. body, .. footer];
        foreach (var group in groups)
        {
            columns = Math.Max(columns, PlaceCells(group));
        }

        var structure = new Structure(captions, groups, columns);
        if (UsesCollapsedBorders(table.Style))
        {
            structure.Borders = new BorderGrid(table, structure, viewport);
        }

        return structure;
    }

    private static Group BuildGroup(Box.Box group, bool isBody = true)
    {
        var rows = new List<Row>();
        foreach (var child in group.Children)
        {
            if (TableBoxes.Display(child) == "table-row" && !BlockLayout.IsOutOfFlow(child.Style))
            {
                rows.Add(new Row(child, []));
            }
        }

        return new Group(group, rows, isBody);
    }

    private static int PlaceCells(Group group)
    {
        Dictionary<int, int>? occupiedUntil = null;
        var columns = 0;
        for (var i = 0; i < group.Rows.Count; i++)
        {
            var row = group.Rows[i];
            var column = 0;
            foreach (var child in row.Box.Children)
            {
                if (TableBoxes.Display(child) != "table-cell" || BlockLayout.IsOutOfFlow(child.Style))
                {
                    continue;
                }

                while (occupiedUntil?.GetValueOrDefault(column) > i)
                {
                    column++;
                }

                var span = ColumnSpan(child);
                var rowSpan = RowSpan(child, group.Rows.Count - i);
                row.Cells.Add(new Cell(child, column, span, rowSpan));
                if (rowSpan > 1)
                {
                    occupiedUntil ??= [];
                    for (var c = column; c < column + span; c++)
                    {
                        occupiedUntil[c] = i + rowSpan;
                    }
                }

                column += span;
            }

            columns = Math.Max(columns, column);
        }

        return columns;
    }

    private static int RowSpan(Box.Box cell, int remaining)
        => cell.Element is { LocalName: "td" or "th", Namespace: Starling.Dom.Element.HtmlNamespace } element
            && int.TryParse(element.GetAttribute("rowspan"), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                CultureInfo.InvariantCulture, out var span) && span >= 0
                ? span == 0 ? remaining : Math.Min(remaining, Math.Min(span, 65534))
                : 1;

    /// <summary>WHATWG HTML §4.9.11: <c>colspan</c> is a positive integer of
    /// at most 1000, and 1 when missing or invalid.</summary>
    private static int ColumnSpan(Box.Box cell)
        => cell.Element is { LocalName: "td" or "th", Namespace: Starling.Dom.Element.HtmlNamespace } element
            && int.TryParse(element.GetAttribute("colspan"), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var span)
            && span > 0
                ? Math.Min(span, 1000)
                : 1;
}
