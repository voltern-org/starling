// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Flex;

internal sealed partial class FlexLayout
{
    // CSS Flexbox §8.5. A nested flex container exports a shared baseline
    // from its outermost line, or the baseline of a contributing item there.
    internal static double? ContainerBaseline(Box.Box container, bool last, bool horizontalAxis)
    {
        var props = FlexParser.ParseContainer(container.Style, 0, 0, null);
        var main = props.Axes.MainIsHorizontal != horizontalAxis;
        var line = last ^ (props.Wrap == FlexWrap.WrapReverse) ? FlexLineEdge.Last : FlexLineEdge.First;
        var reverse = container.Style?.Get(PropertyId.FlexDirection) is CssKeyword { Name: "row-reverse" or "column-reverse" };
        var fromEnd = last ^ reverse;
        var bestRank = int.MaxValue;
        var bestOrder = 0;
        double? selected = null;
        for (var i = 0; i < container.Children.Count; i++)
        {
            var child = container.Children[fromEnd ? container.Children.Count - 1 - i : i];
            if ((child.FlexLine & line) == 0 || BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            var item = FlexParser.ParseItem(child.Style);
            var align = (item.AlignSelf ?? props.Align).Value;
            var grouped = main && align is AlignItems.Baseline or AlignItems.LastBaseline
                && AutoMargins(child, props.Axes.MainIsHorizontal, mainAxis: false) == (false, false);
            var useLast = grouped ? align == AlignItems.LastBaseline : last;
            var baseline = child.TextBaseline(useLast, horizontalAxis);
            var rank = grouped ? useLast == last ? 0 : 1 : main && baseline is null ? 3 : 2;
            if (rank > bestRank || rank == bestRank && (fromEnd ? item.Order <= bestOrder : item.Order >= bestOrder))
            {
                continue;
            }

            bestRank = rank;
            bestOrder = item.Order;
            var extent = horizontalAxis ? child.Frame.Width : child.Frame.Height;
            var offset = horizontalAxis ? child.Frame.X : child.Frame.Y;
            selected = offset + UsedBaseline(child, baseline, horizontalAxis, extent);
        }

        return selected;
    }

    private static double AlignmentBaseline(Box.Box box, bool last, FlexContainerProps props, double extent, bool parallel)
    {
        var horizontalAxis = !props.Axes.MainIsHorizontal;
        if (parallel)
        {
            return UsedBaseline(box, box.TextBaseline(last, horizontalAxis), horizontalAxis, extent);
        }

        // CSS Align §9.1. The alignment context supplies the dominant
        // baseline for perpendicular items, independent of their own text.
        if (props.VerticalWriting)
        {
            return extent / 2;
        }

        var inlineReversed = props.Axes.CrossIsReversed != (props.Wrap == FlexWrap.WrapReverse);
        return horizontalAxis && !inlineReversed ? 0 : extent;
    }

    private static double UsedBaseline(Box.Box box, double? baseline, bool horizontalAxis, double extent)
    {
        if (baseline is not { } value)
        {
            return horizontalAxis ? extent / 2 : extent;
        }

        // CSS Align §9.1 clamps a scroll container's baseline to the border edge.
        var overflow = horizontalAxis ? PropertyId.OverflowX : PropertyId.OverflowY;
        return box.Style?.Get(overflow) is CssKeyword { Name: not ("visible" or "clip") }
            ? Math.Clamp(value, 0, extent) : value;
    }

    private static double AlignBaselines(Span<Item> line, int count)
    {
#if STARLING_BLOOD_ENGINE
        if (TryAlignBaselines(line, count) is { } extent)
        {
            return extent;
        }
#endif
        var first = new BaselineGroup();
        var last = new BaselineGroup();
        foreach (ref readonly var item in line)
        {
            if (item.BaselineOffset is { } distance)
            {
                ref var group = ref (item.BaselineAtEnd ? ref last : ref first);
                group.Include(distance, item.CrossSize + item.CrossPad + item.CrossMargin - distance);
            }
        }

        foreach (ref var item in line)
        {
            if (item.BaselineOffset is { } distance)
            {
                item.BaselineOffset = (item.BaselineAtEnd ? -last.After : first.Before) - distance;
            }
        }

        return Math.Max(first.Extent, last.Extent);
    }

    private struct BaselineGroup()
    {
        // A baseline outside the margin box gives one edge a negative distance.
        public double Before = double.NegativeInfinity;
        public double After = double.NegativeInfinity;
        public readonly double Extent => Before + After;

        public void Include(double before, double after)
        {
            Before = Math.Max(Before, before);
            After = Math.Max(After, after);
        }
    }

#if STARLING_BLOOD_ENGINE
    private static double? TryAlignBaselines(Span<Item> line, int count)
    {
        var length = checked(count * 4);
        double[]? rented = null;
        Span<double> records = length <= 128
            ? stackalloc double[length]
            : (rented = System.Buffers.ArrayPool<double>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            var cursor = 0;
            foreach (ref readonly var item in line)
            {
                if (item.BaselineOffset is { } distance)
                {
                    records[cursor] = item.CrossSize + item.CrossPad + item.CrossMargin;
                    records[cursor + 1] = distance;
                    records[cursor + 2] = item.BaselineAtEnd ? 1 : 0;
                    cursor += 4;
                }
            }

            if (!Starling.Codecs.BloodNative.TryFlexBaselines(records))
            {
                return null;
            }

            cursor = 0;
            foreach (ref var item in line)
            {
                if (item.BaselineOffset.HasValue)
                {
                    item.BaselineOffset = records[cursor + 3];
                    cursor += 4;
                }
            }

            return records[0];
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<double>.Shared.Return(rented);
            }
        }
    }
#endif
}
