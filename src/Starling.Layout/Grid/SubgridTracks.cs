// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Grid;

internal readonly record struct SubgridTracks
{
    public ParentTrackSpan? Columns { get; init; }
    public ParentTrackSpan? Rows { get; init; }
    public bool IsStandalone => Columns is null && Rows is null;
}

internal readonly record struct ParentTrackSpan(double[] Positions, double[] Sizes, int Start, int Count)
{
    public GridLineNames? LineNames { get; init; }
    public int ExplicitStart { get; init; }

    public (double[] Positions, double[] Sizes, double Extent) Geometry(double leadingInset, double trailingInset, double? gap)
    {
        var positions = new double[Count];
        var sizes = new double[Count];
        var last = Start + Count - 1;
        var origin = Positions[Start] + leadingInset;
        var extent = Math.Max(0, Positions[last] + Sizes[last] - trailingInset - origin);
        var end = extent;
        for (var i = Count - 1; i > 0; i--)
        {
            var track = Start + i;
            var parentGap = Positions[track] - Positions[track - 1] - Sizes[track - 1];
            var usedGap = gap ?? parentGap;
            // A different subgrid gutter keeps the parent's gutter center.
            positions[i] = Positions[track] - origin + (usedGap - parentGap) / 2;
            sizes[i] = Math.Max(0, end - positions[i]);
            end = positions[i] - usedGap;
        }

        sizes[0] = Math.Max(0, end);
        return (positions, sizes, extent);
    }
}
