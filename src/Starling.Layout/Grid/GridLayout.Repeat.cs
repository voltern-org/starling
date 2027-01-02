// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Grid;

internal sealed partial class GridLayout
{
    private readonly record struct RepeatAxis(Box.Box Container, bool Horizontal, double? Available,
        List<Box.Box>? LaneItems = null, bool Rows = false, double? Stack = null);

    // An intrinsic-width probe uses zero or indefinite available space.
    // A percentage min/max that constrains repetition still refers to the
    // containing block of the grid, which can change between probes.
    internal static bool DependsOnProbeContainer(Box.Box box)
        => box.GridPositioningTracks is not null
            && (box.Style?.Get(PropertyId.MinWidth) is CssPercentage or CssCalc
                || box.Style?.Get(PropertyId.MaxWidth) is CssPercentage or CssCalc);

    private (double? Space, bool Minimum) RepeatSpace(RepeatAxis axis)
    {
        if (axis.Available is { } available && !(axis.Horizontal && _probeContainer.HasValue))
        {
            return (available, false);
        }

        var container = axis.Container;
        var minId = axis.Horizontal ? PropertyId.MinWidth : PropertyId.MinHeight;
        var maxId = axis.Horizontal ? PropertyId.MaxWidth : PropertyId.MaxHeight;
        var basis = axis.Horizontal && _probeContainer is { } width ? IntrinsicSizes.PercentageBasis(width) : null;
        var min = BlockLayout.ContentBoxSize(container,
            BlockLayout.ResolveLength(container.Style, minId, basis, _viewport, allowAuto: true), axis.Horizontal);
        var max = BlockLayout.ContentBoxSize(container,
            BlockLayout.ResolveMaxLength(container.Style, maxId, basis, _viewport), axis.Horizontal);
        min ??= BlockLayout.StretchInlineSize(container, container.Style?.Get(minId), null, basis, _viewport, axis.Horizontal);
        max ??= BlockLayout.StretchInlineSize(container, container.Style?.Get(maxId), null, basis, _viewport, axis.Horizontal);
        return max is { } upper ? (Math.Max(upper, min ?? 0), false) : (min, true);
    }

    // CSS Grid 2 §7.2.3.2. A definite maximum is an upper bound on the
    // repetition count. With just a minimum, repeat until the grid fills it.
    private int AutoRepeatCount(CssValue template, List<TrackDef> others, List<TrackDef> body,
        int repeatAt, RepeatAxis axis, double gap)
    {
        var (space, minimum) = RepeatSpace(axis);
        if (space is not > 0)
        {
            return 1;
        }

        var limit = Math.Max(1, (TrackLimit - others.Count) / body.Count);
        var remaining = space.Value - gap * (others.Count - 1);
        for (var i = 0; i < others.Count; i++)
        {
            remaining -= Math.Max(0, DefiniteSize(others[i], space.Value));
        }
        if (remaining <= 0 || limit == 1)
        {
            return 1;
        }

        Span<double> widths = body.Count <= 64 ? stackalloc double[body.Count] : new double[body.Count];
        var intrinsic = false;
        for (var i = 0; i < body.Count; i++)
        {
            widths[i] = DefiniteSize(body[i], space.Value);
            intrinsic |= widths[i] < 0;
        }

        ReadOnlySpan<double> measured = [];
        if (intrinsic)
        {
            if (axis.LaneItems is not { } items)
            {
                return 1;
            }

            measured = HypotheticalTrackSizes(template, others, body, repeatAt, axis, items, gap, limit);
        }

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.GridAutoRepeat(widths, measured, remaining, gap, minimum, limit) is { } repeats)
        {
            return repeats;
        }
#endif

        double total = 0;
        for (var i = 0; i < widths.Length; i++)
        {
            var breadth = widths[i];
            if (breadth < 0)
            {
                for (var j = i; j < measured.Length; j += widths.Length)
                {
                    breadth = Math.Max(breadth, measured[j]);
                }
            }

            // A one-pixel counting floor bounds zero-size tracks. Actual
            // layout still uses each authored track sizing function.
            total += Math.Max(1, breadth);
        }

        var quotient = remaining / (total + gap * widths.Length);
        var count = minimum ? Math.Ceiling(quotient - 1e-9) : Math.Floor(quotient + 1e-9);
        return (int)Math.Clamp(count, 1, limit);
    }

    private double DefiniteSize(TrackDef track, double basis)
    {
        if (track.DeferredSize is { } value && TryParseTrackDef(value, basis, out var resolved))
        {
            track = resolved;
        }

        return track.MaxKind == SizeKind.Px ? track.Max : track.MinKind == SizeKind.Px ? track.Min : -1;
    }

    // CSS Grid 3 §3.1.1. Give every item an automatic start, retaining
    // its span. Enough copies must be present for the largest item to
    // begin on every track in one copy and cross the copy boundary.
    private ReadOnlySpan<double> HypotheticalTrackSizes(CssValue template, List<TrackDef> others, List<TrackDef> body,
        int repeatAt, RepeatAxis axis, List<Box.Box> items, double gap, int limit)
    {
        var names = GridLineNames.FromTemplate(template, 1, null);
        var specs = ResolvePlacements(items, others.Count + body.Count, names, axis.Rows, subgrid: false, out _);
        var largest = 1;
        foreach (ref var spec in specs.AsSpan())
        {
            largest = Math.Max(largest, spec.Span);
            spec = spec with { Start = null };
        }

        var copies = Math.Min(limit, (2 * body.Count + largest - 2) / body.Count);
        var length = copies * body.Count;
        var tracks = new TrackDef[others.Count + length];
        others.CopyTo(0, tracks, 0, repeatAt);
        for (var offset = 0; offset < length; offset += body.Count)
        {
            body.CopyTo(tracks, repeatAt + offset);
        }

        others.CopyTo(repeatAt, tracks, repeatAt + length, others.Count - repeatAt);
        var sizes = SizeLanes(tracks, specs, items, axis.Horizontal, null, axis.Stack, gap, stretch: false);
        return sizes.AsSpan(repeatAt, length);
    }
}
