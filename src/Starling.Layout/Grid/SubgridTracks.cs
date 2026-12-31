// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Grid;

internal readonly record struct SubgridTracks
{
    public ParentTrackSpan? Columns { get; init; }
    public ParentTrackSpan? Rows { get; init; }
    public bool? HorizontalStack { get; init; }
    public bool IsStandalone => Columns is null && Rows is null && HorizontalStack is null;
}

internal readonly record struct ParentTrackSpan(double[] Positions, double[] Sizes, int Start, int Count)
{
    public GridLineNames? LineNames { get; init; }
    public int ExplicitStart { get; init; }
    public double NominalGap { get; init; }

    public (double[] Positions, double[] Sizes, double Extent) Geometry(double leadingInset, double trailingInset, double? gap)
    {
        var positions = new double[Count];
        var sizes = new double[Count];
#if STARLING_BLOOD_ENGINE
        Span<double> result = Count <= 64 ? stackalloc double[2 * Count + 1] : new double[2 * Count + 1];
        if (Starling.Codecs.BloodNative.TryGridSubgrid(Positions.AsSpan(Start, Count), Sizes.AsSpan(Start, Count), result,
            leadingInset, trailingInset, gap ?? -1, NominalGap))
        {
            result[..Count].CopyTo(positions);
            result.Slice(Count, Count).CopyTo(sizes);
            return (positions, sizes, result[^1]);
        }
#endif
        var cursor = -leadingInset;
        var before = leadingInset;
        for (var i = 0; i < Count; i++)
        {
            var track = Start + i;
            var parentGap = 0d;
            var after = trailingInset;
            if (i + 1 < Count)
            {
                // Preserve the exact gap when TrackPositions used it. Content
                // distribution and collapsed tracks can change the distance.
                parentGap = Positions[track + 1] == Positions[track] + (Sizes[track] + NominalGap)
                    ? NominalGap
                    : Positions[track + 1] - Positions[track] - Sizes[track];
                after = gap is { } used ? (used - parentGap) / 2 : 0;
            }
            // Keep the parent's gutter center and derive the size directly.
            // Subtracting two absolute positions loses precision in later rows.
            positions[i] = cursor + before;
            sizes[i] = Math.Max(0, Sizes[track] - before - after);
            cursor += Sizes[track] + parentGap;
            before = after;
        }

        return (positions, sizes, Math.Max(0, cursor - trailingInset));
    }
}
