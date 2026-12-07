// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Tree;

namespace Starling.Layout.Table;

/// <summary>
/// CSS 2.1 §17 table formatting context in the separated borders model
/// (§17.6.1). Columns are sized by the fixed (§17.5.2.1) or the automatic
/// (§17.5.2.2) algorithm, a row's <c>height</c> is a minimum (§17.5.3), and
/// cells span columns and align their content vertically. Captions stack
/// above the grid.
/// </summary>
/// <remarks>
/// Frames follow the box tree convention: a row group is placed in the
/// table's content box, a row in its group, and a cell in its row. Row groups
/// and rows take no margin, border or padding.
/// </remarks>
internal sealed partial class TableLayout(BlockLayout block, Size viewport)
{
    internal static bool IsTable(Box.Box box) => TableBoxes.IsTable(TableBoxes.Display(box));

    internal static bool UsesCollapsedBorders(ComputedStyle? style)
        => style?.Get(PropertyId.BorderCollapse) is CssKeyword { Name: "collapse" }
            && style.Get(PropertyId.Display) is CssKeyword { Name: "table" or "inline-table" };

    private sealed record Cell(Box.Box Box, int Column, int Span)
    {
        public HiddenSides Hidden { get; set; }
    }

    private sealed record Row(Box.Box Box, List<Cell> Cells);

    /// <summary>A row group, or a run of rows directly in the table when
    /// <see cref="Box"/> is null.</summary>
    private sealed record Group(Box.Box? Box, List<Row> Rows);

    /// <summary>Row groups in display order: the header first and the footer
    /// last (CSS 2.1 §17.2).</summary>
    private sealed record Structure(List<Box.Box> Captions, List<Group> Groups, int ColumnCount);

    private sealed record ColumnSizes(double[] Min, double[] Max, double?[] Fixed, double?[] Percent);

    /// <summary>
    /// The minimum and maximum content-box widths of <paramref name="table"/>:
    /// its columns and the border spacing around them.
    /// </summary>
    internal (double Min, double Max) ContentWidths(Box.Box table)
    {
        var structure = Build(table);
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

    /// <summary>
    /// Lays out the captions and the grid of <paramref name="table"/> at the
    /// content-box <paramref name="width"/> and returns the content height.
    /// </summary>
    internal double Layout(Box.Box table, double width, bool measure)
    {
        var structure = Build(table);
        var (hs, vs) = Spacing(table);
        var count = structure.ColumnCount;
        var available = Math.Max(0, width - ((count + 1) * hs));
        var widths = UsesFixedLayout(table) ? FixedColumns(structure, available, hs) : AutoColumns(structure, available, hs);

        // Left edge of each column, from the left edge of the first.
        var x = new double[count + 1];
        for (var c = 0; c < count; c++)
        {
            x[c + 1] = x[c] + widths[c] + hs;
        }

        var gridWidth = count > 0 ? x[count] - hs : 0;
        var y = 0d;
        foreach (var caption in structure.Captions)
        {
            block.ResolveBoxModel(caption, width);
            var edges = caption.Padding.Horizontal + caption.Border.Horizontal;
            var outer = Math.Max(0, width - caption.Margin.Horizontal);
            var height = block.LayoutItem(caption, Math.Max(0, outer - edges), null, subgrid: default, measure)
                + caption.Padding.Vertical + caption.Border.Vertical;
            caption.Frame = new Rect(caption.Margin.Left, y + caption.Margin.Top, outer, height);
            y += height + caption.Margin.Vertical;
        }

        if (structure.Groups.Any(g => g.Rows.Count > 0))
        {
            y += vs;
        }

        var gridTop = y;
        foreach (var group in structure.Groups)
        {
            var top = y;
            foreach (var row in group.Rows)
            {
                var height = LayoutRow(row, x, hs, available, measure);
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

        PlaceColumns(table, x, hs, gridTop, Math.Max(0, y - vs - gridTop), count);
        return y;
    }

    /// <summary>
    /// CSS Tables 3 §3.8: a column box spans its grid columns from the top
    /// of the first row to the bottom of the last, without border spacing,
    /// and a column group box spans its columns. <paramref name="x"/> holds
    /// each column's left edge from the first column's.
    /// </summary>
    private static void PlaceColumns(Box.Box table, double[] x, double hs, double top, double height, int count)
    {
        foreach (var (box, first, end, groupStart) in ColumnRanges(table))
        {
            ClearEdges(box);
            var area = Area(first, end);
            box.Frame = groupStart is { } start
                ? area with { X = area.X - Area(start, start).X, Y = 0 }
                : area;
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
    /// Lays out the cells of <paramref name="row"/> in their columns and
    /// returns the row height: the largest cell, or the row's
    /// <c>height</c> when that is larger (CSS 2.1 §17.5.3).
    /// </summary>
    private double LayoutRow(Row row, double[] x, double hs, double available, bool measure)
    {
        var height = BlockLayout.ResolveHeight(row.Box.Style, PropertyId.Height, null, viewport, allowAuto: true) ?? 0;
        var contentHeights = new double[row.Cells.Count];
        for (var i = 0; i < row.Cells.Count; i++)
        {
            var cell = row.Cells[i].Box;
            var first = row.Cells[i].Column;
            var cellWidth = x[first + row.Cells[i].Span] - x[first] - hs;
            ResolveCellEdges(row.Cells[i], available);
            var inner = Math.Max(0, cellWidth - cell.Padding.Horizontal - cell.Border.Horizontal);
            contentHeights[i] = block.LayoutItem(cell, inner, null, subgrid: default, measure);
            var specified = BlockLayout.ContentBoxSize(
                cell,
                BlockLayout.ResolveHeight(cell.Style, PropertyId.Height, null, viewport, allowAuto: true),
                horizontal: false) ?? 0;
            height = Math.Max(height, Math.Max(contentHeights[i], specified) + cell.Padding.Vertical + cell.Border.Vertical);
            cell.Frame = new Rect(x[first], 0, cellWidth, 0);
        }

        // CSS 2.1 §17.5.3: baseline cells align their first lines on the
        // row's baseline, which can make the row taller.
        var baselines = new double?[row.Cells.Count];
        var rowBaseline = 0d;
        for (var i = 0; i < row.Cells.Count; i++)
        {
            var cell = row.Cells[i].Box;
            if (IsBaselineAligned(cell))
            {
                var top = cell.Border.Top + cell.Padding.Top;
                baselines[i] = top + (FirstBaseline(cell) ?? contentHeights[i]);
                rowBaseline = Math.Max(rowBaseline, baselines[i]!.Value);
            }
        }

        for (var i = 0; i < row.Cells.Count; i++)
        {
            if (baselines[i] is { } own)
            {
                var cell = row.Cells[i].Box;
                height = Math.Max(height, rowBaseline - own + contentHeights[i] + cell.Padding.Vertical + cell.Border.Vertical);
            }
        }

        for (var i = 0; i < row.Cells.Count; i++)
        {
            var cell = row.Cells[i].Box;
            cell.Frame = cell.Frame with { Height = height };
            var slack = height - cell.Padding.Vertical - cell.Border.Vertical - contentHeights[i];
            var dy = baselines[i] is { } own
                ? rowBaseline - own
                : cell.Style?.Get(PropertyId.VerticalAlign) switch
                {
                    CssKeyword { Name: "middle" } => slack / 2,
                    CssKeyword { Name: "bottom" } => slack,
                    _ => 0,
                };
            if (dy > 0 && !measure)
            {
                BlockLayout.ShiftContent(cell, dy);

                // The shifted frames are not those a replay of the cell's
                // layout would return.
                cell.ItemLaidConstraint = null;
            }
        }

        return height;
    }

    /// <summary>CSS 2.1 §17.5.4: <c>top</c>, <c>middle</c> and <c>bottom</c>
    /// align a cell in its row; every other value aligns it on the baseline.</summary>
    private static bool IsBaselineAligned(Box.Box cell)
        => cell.Style?.Get(PropertyId.VerticalAlign) is not CssKeyword { Name: "top" or "middle" or "bottom" };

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
        var set = new bool[structure.ColumnCount];
        var firstRow = structure.Groups.SelectMany(g => g.Rows).FirstOrDefault();
        foreach (var cell in firstRow?.Cells ?? [])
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

        var unset = set.Count(s => !s);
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
            Grow(widths, remaining, _ => true);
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
        var widths = (double[])sizes.Min.Clone();
        if (available <= widths.Sum())
        {
            return widths;
        }

        var autos = new List<int>();
        for (var c = 0; c < widths.Length; c++)
        {
            if (sizes.Percent[c] is { } percent)
            {
                widths[c] = Math.Max(sizes.Min[c], available * percent / 100);
            }
            else if (sizes.Fixed[c] is not null)
            {
                widths[c] = sizes.Max[c];
            }
            else
            {
                autos.Add(c);
            }
        }

        // Too little room: percentage columns give way first, then fixed ones.
        var excess = widths.Sum() - available;
        excess = Shrink(widths, sizes.Min, excess, c => sizes.Percent[c] is not null);
        Shrink(widths, sizes.Min, excess, c => sizes.Fixed[c] is not null && sizes.Percent[c] is null);

        if (autos.Count == 0)
        {
            var leftover = available - widths.Sum();
            if (leftover > 0)
            {
                Func<int, bool> fixedColumn = c => sizes.Fixed[c] is not null && sizes.Percent[c] is null;
                Func<int, bool> percentColumn = c => sizes.Percent[c] is not null;
                Grow(widths, leftover, Enumerable.Range(0, widths.Length).Any(fixedColumn) ? fixedColumn : percentColumn);
            }

            return widths;
        }

        var rest = available;
        for (var c = 0; c < widths.Length; c++)
        {
            if (!autos.Contains(c))
            {
                rest -= widths[c];
            }
        }

        var autoMax = autos.Sum(c => sizes.Max[c]);
        if (rest >= autoMax)
        {
            foreach (var c in autos)
            {
                widths[c] = sizes.Max[c] + ((rest - autoMax) * (autoMax > 0 ? sizes.Max[c] / autoMax : 1d / autos.Count));
            }

            return widths;
        }

        // Shares in proportion to the maximum widths; a column whose share is
        // below its minimum keeps the minimum and leaves the others the rest.
        var pool = new List<int>(autos);
        while (pool.Count > 0)
        {
            var total = pool.Sum(c => sizes.Max[c]);
            var share = (int c) => total > 0 ? rest * sizes.Max[c] / total : rest / pool.Count;
            var pinned = pool.Where(c => share(c) < sizes.Min[c]).ToList();
            if (pinned.Count == 0)
            {
                foreach (var c in pool)
                {
                    widths[c] = share(c);
                }

                break;
            }

            foreach (var c in pinned)
            {
                widths[c] = sizes.Min[c];
                rest -= sizes.Min[c];
                pool.Remove(c);
            }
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
        var spanning = new List<Cell>();
        foreach (var cell in structure.Groups.SelectMany(g => g.Rows).SelectMany(r => r.Cells))
        {
            if (cell.Span > 1)
            {
                spanning.Add(cell);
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

        // A fixed width replaces the content's maximum width, within the minimum.
        for (var c = 0; c < count; c++)
        {
            if (sizes.Fixed[c] is { } f)
            {
                sizes.Max[c] = Math.Max(sizes.Min[c], f);
            }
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
    private static double Shrink(double[] widths, double[] min, double excess, Func<int, bool> selected)
    {
        if (excess <= 0)
        {
            return excess;
        }

        var room = 0d;
        for (var c = 0; c < widths.Length; c++)
        {
            if (selected(c))
            {
                room += widths[c] - min[c];
            }
        }

        if (room <= 0)
        {
            return excess;
        }

        var factor = Math.Min(1, excess / room);
        for (var c = 0; c < widths.Length; c++)
        {
            if (selected(c))
            {
                widths[c] -= (widths[c] - min[c]) * factor;
            }
        }

        return excess - (room * factor);
    }

    /// <summary>Adds <paramref name="extra"/> to the selected columns in
    /// proportion to their widths, or equally when they have none.</summary>
    private static void Grow(double[] widths, double extra, Func<int, bool> selected)
    {
        var columns = Enumerable.Range(0, widths.Length).Where(selected).ToList();
        if (columns.Count == 0)
        {
            columns = [.. Enumerable.Range(0, widths.Length)];
        }

        var total = columns.Sum(c => widths[c]);
        foreach (var c in columns)
        {
            widths[c] += extra * (total > 0 ? widths[c] / total : 1d / columns.Count);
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
        if (entry.Hidden != HiddenSides.None)
        {
            var edges = cell.Border;
            cell.Border = new Edges(
                entry.Hidden.HasFlag(HiddenSides.Top) ? 0 : edges.Top,
                entry.Hidden.HasFlag(HiddenSides.Right) ? 0 : edges.Right,
                entry.Hidden.HasFlag(HiddenSides.Bottom) ? 0 : edges.Bottom,
                entry.Hidden.HasFlag(HiddenSides.Left) ? 0 : edges.Left);
        }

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

    private static Structure Build(Box.Box table)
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

                loose.Add(BuildRow(child, ref columns));
                continue;
            }

            loose = null;
            switch (display)
            {
                case "table-caption":
                    captions.Add(child);
                    break;
                case "table-header-group" when header.Count == 0:
                    header.Add(BuildGroup(child, ref columns));
                    break;
                case "table-footer-group" when footer.Count == 0:
                    footer.Add(BuildGroup(child, ref columns));
                    break;
                case "table-header-group" or "table-footer-group" or "table-row-group":
                    body.Add(BuildGroup(child, ref columns));
                    break;
            }
        }

        var structure = new Structure(captions, [.. header, .. body, .. footer], columns);
        if (UsesCollapsedBorders(table.Style))
        {
            SuppressHiddenEdges(table, structure);
        }

        return structure;
    }

    private static Group BuildGroup(Box.Box group, ref int columns)
    {
        var rows = new List<Row>();
        foreach (var child in group.Children)
        {
            if (TableBoxes.Display(child) == "table-row" && !BlockLayout.IsOutOfFlow(child.Style))
            {
                rows.Add(BuildRow(child, ref columns));
            }
        }

        return new Group(group, rows);
    }

    private static Row BuildRow(Box.Box row, ref int columns)
    {
        var cells = new List<Cell>();
        var column = 0;
        foreach (var child in row.Children)
        {
            if (TableBoxes.Display(child) != "table-cell" || BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            var span = ColumnSpan(child);
            cells.Add(new Cell(child, column, span));
            column += span;
        }

        columns = Math.Max(columns, column);
        return new Row(row, cells);
    }

    /// <summary>WHATWG HTML §4.9.11: <c>colspan</c> is a positive integer of
    /// at most 1000, and 1 when missing or invalid.</summary>
    private static int ColumnSpan(Box.Box cell)
        => cell.Element is { LocalName: "td" or "th", Namespace: Starling.Dom.Element.HtmlNamespace } element
            && int.TryParse(element.GetAttribute("colspan"), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var span)
            && span > 0
                ? Math.Min(span, 1000)
                : 1;
}
