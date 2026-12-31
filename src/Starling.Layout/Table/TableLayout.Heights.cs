// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Table;

internal sealed partial class TableLayout
{
    private enum HeightMode { Rows = 1, Groups, Span }

    // CSS Tables 3 §3.10. Spacing is outside each track. Resolve group
    // constraints first, then distribute each group's share among its rows.
    private void DistributeHeight(Structure structure, double? specified, double spacing)
    {
        var rowCount = 0;
        var groupCount = 0;
        var longest = 0;
        var declared = specified.HasValue;
        foreach (var group in structure.Groups)
        {
            if (group.Rows.Count > 0)
            {
                rowCount += group.Rows.Count;
                groupCount++;
                longest = Math.Max(longest, group.Rows.Count);
                declared |= HasHeight(group.Box);
            }
        }
        if (rowCount == 0 || !declared)
        {
            return;
        }

        var available = Math.Max(0, specified.GetValueOrDefault() - (rowCount + 1) * spacing);
        var size = checked(3 * (groupCount + longest));
        Span<double> scratch = size <= 192 ? stackalloc double[size] : new double[size];
        var groups = scratch[..(3 * groupCount)];
        var rows = scratch[groups.Length..];
        var bodyStart = -1;
        var bodyEnd = 0;
        var bodySpace = available;
        var at = 0;
        foreach (var group in structure.Groups)
        {
            if (group.Rows.Count == 0)
            {
                continue;
            }

            var minimum = BlockLayout.ResolveHeight(group.Box?.Style, PropertyId.Height, null, viewport, allowAuto: true) ?? 0;
            var content = SpanHeight(group.Rows, 0, group.Rows.Count, 0);
            groups[at] = Math.Max(content, minimum - (group.Rows.Count - 1) * spacing);
            groups[at + 1] = Fraction(group.Box, available);
            groups[at + 2] = HasHeight(group.Box) ? 1 : 0;
            if (group.IsBody)
            {
                bodyStart = bodyStart < 0 ? at : bodyStart;
                bodyEnd = at + 3;
            }
            else
            {
                bodySpace -= groups[at];
            }
            at += 3;
        }

        // Only the body groups stretch when headers or footers accompany them.
        if (bodyStart >= 0)
        {
            ResolveTracks(groups[bodyStart..bodyEnd], Math.Max(0, bodySpace), HeightMode.Groups);
        }
        else
        {
            ResolveTracks(groups, available, HeightMode.Groups);
        }
        at = 0;
        foreach (var group in structure.Groups)
        {
            if (group.Rows.Count > 0)
            {
                DistributeRows(group.Rows, 0, group.Rows.Count, rows, groups[at], HeightMode.Rows);
                at += 3;
            }
        }
    }

    private void DistributeRows(List<Row> rows, int start, int count, Span<double> buffer, double available, HeightMode mode)
    {
        if (count == 1)
        {
            rows[start].Height = Math.Max(rows[start].Height, available);
            return;
        }

        var tracks = buffer[..(count * 3)];
        for (var i = 0; i < count; i++)
        {
            var row = rows[start + i];
            var fraction = 0d;
            var constrained = false;
            if (mode == HeightMode.Rows)
            {
                fraction = Fraction(row.Box, available);
                constrained = HasHeight(row.Box);
                foreach (var cell in row.Cells)
                {
                    if (cell.RowSpan == 1)
                    {
                        fraction = Math.Max(fraction, Fraction(cell.Box, available));
                        constrained |= HasHeight(cell.Box);
                    }
                }
            }

            tracks[i * 3] = row.Height;
            tracks[i * 3 + 1] = fraction;
            tracks[i * 3 + 2] = constrained ? 1 : 0;
        }

        ResolveTracks(tracks, available, mode);
        for (var i = 0; i < count; i++)
        {
            rows[start + i].Height = tracks[i * 3];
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
            if (child.Style is { } style && (style.Get(PropertyId.Height) is CssPercentage or CssCalc
                || style.Get(PropertyId.MinHeight) is CssPercentage or CssCalc
                || style.Get(PropertyId.MaxHeight) is CssPercentage or CssCalc))
            {
                return true;
            }
        }
        return false;
    }

    private static void ResolveTracks(Span<double> data, double available, HeightMode mode)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryTableRows(data, available, (int)mode))
        {
            return;
        }
#endif
        var minimum = 0d;
        var demand = 0d;
        var remaining = 1d;
        var priority = 0;
        for (var i = 0; i < data.Length; i += 3)
        {
            minimum += data[i];
            demand += Claim(data, i, available, mode, ref remaining);
            priority = Math.Max(priority, Rank(data, i, mode));
        }

        if (available <= minimum)
        {
            return;
        }
        if (mode == HeightMode.Span && minimum == 0)
        {
            data[^3] = available;
            return;
        }

        var room = available - minimum;
        var ratio = demand > room ? room / demand : 1;
        var weight = 0d;
        var count = 0;
        remaining = 1;
        for (var i = 0; i < data.Length; i += 3)
        {
            data[i] += Claim(data, i, available, mode, ref remaining) * ratio;
            if (Rank(data, i, mode) == priority)
            {
                weight += data[i];
                count++;
            }
        }

        var extra = room - demand;
        if (extra > 0)
        {
            for (var i = 0; i < data.Length; i += 3)
            {
                if (Rank(data, i, mode) == priority)
                {
                    data[i] += extra * (weight > 0 ? data[i] / weight : 1d / count);
                }
            }
        }

        static double Claim(ReadOnlySpan<double> data, int at, double available, HeightMode mode, ref double remaining)
        {
            var fraction = mode == HeightMode.Span ? 0 : Math.Min(remaining, data[at + 1]);
            if (mode == HeightMode.Rows)
            {
                remaining -= fraction;
            }
            return Math.Max(0, fraction * available - data[at]);
        }

        static int Rank(ReadOnlySpan<double> data, int at, HeightMode mode)
            => mode == HeightMode.Span ? 0 : data[at + 2] == 0 ? 2
                : mode == HeightMode.Groups && data[at + 1] == 0 ? 1 : 0;
    }
}
