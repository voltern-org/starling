// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Grid;

internal sealed partial class GridLayout
{
    private readonly record struct LaneDirection(bool Rows, bool TrackReverse, bool FillReverse)
    {
        public static LaneDirection Read(ComputedStyle style)
        {
            var direction = style.Get(PropertyId.GridLanesDirection);
            var primary = direction is CssValueList list ? list.Values[0] : direction;
            var rows = primary is CssKeyword { Name: "row" }
                || (primary is CssKeyword { Name: "normal" }
                    && style.Get(PropertyId.GridTemplateColumns) is CssKeyword { Name: "none" }
                    && style.Get(PropertyId.GridTemplateRows) is not CssKeyword { Name: "none" });
            var trackReverse = false;
            var fillReverse = false;
            if (direction is CssValueList modifiers)
            {
                for (var i = 1; i < modifiers.Values.Count; i++)
                {
                    trackReverse |= modifiers.Values[i] is CssKeyword { Name: "track-reverse" };
                    fillReverse |= modifiers.Values[i] is CssKeyword { Name: "fill-reverse" };
                }
            }

            return new LaneDirection(rows, trackReverse, fillReverse);
        }
    }

    private struct LaneItem
    {
        public int Track;
        public int Span;
        public double Start;
        public double Width;
        public double Height;
        public Align TrackAlignment;
        public Align StackAlignment;
        public SubgridTracks Subgrid;
    }

    private readonly record struct LaneSlot(double Start, double End, int Item);

    // CSS Grid 3 §3–6. Only the grid axis has tracks. The other axis uses
    // the running end of each track, so an item's position is known before
    // measuring the item that follows it.
    private double LayoutLanes(Box.Box container, ComputedStyle style, List<Box.Box> items,
        double containerWidth, double? explicitHeight, SubgridTracks subgrid, bool vertical, bool reverseX, bool reverseY,
        TrackContributions? collect)
    {
        var direction = LaneDirection.Read(style);
        var dense = style.Get(PropertyId.GridLanesPack) is CssKeyword { Name: "dense" }
            || ReadAutoFlow(style).Dense;
        if (subgrid.HorizontalStack is { } stackHorizontal)
        {
            // Grid 3 §3.2. A regular grid sharing the parent's stacking
            // axis becomes a lanes container, including in orthogonal flow.
            direction = direction with { Rows = stackHorizontal != vertical };
        }
        var horizontal = direction.Rows == vertical;
        var trackReversed = horizontal ? reverseX : reverseY;
        var stackReversed = horizontal ? reverseY : reverseX;
        var availableWidth = IntrinsicSizes.PercentageBasis(containerWidth);
        var availableTracks = horizontal ? availableWidth : explicitHeight;
        var availableStack = horizontal ? explicitHeight : availableWidth;
        var emptyHeight = explicitHeight is null && IntrinsicSizes.SizedAsEmpty(container);
        var trackGapId = direction.Rows ? PropertyId.RowGap : PropertyId.ColumnGap;
        var stackGapId = direction.Rows ? PropertyId.ColumnGap : PropertyId.RowGap;
        var trackGap = ResolveGap(style, trackGapId, availableTracks ?? 0);
        var stackGap = ResolveGap(style, stackGapId, availableStack ?? 0);
        var trackContent = direction.Rows ? PropertyId.AlignContent : PropertyId.JustifyContent;
        var stackContent = direction.Rows ? PropertyId.JustifyContent : PropertyId.AlignContent;
        var parent = horizontal ? subgrid.Columns : subgrid.Rows;
        if (parent is { } parentTracks && style.Get(trackGapId) is CssKeyword { Name: "normal" })
        {
            trackGap = parentTracks.NominalGap;
        }
        var template = style.Get(direction.Rows ? PropertyId.GridTemplateRows : PropertyId.GridTemplateColumns);
        var definitions = ParseTrackDefs(template,
            new(container, horizontal, availableTracks, items, direction.Rows, availableStack), trackGap, out var repeats);
        var areas = style.Get(PropertyId.GridTemplateAreas) as CssGridAreas;
        var explicitTracks = parent?.Count ?? Math.Max(definitions.Count, (direction.Rows ? areas?.Rows : areas?.Columns) ?? 0);
        var names = ReadLineNames(template, repeats, parent, areas, direction.Rows);
        var specs = ResolvePlacements(items, explicitTracks, names, direction.Rows, parent.HasValue, out var origin);
        if (collect is not null)
        {
            if (collect.Horizontal == horizontal)
            {
                CollectLanes(collect, specs, items, availableStack, trackGap, names, origin);
            }
            return 0;
        }
        var count = origin + explicitTracks;
        foreach (var spec in specs)
        {
            count = Math.Max(count, spec.Start.GetValueOrDefault() + spec.Span);
        }

        double[] positions;
        double[] sizes;
        double trackExtent;
        TrackDef[]? tracks = null;
        if (parent is { } inherited)
        {
            var before = horizontal
                ? container.Margin.Left + container.Border.Left + container.Padding.Left
                : container.Margin.Top + container.Border.Top + container.Padding.Top;
            var after = horizontal
                ? container.Margin.Right + container.Border.Right + container.Padding.Right
                : container.Margin.Bottom + container.Border.Bottom + container.Padding.Bottom;
            var gap = style.Get(trackGapId) is CssKeyword { Name: "normal" } ? (double?)null : trackGap;
            (positions, sizes, trackExtent) = inherited.Geometry(before, after, gap);
            count = inherited.Count;
        }
        else
        {
            tracks = BuildTrackArray(definitions, origin, count,
                style.Get(direction.Rows ? PropertyId.GridAutoRows : PropertyId.GridAutoColumns), availableTracks);
            CollapseUnusedLanes(tracks, specs, direction.TrackReverse);
            var stretch = IsStretchContent(style, trackContent);
            sizes = emptyHeight && !horizontal
                ? SizeTracks(tracks, null, availableTracks, trackGap, stretch)
                : SizeLanes(tracks, specs, items, horizontal, availableTracks, availableStack, trackGap, stretch, names, origin);
            positions = TrackPositions(sizes, tracks, trackGap, out trackExtent);
            DistributeContent(positions, tracks, availableTracks, trackExtent, style, trackContent, trackReversed, direction.TrackReverse);
        }

        var axis = new PositioningAxis(positions, sizes, names, explicitTracks, origin, trackReversed, direction.Rows, repeats, parent.HasValue);
        var stackAxis = new PositioningAxis([], [], null, 0, 0, stackReversed, !direction.Rows);
        var trackSpace = availableTracks ?? trackExtent;
        var tolerance = LaneTolerance(style, trackSpace);
        var ends = new double[count];
        for (var t = 0; t < count; t++)
        {
            if (tracks?[t].Collapsed == true)
            {
                ends[t] = double.PositiveInfinity;
            }
        }

        var cursor = 0;
        var stackExtent = 0d;
        var placements = new LaneItem[items.Count];
        var slots = dense ? new List<LaneSlot>?[count] : null;
        for (var i = 0; i < items.Count; i++)
        {
            var spec = specs[i];
            var start = spec.Start ?? GridLanePlacement.Start(ends, spec.Span, cursor, direction.TrackReverse, tolerance);
            var maximum = 0d;
            for (var t = start; t < start + spec.Span; t++)
            {
                maximum = Math.Max(maximum, ends[t]);
            }

            ref var placed = ref placements[i];
            placed.Track = start;
            placed.Span = spec.Span;
            placed.Start = maximum;
            var item = items[i];
            SizeLaneItem(item, style, ref placed, axis, horizontal, direction, stackReversed, availableStack,
                trackGap, autoPlaced: spec.Start is null);
            // A negative margin cannot move a track's running position back.
            var outer = horizontal
                ? placed.Height + item.Padding.Vertical + item.Border.Vertical + item.Margin.Vertical
                : placed.Width + item.Padding.Horizontal + item.Border.Horizontal + item.Margin.Horizontal;
            var outerSize = Math.Max(0, outer);
            var backfilled = false;
            if (slots is not null && maximum > 0 && double.IsFinite(maximum)
                && FindDenseSlot(slots, axis, tracks, count, spec, start, outerSize, stackGap, tolerance,
                    direction.TrackReverse, out var denseTrack, out var denseStart) && denseStart < maximum)
            {
                placed.Track = denseTrack;
                placed.Start = denseStart;
                backfilled = true;
            }
            var end = placed.Start + outerSize;
            if (!backfilled && spec.Start is null)
            {
                cursor = direction.TrackReverse ? count - start : start + spec.Span;
            }
            if (backfilled)
            {
                for (var t = placed.Track; t < placed.Track + placed.Span; t++)
                {
                    ends[t] = Math.Max(ends[t], end + stackGap);
                }
            }
            else
            {
                for (var t = placed.Track; t < placed.Track + placed.Span; t++)
                {
                    ends[t] = end + stackGap;
                }
            }
            stackExtent = Math.Max(stackExtent, end);
            if (slots is not null)
            {
                AddLaneSlot(slots, placed.Track, placed.Span, placed.Start, end, i);
            }
        }

        var stackSpace = availableStack ?? stackExtent;
        var offset = LaneStackOffset(style, stackContent, stackSpace - stackExtent, stackReversed, direction.FillReverse);
        // §6.4: align an item in the space before the following item, or
        // before the end of the stacking range for the last item in a track.
        if (slots is null)
        {
            Array.Fill(ends, stackExtent + stackGap);
            for (var i = placements.Length - 1; i >= 0; i--)
            {
                ref var placed = ref placements[i];
                var next = stackExtent + stackGap;
                for (var t = placed.Track; t < placed.Track + placed.Span; t++)
                {
                    next = Math.Min(next, ends[t]);
                    ends[t] = placed.Start;
                }

                var stackCell = Math.Max(0, next - stackGap - placed.Start);
                var stackStart = offset + (direction.FillReverse ? stackExtent - placed.Start - stackCell : placed.Start);
                PlaceLaneItem(items[i], placed, axis, horizontal, trackSpace, stackStart, stackCell, stackSpace, stackReversed);
            }
        }
        else
        {
            var bounds = new double[placements.Length];
            Array.Fill(bounds, stackExtent + stackGap);
            for (var t = 0; t < count; t++)
            {
                if (slots[t] is not { } list)
                {
                    continue;
                }
                for (var k = 0; k < list.Count; k++)
                {
                    var next = k + 1 < list.Count ? list[k + 1].Start : stackExtent + stackGap;
                    var index = list[k].Item;
                    if (next < bounds[index])
                    {
                        bounds[index] = next;
                    }
                }
            }
            for (var i = 0; i < placements.Length; i++)
            {
                ref var placed = ref placements[i];
                var stackCell = Math.Max(0, bounds[i] - stackGap - placed.Start);
                var stackStart = offset + (direction.FillReverse ? stackExtent - placed.Start - stackCell : placed.Start);
                PlaceLaneItem(items[i], placed, axis, horizontal, trackSpace, stackStart, stackCell, stackSpace, stackReversed);
            }
        }

        var naturalWidth = horizontal ? trackExtent : stackExtent;
        container.GridPositioningTracks = new PositioningTracks(horizontal ? axis : stackAxis, horizontal ? stackAxis : axis,
            availableWidth is null or 0 ? naturalWidth : null);
        return explicitHeight ?? (horizontal ? (emptyHeight ? 0 : stackExtent) : trackExtent);
    }

    private static bool FindDenseSlot(List<LaneSlot>?[] slots, PositioningAxis axis, TrackDef[]? tracks, int count,
        AxisSpec spec, int normalStart, double outer, double gap, double tolerance, bool reverse,
        out int chosenTrack, out double chosenStart)
    {
        chosenTrack = -1;
        chosenStart = 0;
        if (spec.Start is { } fixedStart)
        {
            if (!LaneSpanAvailable(tracks, fixedStart, spec.Span))
            {
                return false;
            }
            chosenTrack = fixedStart;
            chosenStart = LaneSpace(slots, fixedStart, spec.Span, outer, gap);
            return true;
        }

        var normal = SpanExtent(axis.Positions, axis.Sizes, normalStart, spec.Span);
        var minimum = double.PositiveInfinity;
        for (var start = 0; start + spec.Span <= count; start++)
        {
            if (!LaneSpanAvailable(tracks, start, spec.Span)
                || Math.Abs(SpanExtent(axis.Positions, axis.Sizes, start, spec.Span) - normal) > 1e-6)
            {
                continue;
            }
            var y = LaneSpace(slots, start, spec.Span, outer, gap);
            if (y < minimum)
            {
                minimum = y;
            }
        }
        if (!double.IsFinite(minimum))
        {
            return false;
        }

        var order = int.MaxValue;
        for (var start = 0; start + spec.Span <= count; start++)
        {
            if (!LaneSpanAvailable(tracks, start, spec.Span)
                || Math.Abs(SpanExtent(axis.Positions, axis.Sizes, start, spec.Span) - normal) > 1e-6)
            {
                continue;
            }
            var y = LaneSpace(slots, start, spec.Span, outer, gap);
            if (y > minimum + tolerance)
            {
                continue;
            }
            var trackOrder = reverse ? count - (start + spec.Span) : start;
            if (trackOrder < order)
            {
                order = trackOrder;
                chosenTrack = start;
                chosenStart = y;
            }
        }
        return chosenTrack >= 0;
    }

    private static bool LaneSpanAvailable(TrackDef[]? tracks, int start, int span)
    {
        if (tracks is null)
        {
            return true;
        }
        for (var t = start; t < start + span; t++)
        {
            if (tracks[t].Collapsed)
            {
                return false;
            }
        }
        return true;
    }

    private static double LaneSpace(List<LaneSlot>?[] slots, int start, int span, double outer, double gap)
    {
        var y = 0d;
        while (true)
        {
            var moved = false;
            for (var t = start; t < start + span; t++)
            {
                var next = LaneGap(slots[t], y, outer, gap);
                if (next > y)
                {
                    y = next;
                    moved = true;
                }
            }
            if (!moved)
            {
                return y;
            }
        }
    }

    private static double LaneGap(List<LaneSlot>? slots, double y, double outer, double gap)
    {
        if (slots is null || slots.Count == 0)
        {
            return y;
        }
        var low = 0d;
        for (var i = 0; i < slots.Count; i++)
        {
            var high = slots[i].Start - gap - outer;
            if (high >= low && y <= high)
            {
                return Math.Max(y, low);
            }
            low = slots[i].End + gap;
        }
        return Math.Max(y, low);
    }

    private static void AddLaneSlot(List<LaneSlot>?[] slots, int start, int span, double itemStart, double end, int item)
    {
        for (var t = start; t < start + span; t++)
        {
            var list = slots[t] ??= [];
            var index = list.Count;
            while (index > 0 && list[index - 1].Start > itemStart)
            {
                index--;
            }
            list.Insert(index, new LaneSlot(itemStart, end, item));
        }
    }

    private double LaneTolerance(ComputedStyle style, double trackSpace)
        => style.Get(PropertyId.FitTolerance) switch
        {
            CssKeyword { Name: "infinite" } => double.MaxValue,
            CssKeyword { Name: "normal" } => style.GetLength(PropertyId.FontSize).Value,
            _ => Math.Max(0, BlockLayout.ResolveLength(style, PropertyId.FitTolerance, trackSpace, _viewport) ?? 0),
        };

    private static double LaneStackOffset(ComputedStyle style, PropertyId property, double free, bool reverse, bool reverseFlow)
    {
        var keyword = ResolveFlow(AlignmentKeyword(style, property, out var safe), reverseFlow);
        if (safe && free < 0)
        {
            return 0;
        }

        return keyword switch
        {
            "center" => free / 2,
            "end" => free,
            "left" when reverse => free,
            "right" when !reverse => free,
            "normal" or "stretch" when reverseFlow => free,
            "space-around" or "space-evenly" => Math.Max(0, free) / 2,
            "last baseline" => Math.Max(0, free),
            _ => 0,
        };
    }
}
