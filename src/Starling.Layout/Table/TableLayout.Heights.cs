// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Table;

internal sealed partial class TableLayout
{
    // CSS Tables 3 §3.10: distribute the table's height to row groups and
    // each group's height to its rows, following Chromium's tables algorithm
    // where the draft leaves the order open.
    private void DistributeHeight(Structure structure, double? specified, double spacing)
    {
        var groups = structure.Groups;
        var groupCount = groups.Count;
        if (groupCount == 0)
        {
            return;
        }

        var rowCount = 0;
        foreach (var group in groups)
        {
            rowCount += group.Rows.Count;
        }

        var available = Math.Max(0, specified.GetValueOrDefault() - (rowCount + 1) * spacing);
        var size = 3 * groupCount;
        Span<double> scratch = size <= 192 ? stackalloc double[size] : new double[size];
        var tracks = scratch[..groupCount];
        var percents = scratch[groupCount..(2 * groupCount)];
        var targets = scratch[(2 * groupCount)..];
        Span<(bool Constrained, bool Expanded)> flags = groupCount <= 32
            ? stackalloc (bool, bool)[groupCount] : new (bool, bool)[groupCount];

        var minimum = 0d;
        var percentGuess = 0d;
        var hasBody = false;
        for (var i = 0; i < groupCount; i++)
        {
            var group = groups[i];
            var count = group.Rows.Count;
            var internalSpacing = Math.Max(0, count - 1) * spacing;
            var content = 0d;
            foreach (var row in group.Rows)
            {
                content += row.Height;
            }

            var track = content;
            var constrained = false;
            if (FixedHeight(group.Box) is { } fixedHeight)
            {
                track = Math.Max(content, Math.Max(0, fixedHeight - internalSpacing));
                constrained = true;
                if (count > 0 && track > content)
                {
                    DistributeRows(group.Rows, 0, count, track, rowspan: false, spacing, fixedHeight);
                }
            }

            var percent = HeightPercent(group.Box);
            if (percent > 0)
            {
                constrained = true;
            }

            tracks[i] = track;
            percents[i] = percent;
            flags[i] = (constrained, false);
            targets[i] = percent > 0 ? Math.Max(track, percent * available) : track;
            group.Height = track;
            hasBody |= group.IsBody;
            minimum += track;
            percentGuess += targets[i];
        }

        if (specified.HasValue && available > minimum)
        {
            if (percentGuess > minimum)
            {
                var percentSize = Math.Min(percentGuess, available) - minimum;
                if (percentSize > 0)
                {
                    var difference = percentGuess - minimum;
                    var remaining = percentSize;
                    var lastPercent = -1;
                    for (var i = 0; i < groupCount; i++)
                    {
                        if (percents[i] <= 0)
                        {
                            continue;
                        }

                        lastPercent = i;
                        var delta = percentSize * (targets[i] - tracks[i]) / difference;
                        tracks[i] += delta;
                        flags[i].Expanded = true;
                        remaining -= delta;
                        minimum += delta;
                    }

                    if (lastPercent >= 0)
                    {
                        var remainder = Math.Max(0, remaining);
                        tracks[lastPercent] += remainder;
                        minimum += remainder;
                    }
                }
            }

            var distributed = available - minimum;
            if (distributed > 0)
            {
                var category = -1;
                for (var candidate = 0; candidate < 3 && category < 0; candidate++)
                {
                    for (var i = 0; i < groupCount; i++)
                    {
                        if (hasBody && !groups[i].IsBody)
                        {
                            continue;
                        }

                        if (GroupKind(percents[i], flags[i].Constrained) == candidate)
                        {
                            category = candidate;
                            break;
                        }
                    }
                }

                var count = 0;
                var sectionsSize = 0d;
                for (var i = 0; i < groupCount; i++)
                {
                    if (GroupKind(percents[i], flags[i].Constrained) == category && (!hasBody || groups[i].IsBody))
                    {
                        count++;
                        sectionsSize += tracks[i];
                    }
                }

                if (count > 0)
                {
                    var remaining = distributed;
                    var last = -1;
                    for (var i = 0; i < groupCount; i++)
                    {
                        if (GroupKind(percents[i], flags[i].Constrained) != category || (hasBody && !groups[i].IsBody))
                        {
                            continue;
                        }

                        last = i;
                        var delta = sectionsSize > 0 ? distributed * tracks[i] / sectionsSize : distributed / count;
                        tracks[i] += delta;
                        flags[i].Expanded = true;
                        remaining -= delta;
                    }

                    if (last >= 0)
                    {
                        tracks[last] += Math.Max(0, remaining);
                    }
                }
            }
        }

        for (var i = 0; i < groupCount; i++)
        {
            var group = groups[i];
            group.Height = tracks[i];
            if (!flags[i].Expanded || group.Rows.Count == 0)
            {
                continue;
            }

            var internalSpacing = Math.Max(0, group.Rows.Count - 1) * spacing;
            DistributeRows(group.Rows, 0, group.Rows.Count, tracks[i], rowspan: false, spacing, tracks[i] + internalSpacing);
        }
    }

    private static int GroupKind(double percent, bool constrained)
        => percent > 0 ? 2 : constrained ? 1 : 0;

    private double? FixedHeight(Box.Box? box)
        => box?.Style?.Get(PropertyId.Height) is CssLength or CssNumber
            && BlockLayout.ResolveHeight(box.Style, PropertyId.Height, null, viewport, allowAuto: true) is { } height
                ? height
                : null;

    private double RowPercent(Row row, double basis)
    {
        var fraction = Fraction(row.Box, basis);
        foreach (var cell in row.Cells)
        {
            if (cell.RowSpan == 1)
            {
                fraction = Math.Max(fraction, Fraction(cell.Box, basis));
            }
        }

        return fraction;
    }

    // Chromium's DistributeExcessBlockSizeToRows: grow percentage rows to
    // their percentages, then rows originating a rowspan when distributing a
    // rowspan, then unconstrained non-empty rows, empty rows, and finally all
    // non-empty rows. The last row in a step receives any rounding remainder.
    private void DistributeRows(
        List<Row> rows,
        int start,
        int count,
        double desired,
        bool rowspan,
        double spacing,
        double? percentageBasis)
    {
        if (count <= 0)
        {
            return;
        }

        var total = 0d;
        for (var i = 0; i < count; i++)
        {
            total += rows[start + i].Height;
        }

        var distributable = desired - total;
        if (distributable <= 0)
        {
            return;
        }

        var size = 6 * count;
        Span<int> scratch = size <= 384 ? stackalloc int[size] : new int[size];
        var rowspanRows = scratch[..count];
        var percentRows = scratch[count..(2 * count)];
        var unconstrainedNonEmpty = scratch[(2 * count)..(3 * count)];
        var emptyRows = scratch[(3 * count)..(4 * count)];
        var nonEmptyRows = scratch[(4 * count)..(5 * count)];
        var unconstrainedEmpty = scratch[(5 * count)..];
        var rowspanCount = 0;
        var percentCount = 0;
        var unconstrainedCount = 0;
        var emptyCount = 0;
        var nonEmptyCount = 0;
        var unconstrainedEmptyCount = 0;
        var constrainedNonEmptyCount = 0;
        var unconstrainedTotal = 0d;

        for (var offset = 0; offset < count; offset++)
        {
            var row = rows[start + offset];
            var fraction = percentageBasis.HasValue ? RowPercent(row, percentageBasis.Value) : RowPercent(row, 0);
            var hasPercent = fraction > 0;
            var isEmpty = row.Height == 0;
            if (hasPercent && percentageBasis is { } basis)
            {
                if (fraction * basis > row.Height)
                {
                    percentRows[percentCount++] = offset;
                    isEmpty = false;
                }
            }

            if (rowspan && offset != 0 && row.HasRowspanStart)
            {
                rowspanRows[rowspanCount++] = offset;
            }

            var constrained = row.Constrained && (!hasPercent || percentageBasis.HasValue);
            if (isEmpty)
            {
                emptyRows[emptyCount++] = offset;
                if (!constrained)
                {
                    unconstrainedEmpty[unconstrainedEmptyCount++] = offset;
                }
            }
            else
            {
                nonEmptyRows[nonEmptyCount++] = offset;
                if (constrained)
                {
                    constrainedNonEmptyCount++;
                }
                else
                {
                    unconstrainedNonEmpty[unconstrainedCount++] = offset;
                    unconstrainedTotal += row.Height;
                }
            }
        }

        if (percentCount > 0 && percentageBasis is { } percentBasis)
        {
            for (var p = 0; p < percentCount && distributable > 0; p++)
            {
                var offset = percentRows[p];
                var row = rows[start + offset];
                var deficit = Math.Max(0, RowPercent(row, percentBasis) * percentBasis - row.Height);
                var delta = Math.Min(deficit, distributable);
                row.Height += delta;
                total += delta;
                distributable -= delta;
            }

            if (distributable <= 0)
            {
                return;
            }
        }

        if (rowspanCount > 0)
        {
            var share = distributable / rowspanCount;
            var remaining = distributable;
            for (var r = 0; r < rowspanCount; r++)
            {
                var row = rows[start + rowspanRows[r]];
                row.Height += share;
                remaining -= share;
            }

            rows[start + rowspanRows[rowspanCount - 1]].Height += Math.Max(0, remaining);
            return;
        }

        if (unconstrainedCount > 0)
        {
            var remaining = distributable;
            for (var u = 0; u < unconstrainedCount; u++)
            {
                var row = rows[start + unconstrainedNonEmpty[u]];
                var delta = unconstrainedTotal > 0
                    ? distributable * row.Height / unconstrainedTotal
                    : distributable / unconstrainedCount;
                row.Height += delta;
                remaining -= delta;
            }

            rows[start + unconstrainedNonEmpty[unconstrainedCount - 1]].Height += Math.Max(0, remaining);
            return;
        }

        if (emptyCount > 0)
        {
            var onlyEmpty = emptyCount == count;
            if (rowspan)
            {
                if (onlyEmpty)
                {
                    rows[start + emptyRows[emptyCount - 1]].Height += distributable;
                    return;
                }
            }
            else if (onlyEmpty || emptyCount + constrainedNonEmptyCount == count)
            {
                var grow = unconstrainedEmptyCount > 0 ? unconstrainedEmpty : emptyRows;
                var growCount = unconstrainedEmptyCount > 0 ? unconstrainedEmptyCount : emptyCount;
                var share = distributable / growCount;
                var remaining = distributable;
                for (var g = 0; g < growCount; g++)
                {
                    var row = rows[start + grow[g]];
                    row.Height = share;
                    remaining -= share;
                }

                rows[start + grow[growCount - 1]].Height += Math.Max(0, remaining);
                return;
            }
        }

        if (nonEmptyCount > 0)
        {
            var remaining = distributable;
            for (var n = 0; n < nonEmptyCount; n++)
            {
                var row = rows[start + nonEmptyRows[n]];
                var delta = total > 0 ? distributable * row.Height / total : distributable / nonEmptyCount;
                row.Height += delta;
                remaining -= delta;
            }

            rows[start + nonEmptyRows[nonEmptyCount - 1]].Height += Math.Max(0, remaining);
        }
    }

    private double Fraction(Box.Box? box, double available)
        => box?.Style?.Get(PropertyId.Height) switch
        {
            CssPercentage percent => percent.Value / 100,
            CssCalc when available > 0 => (BlockLayout.ResolveHeight(box.Style, PropertyId.Height, available, viewport) ?? 0) / available,
            _ => 0,
        };

    private static bool HasHeight(Box.Box? box)
        => box?.Style?.Get(PropertyId.Height) is CssLength or CssNumber or CssPercentage or CssCalc;

    // A direct child's percentage can resolve only after its cell is sized.
    // A resolved table height or an explicit
    // length on the cell supplies the percentage basis.
    private static bool ResolveCellContents(Box.Box cell, bool tableHasHeight)
    {
        if (!tableHasHeight && cell.Style?.Get(PropertyId.Height) is not (CssLength or CssNumber))
        {
            return false;
        }

        foreach (var child in cell.Children)
        {
            // Anonymous line containers do not establish a percentage basis.
            if (child is Box.AnonymousBlockBox && ResolveCellContents(child, tableHasHeight: true))
            {
                return true;
            }

            if (child.Style is { } style && (style.Get(PropertyId.Height) is CssPercentage or CssCalc
                || style.Get(PropertyId.MinHeight) is CssPercentage or CssCalc
                || style.Get(PropertyId.MaxHeight) is CssPercentage or CssCalc))
            {
                return true;
            }
        }
        return false;
    }
}
