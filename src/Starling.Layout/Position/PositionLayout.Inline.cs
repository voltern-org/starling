// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Inline;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private readonly record struct InlineContainingBlock(Rect Bounds, List<Rect>? Columns);

    // CSS Position 3 §2.1: an inline containing block spans from the
    // start-most padding-box edges of the first fragment to the end-most
    // padding-box edges of the last fragment, using its writing mode.
    private bool TryInlineContainingBlock(Box.Box box, out InlineContainingBlock containingBlock)
    {
        containingBlock = default;
        if (box is not InlineBox inline || !InlineBoxFragments.IsFragmented(inline, out var metrics))
        {
            return false;
        }

        var pieces = new List<InlineBox>();
        InlineBoxFragments.CollectPieces(inline, pieces);
        var fragments = new List<Rect>();
        foreach (var piece in pieces)
        {
            if (piece.Metrics is not { } pieceMetrics)
            {
                continue;
            }

            List<InlineBoxFragment> local = [];
            InlineBoxFragments.CollectWithBoundaries(piece, pieceMetrics, local);
            if (local.Count == 0)
            {
                continue;
            }

            var x = piece.Frame.X;
            var y = piece.Frame.Y;
            if (piece.Parent is { } parent)
            {
                var (originX, originY) = BoxCoordinates.LayoutOrigin(parent);
                x += originX + parent.Border.Left + parent.Padding.Left;
                y += originY + parent.Border.Top + parent.Padding.Top;
            }

            for (var i = 0; i < local.Count; i++)
            {
                var fragment = local[i].BorderBox;
                fragments.Add(new Rect(fragment.X + x, fragment.Y + y, fragment.Width, fragment.Height));
            }
        }

        if (fragments.Count == 0)
        {
            return false;
        }

        var border = metrics.Border;
        var mode = ModeOf(inline.Style);
        var (reverseX, reverseY) = ReversedAxes(mode, inline.Style);
        var reverseInline = mode is WritingMode.HorizontalTb ? reverseX : reverseY;
        if (TryColumnContainingBlock(inline, fragments, border, mode, reverseInline, out var columnsBlock))
        {
            containingBlock = columnsBlock;
            return true;
        }

        var first = fragments[0];
        var last = fragments[^1];
        double left, top, right, bottom;
        if (mode is WritingMode.HorizontalTb)
        {
            if (reverseX)
            {
                left = last.X + border.Left;
                right = first.Right - border.Right;
            }
            else
            {
                left = first.X + border.Left;
                right = last.Right - border.Right;
            }

            top = first.Y + border.Top;
            bottom = last.Bottom - border.Bottom;
        }
        else
        {
            if (reverseX)
            {
                left = last.X + border.Left;
                right = first.Right - border.Right;
            }
            else
            {
                left = first.X + border.Left;
                right = last.Right - border.Right;
            }

            if (reverseY)
            {
                top = last.Y + border.Top;
                bottom = first.Bottom - border.Bottom;
            }
            else
            {
                top = first.Y + border.Top;
                bottom = last.Bottom - border.Bottom;
            }
        }

        containingBlock = new InlineContainingBlock(
            new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)), Columns: null);
        return true;
    }

    private bool TryColumnContainingBlock(InlineBox inline, List<Rect> fragments, Edges border,
        WritingMode mode, bool reversedInline, out InlineContainingBlock containingBlock)
    {
        containingBlock = default;
        var vertical = mode is not WritingMode.HorizontalTb;
        Box.Box? container = null;
        ColumnLayout columns = default;
        ComputedStyle? blockStyle = null;
        var inlineExtent = 0d;
        for (var parent = inline.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Style is not { } style)
            {
                continue;
            }

            if (blockStyle is null && parent is not InlineBox)
            {
                blockStyle = style;
            }

            inlineExtent = vertical
                ? Math.Max(0, parent.Frame.Height - parent.Border.Vertical - parent.Padding.Vertical)
                : Math.Max(0, parent.Frame.Width - parent.Border.Horizontal - parent.Padding.Horizontal);
            if (ColumnLayout.Resolve(style, inlineExtent, _viewport) is { Count: > 1 } resolved)
            {
                container = parent;
                columns = resolved;
                break;
            }
        }

        if (container is null || inlineExtent <= 0)
        {
            return false;
        }

        var directionStyle = blockStyle ?? container.Style;
        var containerMode = ModeOf(directionStyle);
        var (containerX, containerY) = ReversedAxes(containerMode, directionStyle);
        reversedInline = containerMode is WritingMode.HorizontalTb ? containerX : containerY;
        vertical = containerMode is not WritingMode.HorizontalTb;

        var (containerOriginX, containerOriginY) = BoxCoordinates.LayoutOrigin(container);
        var contentX = containerOriginX + container.Border.Left + container.Padding.Left;
        var contentY = containerOriginY + container.Border.Top + container.Padding.Top;

        double ColumnOrigin(int column)
        {
            var offset = column * (columns.Width + columns.Gap);
            return reversedInline ? inlineExtent - columns.Width - offset : offset;
        }

        int ColumnOf(Rect rect)
        {
            var start = vertical ? rect.Y - contentY : rect.X - contentX;
            var extent = vertical ? rect.Height : rect.Width;
            var middle = start + extent / 2;
            var best = 0;
            var bestDistance = double.PositiveInfinity;
            for (var i = 0; i < columns.Count; i++)
            {
                var origin = ColumnOrigin(i);
                if (middle >= origin && middle <= origin + columns.Width)
                {
                    return i;
                }

                var distance = middle < origin ? origin - middle : middle - (origin + columns.Width);
                if (distance < bestDistance)
                {
                    best = i;
                    bestDistance = distance;
                }
            }

            return best;
        }

        var assigned = new List<int>(fragments.Count);
        var seen = new List<int>();
        foreach (var rect in fragments)
        {
            var column = ColumnOf(rect);
            assigned.Add(column);
            if (!seen.Contains(column))
            {
                seen.Add(column);
            }
        }

        if (seen.Count <= 1)
        {
            return false;
        }

        var first = fragments[0];
        var last = fragments[^1];
        var firstColumn = assigned[0];
        var lastColumn = assigned[^1];
        double localStart;
        double localEnd;
        if (vertical)
        {
            if (reversedInline)
            {
                localStart = last.Y + border.Top - ColumnOrigin(lastColumn);
                localEnd = first.Bottom - border.Bottom - ColumnOrigin(firstColumn);
            }
            else
            {
                localStart = first.Y + border.Top - ColumnOrigin(firstColumn);
                localEnd = last.Bottom - border.Bottom - ColumnOrigin(lastColumn);
            }
        }
        else if (reversedInline)
        {
            localStart = last.X + border.Left - ColumnOrigin(lastColumn);
            localEnd = first.Right - border.Right - ColumnOrigin(firstColumn);
        }
        else
        {
            localStart = first.X + border.Left - ColumnOrigin(firstColumn);
            localEnd = last.Right - border.Right - ColumnOrigin(lastColumn);
        }

        var columnFragments = new List<Rect>();
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        foreach (var column in seen)
        {
            var minBlock = double.PositiveInfinity;
            var maxBlock = double.NegativeInfinity;
            for (var i = 0; i < fragments.Count; i++)
            {
                if (assigned[i] != column)
                {
                    continue;
                }

                var rect = fragments[i];
                var start = vertical ? rect.X : rect.Y;
                var end = vertical ? rect.Right : rect.Bottom;
                minBlock = Math.Min(minBlock, start);
                maxBlock = Math.Max(maxBlock, end);
            }

            Rect rectY;
            if (vertical)
            {
                var x = minBlock + border.Left;
                var y = ColumnOrigin(column) + localStart;
                rectY = new Rect(x, y, Math.Max(0, maxBlock - border.Right - x), Math.Max(0, localEnd - localStart));
            }
            else
            {
                var x = ColumnOrigin(column) + localStart;
                var y = minBlock + border.Top;
                rectY = new Rect(x, y, Math.Max(0, localEnd - localStart), Math.Max(0, maxBlock - border.Bottom - y));
            }

            columnFragments.Add(rectY);
            left = Math.Min(left, rectY.X);
            top = Math.Min(top, rectY.Y);
            right = Math.Max(right, rectY.Right);
            bottom = Math.Max(bottom, rectY.Bottom);
        }

        containingBlock = new InlineContainingBlock(
            new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)), columnFragments);
        return true;
    }

    private void FragmentInlineColumns(Box.Box box, List<Rect> columnFragments, double parentContentOriginX, double parentContentOriginY)
    {
        var count = columnFragments.Count;
        var data = new double[4 + (count * 4)];
        data[0] = parentContentOriginX + box.Frame.X;
        data[1] = parentContentOriginY + box.Frame.Y;
        data[2] = box.Frame.Width;
        data[3] = box.Frame.Height;
        for (var i = 0; i < count; i++)
        {
            var fragment = columnFragments[i];
            data[4 + (i * 4)] = fragment.X;
            data[(4 + (i * 4)) + 1] = fragment.Y;
            data[(4 + (i * 4)) + 2] = fragment.Width;
            data[(4 + (i * 4)) + 3] = fragment.Height;
        }

        var clipped = ClipColumnFragments(data, count);
        if (clipped <= 1)
        {
            return;
        }

        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        for (var i = 0; i < clipped; i++)
        {
            var x = data[4 + (i * 4)];
            var y = data[(4 + (i * 4)) + 1];
            var width = data[(4 + (i * 4)) + 2];
            var height = data[(4 + (i * 4)) + 3];
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + width);
            bottom = Math.Max(bottom, y + height);
        }

        var blocks = new List<BlockFragment>(clipped);
        for (var i = 0; i < clipped; i++)
        {
            var x = data[4 + (i * 4)];
            var y = data[(4 + (i * 4)) + 1];
            var width = data[(4 + (i * 4)) + 2];
            var height = data[(4 + (i * 4)) + 3];
            blocks.Add(new BlockFragment(
                new Rect(x - left, y - top, width, height),
                IsFirst: i == 0,
                IsLast: i == clipped - 1,
                BlockOffset: 0,
                BlockFragmentAxis.TopToBottom));
        }

        box.Frame = new Rect(left - parentContentOriginX, top - parentContentOriginY, right - left, bottom - top);
        box.BlockFragments = blocks;
    }

    private static int ClipColumnFragments(Span<double> data, int columns)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.PositionClipRects(data) is { } count && count <= columns)
        {
            return count;
        }
#endif
        var boxX = data[0];
        var boxY = data[1];
        var boxRight = boxX + data[2];
        var boxBottom = boxY + data[3];
        var clipped = 0;
        for (var i = 0; i < columns; i++)
        {
            var x = data[4 + (i * 4)];
            var y = data[(4 + (i * 4)) + 1];
            var width = data[(4 + (i * 4)) + 2];
            var height = data[(4 + (i * 4)) + 3];
            var left = Math.Max(boxX, x);
            var top = Math.Max(boxY, y);
            var right = Math.Min(boxRight, x + width);
            var bottom = Math.Min(boxBottom, y + height);
            if (right > left && bottom > top && double.IsFinite(left) && double.IsFinite(top)
                && double.IsFinite(right) && double.IsFinite(bottom))
            {
                data[4 + (clipped * 4)] = left;
                data[(4 + (clipped * 4)) + 1] = top;
                data[(4 + (clipped * 4)) + 2] = right - left;
                data[(4 + (clipped * 4)) + 3] = bottom - top;
                clipped++;
            }
        }

        return clipped;
    }
}
