// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Grid;

/// <summary>The CSS Grid 3 §4.4 automatic placement cursor for one grid axis.</summary>
internal static class GridLanePlacement
{
    public static int Start(ReadOnlySpan<double> ends, int span, int cursor, bool reverse, double tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(span);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(span, ends.Length);

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.GridLaneStart(ends, span, cursor, reverse, tolerance) is { } start)
        {
            return start;
        }
#endif

        // Each full window of length span contains exactly one pivot.
        // At a given height the reachable tracks around a pivot are a
        // contiguous run. Taking the lower neighbor first fills a window
        // at the least height possible without allocating a sliding queue.
        var best = double.PositiveInfinity;
        for (var pivot = span - 1; pivot < ends.Length; pivot += span)
        {
            var left = pivot;
            var right = pivot + 1;
            var peak = ends[pivot];
            while (right - left < span)
            {
                var takeLeft = right == ends.Length || (left > 0 && ends[left - 1] < ends[right]);
                peak = Math.Max(peak, takeLeft ? ends[--left] : ends[right++]);
            }

            best = Math.Min(best, peak);
        }

        var first = -1;
        var run = 0;
        var threshold = best + tolerance;
        for (var offset = 0; offset < ends.Length; offset++)
        {
            var index = reverse ? ends.Length - 1 - offset : offset;
            run = ends[index] <= threshold ? run + 1 : 0;
            if (run < span)
            {
                continue;
            }

            var order = offset + 1 - span;
            var track = reverse ? index : order;
            if (order >= cursor)
            {
                return track;
            }

            if (first < 0)
            {
                first = track;
            }
        }

        return Math.Max(0, first);
    }
}
