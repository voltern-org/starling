// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Tree;

namespace Starling.Layout.Table;

internal sealed partial class TableLayout
{
    private readonly record struct ColumnWidth(int First, int End, CssValue Width);

    private static List<ColumnWidth>? BuildColumns(Box.Box table, List<Group> groups, ref int count)
    {
        if (!groups.Exists(static group => group.Rows.Count > 0))
        {
            return null;
        }

        List<ColumnWidth>? declarations = null;
        var declared = 0;
        var fixedLayout = UsesFixedLayout(table);
        foreach (var (box, first, end, _) in ColumnRanges(table))
        {
            declared = Math.Max(declared, end);
            var width = box.Style?.Get(PropertyId.Width);
            if (TableBoxes.Display(box) == "table-column-group")
            {
                // A group's width supplies a default to its members. It
                // creates tracks itself only when it contains no columns.
                if (box.Children.Any(static child => TableBoxes.Display(child) == "table-column"))
                {
                    continue;
                }
            }
            else if (width is null or CssKeyword { Name: "auto" } && box.Parent is { } parent
                && TableBoxes.Display(parent) == "table-column-group")
            {
                width = parent.Style?.Get(PropertyId.Width);
            }

            // A mixed percentage/length calculation does not supply a
            // preferred column size. A zero term can still simplify away.
            if (width is CssCalc && CssBackground.TryLength(width, out var terms))
            {
                width = terms.Px == 0 ? new CssPercentage(terms.Percent)
                    : terms.Percent == 0 ? new CssLength(terms.Px, CssLengthUnit.Px) : null;
            }
            if (width is CssLength { Value: > 0 } or CssPercentage { Value: > 0 })
            {
                (declarations ??= []).Add(new ColumnWidth(first, end, width));
                count = Math.Max(count, end);
            }
        }

        if (fixedLayout)
        {
            count = Math.Max(count, declared);
        }
        else if (count > 1 && count > declared)
        {
            count = MergeColumns(groups, count, declared);
        }
        return declarations;
    }

    // CSS Tables 3 §3.3.2. There is no change in cell coverage at an edge
    // where no cell begins or ends. Consecutive implicit tracks with that
    // coverage form a single column in automatic layout.
    private static int MergeColumns(List<Group> groups, int count, int declared)
    {
        Span<int> edges = count <= 255 ? stackalloc int[count + 1] : new int[count + 1];
        edges.Clear();
        edges[0] = edges[count] = 1;
        foreach (var group in groups)
        {
            foreach (var row in group.Rows)
            {
                foreach (var cell in row.Cells)
                {
                    edges[cell.Column] = edges[cell.Column + cell.Span] = 1;
                }
            }
        }

        var merged = MapEdges(edges, Math.Max(0, declared - 1));
        if (merged != count)
        {
            foreach (var group in groups)
            {
                foreach (var row in group.Rows)
                {
                    for (var i = 0; i < row.Cells.Count; i++)
                    {
                        var cell = row.Cells[i];
                        var first = edges[cell.Column];
                        var span = edges[cell.Column + cell.Span] - first;
                        if (first != cell.Column || span != cell.Span)
                        {
                            row.Cells[i] = cell with { Column = first, Span = span, Merged = cell.Span > span };
                        }
                    }
                }
            }
        }
        return merged;
    }

    private static int MapEdges(Span<int> edges, int declared)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TableTrackMap(edges, declared) is { } columns)
        {
            return columns;
        }
#endif
        var index = 0;
        edges[0] = 0;
        for (var i = 1; i < edges.Length; i++)
        {
            if (i <= declared || edges[i] != 0)
            {
                index++;
            }
            edges[i] = index;
        }
        return index;
    }

    private ColumnSizes DeclaredSizes(Structure structure)
    {
        var count = structure.ColumnCount;
        var sizes = new ColumnSizes(new double[count], new double[count], new double?[count], new double?[count]);
        if (structure.Columns is null)
        {
            return sizes;
        }

        foreach (var declaration in structure.Columns)
        {
            var fixedWidth = declaration.Width is CssLength length ? BlockLayout.ToPx(length, viewport) : 0;
            for (var c = declaration.First; c < declaration.End; c++)
            {
                if (declaration.Width is CssPercentage percent)
                {
                    sizes.Percent[c] = percent.Value;
                }
                else
                {
                    sizes.Fixed[c] = Math.Max(0, fixedWidth);
                }
            }
        }
        return sizes;
    }

    // CSS 2 §17.5.2.1. A column's own width takes priority over cells
    // in the first row. Later rows do not set widths in fixed layout.
    private double[] FixedColumns(Structure structure, double available, double hs)
    {
        var sizes = DeclaredSizes(structure);
        var firstRow = structure.Groups.Find(static group => group.Rows.Count > 0)?.Rows[0];
        if (firstRow is not null)
        {
            foreach (var cell in firstRow.Cells)
            {
                ResolveCellEdges(cell, available);
                var styleWidth = cell.Box.Style?.Get(PropertyId.Width);
                if (styleWidth is CssPercentage percentage && available > 0 && cell.Span > 1)
                {
                    // A spanning percentage cell contributes its percentage
                    // value evenly to the auto columns it spans.
                    var share = percentage.Value / cell.Span;
                    for (var c = cell.Column; c < cell.Column + cell.Span; c++)
                    {
                        if (sizes.Kind(c) == ColumnKind.Auto)
                        {
                            sizes.Percent[c] = share;
                        }
                    }
                    continue;
                }

                var width = BlockLayout.ResolveLength(cell.Box.Style, PropertyId.Width, available, viewport, allowAuto: true);
                if (width is not { } value)
                {
                    continue;
                }

                var each = Math.Max(0, BorderBoxWidth(cell.Box, value) - ((cell.Span - 1) * hs)) / cell.Span;
                var percent = styleWidth is CssPercentage && available > 0;
                for (var c = cell.Column; c < cell.Column + cell.Span; c++)
                {
                    if (sizes.Kind(c) != ColumnKind.Auto)
                    {
                        continue;
                    }
                    if (percent)
                    {
                        sizes.Percent[c] = each / available * 100;
                    }
                    else
                    {
                        sizes.Fixed[c] = each;
                    }
                }
            }
        }

        return DistributeColumns(sizes, available, fixedLayout: true);
    }

    private double[] AutoColumns(Structure structure, double available, double hs)
    {
        var sizes = MeasureColumns(structure, hs);
        return available <= sizes.Min.Sum() ? sizes.Min : DistributeColumns(sizes, available, fixedLayout: false);
    }

    private static double[] DistributeColumns(ColumnSizes sizes, double available, bool fixedLayout)
    {
        var widths = sizes.Min;
        if (widths.Length == 0)
        {
            return widths;
        }
        var length = checked(5 * widths.Length);
        double[]? rented = null;
        Span<double> data = length <= 320 ? stackalloc double[length]
            : (rented = ArrayPool<double>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            double minimum = 0, fixedTotal = 0, percentDemand = 0, remainingPercent = 100;
            var hasAuto = false;
            for (var i = 0; i < widths.Length; i++)
            {
                var at = i * 5;
                var kind = sizes.Kind(i);
                var low = fixedLayout ? 0 : sizes.Min[i];
                var high = Math.Max(low, sizes.Max[i]);
                var desired = 0d;
                if (kind == ColumnKind.Percent)
                {
                    var percent = sizes.Percent[i]!.Value;
                    if (!fixedLayout)
                    {
                        percent = Math.Clamp(percent, 0, remainingPercent);
                        remainingPercent -= percent;
                    }

                    desired = available * percent / 100;
                    percentDemand += Math.Max(0, desired - low);
                }
                else if (kind == ColumnKind.Fixed)
                {
                    desired = fixedLayout ? sizes.Fixed[i]!.Value : high;
                    fixedTotal += desired;
                }
                else
                {
                    hasAuto = true;
                }

                minimum += low;
                data[at] = low;
                data[at + 1] = high;
                data[at + 2] = (double)kind;
                data[at + 3] = desired;
            }

            // CSS Tables 3 §3.9.3. Reserve the percentage guess before growing
            // automatic tracks. Fixed layout fits percentages after lengths.
            if (percentDemand > 0 && (fixedLayout || hasAuto))
            {
                var budget = Math.Max(0, available - (fixedLayout ? fixedTotal : minimum));
                var scale = hasAuto || fixedTotal > 0 ? Math.Min(1, budget / percentDemand) : budget / percentDemand;
                for (var at = 0; at < data.Length; at += 5)
                {
                    if ((ColumnKind)data[at + 2] != ColumnKind.Percent)
                    {
                        continue;
                    }

                    var width = data[at] + Math.Max(0, data[at + 3] - data[at]) * scale;
                    data[at] = width;
                    data[at + 1] = Math.Max(data[at + 1], width);
                    data[at + 3] = width;
                }
            }

#if STARLING_BLOOD_ENGINE
            if (!Starling.Codecs.BloodNative.TryTableWidths(data, available, fixedLayout))
#endif
            {
                AllocateWidths(data, available, fixedLayout);
            }

            for (var i = 0; i < widths.Length; i++)
            {
                widths[i] = data[i * 5 + 4];
            }
            return widths;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<double>.Shared.Return(rented);
            }
        }
    }

    // CSS Tables 3 §3.9. Interpolate between the minimum, specified,
    // percentage and max-content sizes, then distribute the excess width.
    private static void AllocateWidths(Span<double> data, double available, bool fixedLayout)
    {
        double minimum = 0, lengths = 0, percentages = 0, intrinsic = 0, weight = 0;
        int count = 0, priority = 0;
        for (var i = 0; i < data.Length; i += 5)
        {
            var low = data[i];
            var high = data[i + 1];
            var kind = (ColumnKind)data[i + 2];
            var desired = data[i + 3];
            minimum += low;
            if (kind == ColumnKind.Auto)
            {
                intrinsic += high - low;
            }
            else if (kind == ColumnKind.Fixed)
            {
                lengths += Math.Max(low, desired) - low;
            }
            else
            {
                percentages += Math.Max(low, desired) - low;
            }

            var rank = Rank(kind, desired);
            if (rank > priority)
            {
                priority = rank;
                weight = 0;
                count = 0;
            }
            if (rank == priority)
            {
                weight += kind == ColumnKind.Auto ? high : Math.Max(low, desired);
                count++;
            }
        }

        var room = Math.Max(0, available - minimum);
        var lengthRatio = Ratio(room, lengths, fixedLayout);
        room -= lengths;
        var percentRatio = Ratio(room, percentages, fixedLayout);
        room -= percentages;
        var autoRatio = Ratio(room, intrinsic, fixedLayout);
        var extra = Math.Max(0, room - intrinsic);
        for (var i = 0; i < data.Length; i += 5)
        {
            var low = data[i];
            var high = data[i + 1];
            var kind = (ColumnKind)data[i + 2];
            var desired = data[i + 3];
            var ratio = kind == ColumnKind.Auto ? autoRatio : kind == ColumnKind.Fixed ? lengthRatio : percentRatio;
            var target = kind == ColumnKind.Auto ? high : Math.Max(low, desired);
            var result = low + (target - low) * ratio;
            if (extra > 0 && Rank(kind, desired) == priority)
            {
                result += extra * (weight > 0 ? target / weight : 1d / count);
            }
            data[i + 4] = result;
        }

        static double Ratio(double room, double demand, bool fixedLayout)
            => fixedLayout || room >= demand || demand == 0 ? 1 : Math.Max(0, room) / demand;

        static int Rank(ColumnKind kind, double desired)
            => kind == ColumnKind.Auto ? 3 : desired == 0 ? 0 : kind == ColumnKind.Fixed ? 2 : 1;
    }
}
