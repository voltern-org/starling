// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Grid;

internal sealed partial class GridLayout
{
    private static void CollapseUnusedLanes(TrackDef[] tracks, AxisSpec[] specs, bool reverse)
    {
        if (!Array.Exists(tracks, static track => track.AutoFit))
        {
            return;
        }

        // CSS Grid 3 §3.3.1: placement depends on sizing. Reserve the
        // definite tracks and enough additional tracks for all auto spans.
        var used = new bool[tracks.Length];
        var remaining = 0;
        foreach (var spec in specs)
        {
            if (spec.Start is { } start)
            {
                Array.Fill(used, true, start, spec.Span);
            }
            else
            {
                remaining = Math.Min(tracks.Length, remaining + spec.Span);
            }
        }

        for (var i = 0; i < tracks.Length; i++)
        {
            var t = reverse ? tracks.Length - 1 - i : i;
            if (!used[t])
            {
                if (remaining > 0)
                {
                    remaining--;
                }
                else if (tracks[t].AutoFit)
                {
                    tracks[t].Collapsed = true;
                }
            }
        }
    }

    private double[] SizeLanes(TrackDef[] tracks, AxisSpec[] specs, List<Box.Box> items, bool horizontal,
        double? available, double? stack, double gap, bool stretch)
    {
        var maxima = new double[tracks.Length];
        if (Array.TrueForAll(tracks, static t => t.MinKind == SizeKind.Px && t.MaxKind == SizeKind.Px))
        {
            return SizeTracks(tracks, maxima, null, available, gap, stretch);
        }

        // §3.4: an auto-placed item contributes at every possible start.
        // Only the largest contribution for a given span can affect sizing.
        var outer = new (double Max, double Min)[items.Count];
        Dictionary<int, (double Max, double Min)>? automatic = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            ResolveBoxModel(item);
            var widthBasis = horizontal ? null : stack;
            item.Margin = ResolveMargins(item, widthBasis);
            var explicitHeight = _block.ClampedHeight(item, horizontal ? stack : null);
            var width = LaneWidth(item, widthBasis, explicitHeight, stretch: false, subgrid: false);
            if (horizontal)
            {
                var outside = item.Margin.Horizontal + item.Border.Horizontal + item.Padding.Horizontal;
                var specified = BlockLayout.ContentBoxSize(item,
                    BlockLayout.ResolveLength(item.Style, PropertyId.Width, null, _viewport, allowAuto: true), horizontal: true);
                var minimum = available.HasValue ? MinimumContentWidth(item, specified, width) : 0;
                outer[i] = (width + outside, minimum + outside);
            }
            else
            {
                var height = explicitHeight ?? LaneNaturalHeight(item, width, null, default);
                var outside = item.Margin.Vertical + item.Border.Vertical + item.Padding.Vertical;
                var minimum = available.HasValue ? MinimumContentHeight(item, height, explicitHeight.HasValue) : 0;
                outer[i] = (height + outside, minimum + outside);
            }

            if (specs[i].Start is null)
            {
                automatic ??= [];
                var span = specs[i].Span;
                automatic.TryGetValue(span, out var largest);
                automatic[span] = (Math.Max(largest.Max, outer[i].Max), Math.Max(largest.Min, outer[i].Min));
            }
        }

        var minima = available.HasValue ? new double[tracks.Length] : null;
        for (var pass = 0; pass < 2; pass++)
        {
            var flexible = pass == 1;
            for (var i = 0; i < items.Count; i++)
            {
                if (specs[i].Start is { } start)
                {
                    Contribute(start, specs[i].Span, outer[i], flexible);
                }
            }

            if (automatic is not null)
            {
                foreach (var (span, size) in automatic)
                {
                    // A span crossing a collapsed track cannot receive an
                    // automatic item, so it cannot affect intrinsic sizes.
                    var active = 0;
                    for (var t = 0; t < tracks.Length; t++)
                    {
                        active = tracks[t].Collapsed ? 0 : active + 1;
                        if (active >= span)
                        {
                            Contribute(t + 1 - span, span, size, flexible);
                        }
                    }
                }
            }
        }

        return SizeTracks(tracks, maxima, minima, available, gap, stretch);

        void Contribute(int start, int span, (double Max, double Min) size, bool flexible)
        {
            if (SpansFlexible(tracks, start, span) != flexible)
            {
                return;
            }

            if (flexible)
            {
                DistributeToFlexible(maxima, null, tracks, start, span, size.Max, gap);
                if (minima is not null)
                {
                    DistributeToFlexible(minima, maxima, tracks, start, span, size.Min, gap);
                }
            }
            else
            {
                DistributeContribution(maxima, tracks, start, span, size.Max, gap);
                if (minima is not null)
                {
                    DistributeContribution(minima, tracks, start, span, size.Min, gap);
                }
            }
        }
    }

    private void SizeLaneItem(Box.Box item, ComputedStyle style, ref LaneItem placed, PositioningAxis axis, bool horizontal,
        LaneDirection direction, bool stackReversed, double? stack, double trackGap, bool autoPlaced)
    {
        var cell = SpanExtent(axis.Positions, axis.Sizes, placed.Track, placed.Span);
        var inlineBasis = direction.Rows ? stack : cell;
        ResolveBoxModel(item);
        item.Margin = ResolveMargins(item, inlineBasis);
        if (item.Kind != BoxKind.AnonymousBlock)
        {
            item.Padding = BlockLayout.ResolvePadding(item.Style, inlineBasis ?? 0, _viewport);
        }

        var axes = SubgridAxes(item);
        var subgrid = horizontal ? axes.Columns : axes.Rows;
        if (subgrid)
        {
            var parent = new ParentTrackSpan(axis.Positions, axis.Sizes, placed.Track, placed.Span)
            {
                // Auto-placement depends on layout, so the inherited names
                // cannot participate in placement (CSS Grid 3 §3.2).
                LineNames = autoPlaced ? null : axis.Names,
                ExplicitStart = axis.ExplicitStart,
                NominalGap = trackGap,
            };
            placed.Subgrid = horizontal ? new SubgridTracks { Columns = parent } : new SubgridTracks { Rows = parent };
        }

        var alignment = ResolveAlignment(style, item, !direction.Rows, horizontal, axis.Reversed, direction.TrackReverse);
        placed.StackAlignment = ResolveAlignment(style, item, direction.Rows, !horizontal, stackReversed,
            direction.FillReverse, stacking: true);
        var auto = AutoMargins(item);
        var stretch = subgrid || (alignment == Align.Stretch
            && !(horizontal ? auto.Left || auto.Right : auto.Top || auto.Bottom));
        placed.TrackAlignment = subgrid ? Align.Stretch : alignment;

        var cellHeight = horizontal ? stack : cell;
        var fixedHeight = _block.ClampedHeight(item, cellHeight);
        if (!horizontal && stretch && (subgrid || fixedHeight is null))
        {
            var fill = Math.Max(0, cell - item.Padding.Vertical - item.Border.Vertical - item.Margin.Vertical);
            fixedHeight = subgrid ? fill : _block.ClampHeight(item, fill, cell);
        }

        placed.Width = LaneWidth(item, horizontal ? cell : stack, fixedHeight, horizontal && stretch, horizontal && subgrid,
            placed.Subgrid);
        placed.Height = fixedHeight ?? LaneNaturalHeight(item, placed.Width, cellHeight, placed.Subgrid);
    }

    private double LaneWidth(Box.Box item, double? basis, double? height, bool stretch, bool subgrid, SubgridTracks inherited = default)
    {
        var available = basis is { } w
            ? Math.Max(0, w - item.Border.Horizontal - item.Padding.Horizontal - item.Margin.Horizontal)
            : IntrinsicSizes.ProbeWidth;
        if (subgrid)
        {
            return available;
        }

        var width = BlockLayout.ContentBoxSize(item,
            BlockLayout.ResolveLength(item.Style, PropertyId.Width, basis, _viewport, allowAuto: true), horizontal: true);
        if (width is null)
        {
            if (_block.TryResolveIntrinsicWidth(item.Style?.Get(PropertyId.Width), item, available, basis ?? IntrinsicSizes.ProbeWidth, out var intrinsic))
            {
                width = intrinsic;
            }
            else if (stretch)
            {
                width = available;
            }
            else if (height is { } h && IntrinsicSizes.TryGetPreferredRatio(item.Style, out var ratio))
            {
                width = IntrinsicSizes.RatioContentWidth(item, h, ratio);
            }
            else
            {
                width = MeasureMaxContent(item, height, inherited);
                if (width > available && item is not ImageBox && !Inline.InlineLayout.IsTextEntryInput(item.Element))
                {
                    width = Math.Max(available, _block.MinContentWidth(item));
                }
            }
        }

        return _block.ClampWidth(item, width.Value, available, basis ?? IntrinsicSizes.ProbeWidth);
    }

    private double LaneNaturalHeight(Box.Box item, double width, double? basis, SubgridTracks subgrid)
    {
        var measured = _block.LayoutItem(item, width, null, subgrid, measure: true, reuseHeight: true);
        var natural = _block.TransferredHeight(item, width, basis, measured) ?? measured;
        return _block.ClampHeight(item, natural, basis);
    }

    private void PlaceLaneItem(Box.Box item, LaneItem placed, PositioningAxis axis, bool horizontal,
        double tracks, double stackStart, double stackCell, double stackSpace, bool stackReversed)
    {
        var margin = item.Margin;
        var auto = AutoMargins(item);
        var padWidth = item.Padding.Horizontal + item.Border.Horizontal;
        var padHeight = item.Padding.Vertical + item.Border.Vertical;
        var width = placed.Width;
        var height = placed.Height;
        if (placed.StackAlignment == Align.Stretch)
        {
            if (horizontal && !auto.Top && !auto.Bottom && item.Style?.Get(PropertyId.Height) is CssKeyword { Name: "auto" })
            {
                height = _block.ClampHeight(item, Math.Max(0, stackCell - padHeight - margin.Vertical), stackSpace);
            }
            else if (!horizontal && !auto.Left && !auto.Right && item.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" })
            {
                var fill = Math.Max(0, stackCell - padWidth - margin.Horizontal);
                width = _block.ClampWidth(item, fill, fill, stackSpace);
            }
        }

        _block.LayoutItem(item, width, height, placed.Subgrid);
        var trackCell = SpanExtent(axis.Positions, axis.Sizes, placed.Track, placed.Span);
        var trackStart = axis.Positions[placed.Track];
        width += padWidth;
        height += padHeight;
        var x = horizontal
            ? PlaceOnAxis(trackStart, trackCell, width, tracks, margin.Left, margin.Right, auto.Left, auto.Right, placed.TrackAlignment, axis.Reversed)
            : PlaceOnAxis(stackStart, stackCell, width, stackSpace, margin.Left, margin.Right, auto.Left, auto.Right, placed.StackAlignment, stackReversed);
        var y = horizontal
            ? PlaceOnAxis(stackStart, stackCell, height, stackSpace, margin.Top, margin.Bottom, auto.Top, auto.Bottom, placed.StackAlignment, stackReversed)
            : PlaceOnAxis(trackStart, trackCell, height, tracks, margin.Top, margin.Bottom, auto.Top, auto.Bottom, placed.TrackAlignment, axis.Reversed);
        item.Frame = new Rect(x, y, width, height);
    }
}
