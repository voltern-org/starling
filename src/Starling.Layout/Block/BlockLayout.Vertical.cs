// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal sealed partial class BlockLayout
{
    private double LayoutVerticalBlocks(Box.Box parent, double width, double inlineSize, string mode, bool measure, bool reuseHeight)
    {
        var blockReversed = mode is "vertical-rl" or "sideways-rl";
        var inlineReversed = (parent.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr");
        var cursor = 0d;
        var after = default(MarginStrut);
        foreach (var child in parent.Children)
        {
            _abort.ThrowIfCancellationRequested();
            if (IsOutOfFlow(child.Style))
            {
                child.SetStaticPosition(blockReversed ? width - cursor : cursor, inlineReversed ? inlineSize : 0,
                    fromRight: blockReversed, fromBottom: inlineReversed);
                continue;
            }

            ResolveBoxModel(child, inlineSize);
            var margin = child.Margin;
            var before = blockReversed ? margin.Right : margin.Left;
            cursor += after.Append(MarginStrut.Of(before)).Collapsed;
            after = MarginStrut.Of(blockReversed ? margin.Left : margin.Right);
            double borderWidth, borderHeight;
            if (child is ImageBox image)
            {
                var size = _inline.ResolveBlockReplacedSize(image, width, inlineSize);
                borderWidth = size.Width + child.Padding.Horizontal + child.Border.Horizontal;
                borderHeight = size.Height + child.Padding.Vertical + child.Border.Vertical;
            }
            else
            {
                var availableHeight = Math.Max(0, inlineSize - margin.Vertical - child.Padding.Vertical - child.Border.Vertical);
                var contentHeight = ClampedHeight(child, inlineSize) ?? ClampHeight(child, availableHeight, inlineSize);
                var contentWidth = ContentWidth(child, width, TransferredWidth(child, contentHeight),
                    availableWidth: child.Children.Count == 0 ? 0 : width);
                borderWidth = contentWidth + child.Padding.Horizontal + child.Border.Horizontal;
                borderHeight = LayoutAtWidth(child, contentWidth, contentHeight, inlineSize, measure, reuseHeight, floats: null);
            }

            // Translate the logical start edges into parent-relative coordinates.
            var inlineStart = inlineReversed ? inlineSize - margin.Bottom - borderHeight : margin.Top;
            var x = blockReversed ? width - cursor - borderWidth : cursor;
            child.Frame = new Rect(x, inlineStart, borderWidth, borderHeight);
            cursor += borderWidth;
            child.LaidConstraint = null;
        }

        return inlineSize;
    }
}
