// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal static class BlockFragmentation
{
    // CSS Break 3 §3.1.1: a break on the first or last in-flow child
    // propagates to its container. Flex lines and grid rows apply this to
    // their items before propagating outward.
    internal static ColumnLayout.Break OuterBreak(Box.Box box, PropertyId property)
    {
        var value = ColumnLayout.BreakValue(box, property);
        var before = property == PropertyId.BreakBefore;
        while (box is BlockBox && value != ColumnLayout.Break.Forced)
        {
            // A nested column container handles its own column breaks.
            if (box.Style is { } style && (style.Get(PropertyId.ColumnCount) is CssNumber
                || style.Get(PropertyId.ColumnWidth) is not CssKeyword { Name: "auto" }))
            {
                break;
            }

            BlockBox? edge = null;
            var children = box.Children;
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[before ? i : children.Count - 1 - i];
                if (BlockLayout.IsOutOfFlow(child.Style) || BlockLayout.IsFloat(child.Style))
                {
                    continue;
                }

                edge = child as BlockBox;
                break;
            }

            if (edge is null)
            {
                break;
            }

            box = edge;
            var propagated = ColumnLayout.BreakValue(box, property);
            value = propagated > value ? propagated : value;
        }

        return value;
    }

    // Child frames use the content origin. A fragment offset uses the original border origin.
    internal static void ProjectChildren(Box.Box box, IReadOnlyList<BlockFragment> parts)
    {
        if (box.Children.Count == 0)
        {
            return;
        }

        var axis = parts[0].Axis;
        var verticalWriting = axis != BlockFragmentAxis.TopToBottom;
        var originalSize = parts[^1].BlockOffset + BlockSize(parts[^1].BorderBox);
        var originX = box.Border.Left + box.Padding.Left;
        var originY = box.Border.Top + box.Padding.Top;
        Project(box, originX, originY, originX, originY);

        double BlockSize(Rect rect) => verticalWriting ? rect.Width : rect.Height;

        void Project(Box.Box parent, double sourceX, double sourceY, double targetX, double targetY)
        {
            foreach (var child in parent.Children)
            {
                if (verticalWriting && child is TextBox textBox)
                {
                    ProjectTextFragments(textBox, sourceX, sourceY, targetX, targetY);
                    continue;
                }

                // Inline boxes share their parent's coordinates; only their
                // text fragments and out-of-flow children move.
                if (verticalWriting && child is InlineBox)
                {
                    Project(child, sourceX, sourceY, targetX, targetY);
                    continue;
                }

                if (verticalWriting && child.Style is { } childStyle && Block.BlockLayout.IsOutOfFlow(childStyle))
                {
                    continue;
                }

                var source = child.Frame.Translate(sourceX, sourceY);
                var start = axis switch
                {
                    BlockFragmentAxis.TopToBottom => source.Y,
                    BlockFragmentAxis.LeftToRight => source.X,
                    _ => originalSize - source.Right,
                };
                var end = start + (verticalWriting ? source.Width : source.Height);
                var firstIndex = FragmentAt(start);
                var left = double.PositiveInfinity;
                var right = double.NegativeInfinity;
                var top = double.PositiveInfinity;
                var bottom = double.NegativeInfinity;
                List<BlockFragment>? slices = null;
                for (var i = firstIndex; i < parts.Count; i++)
                {
                    var part = parts[i];
                    var from = i == firstIndex ? start : part.BlockOffset;
                    var to = part.IsLast ? end : Math.Min(end, part.BlockOffset + BlockSize(part.BorderBox));
                    var bounds = part.BorderBox;
                    var within = axis == BlockFragmentAxis.RightToLeft
                        ? bounds.Width - (to - part.BlockOffset)
                        : from - part.BlockOffset;
                    var rect = verticalWriting
                        ? new Rect(bounds.X + within, bounds.Y + source.Y, to - from, source.Height)
                        : new Rect(bounds.X + source.X, bounds.Y + within, source.Width, to - from);
                    left = Math.Min(left, rect.X);
                    right = Math.Max(right, rect.Right);
                    top = Math.Min(top, rect.Y);
                    bottom = Math.Max(bottom, rect.Bottom);
                    if (i != firstIndex || to < end)
                    {
                        (slices ??= []).Add(new BlockFragment(rect, i == firstIndex, to >= end, from - start, axis));
                    }

                    if (to >= end)
                    {
                        break;
                    }
                }

                if (slices is not null)
                {
                    for (var i = 0; i < slices.Count; i++)
                    {
                        slices[i] = slices[i] with { BorderBox = slices[i].BorderBox.Translate(-left, -top) };
                    }
                }

                child.Frame = new Rect(left - targetX, top - targetY, right - left, bottom - top);
                child.BlockFragments = slices;
                child.LaidConstraint = null;
                child.ItemLaidConstraint = null;
                if (child.Children.Count > 0)
                {
                    var dx = child.Border.Left + child.Padding.Left;
                    var dy = child.Border.Top + child.Padding.Top;
                    Project(child, source.X + dx, source.Y + dy, left + dx, top + dy);
                }
            }
        }

        void ProjectTextFragments(TextBox text, double sourceX, double sourceY, double targetX, double targetY)
        {
            for (var i = 0; i < text.Fragments.Count; i++)
            {
                var fragment = text.Fragments[i];
                var block = fragment.X + sourceX;
                if (axis == BlockFragmentAxis.RightToLeft)
                {
                    block = originalSize - block - fragment.Width;
                }
                BlockFragment? target = null;
                foreach (var part in parts)
                {
                    if (block >= part.BlockOffset && block < part.BlockOffset + BlockSize(part.BorderBox))
                    {
                        target = part;
                        break;
                    }
                }

                if (target is not { } fragmentPart)
                {
                    continue;
                }

                var within = axis == BlockFragmentAxis.RightToLeft
                    ? fragmentPart.BorderBox.Width - (block - fragmentPart.BlockOffset) - fragment.Width
                    : block - fragmentPart.BlockOffset;
                if (within < 0)
                {
                    within = 0;
                }

                var x = fragmentPart.BorderBox.X + within - targetX;
                var y = fragmentPart.BorderBox.Y + fragment.Y + sourceY - targetY;
                text.Fragments[i] = fragment with { X = x, Y = y };
            }
        }

        int FragmentAt(double offset)
        {
            var lo = 0;
            var hi = parts.Count - 1;
            while (lo < hi)
            {
                var mid = lo + (hi - lo + 1) / 2;
                if (parts[mid].BlockOffset > offset)
                {
                    hi = mid - 1;
                }
                else
                {
                    lo = mid;
                }
            }

            return lo;
        }
    }
}
