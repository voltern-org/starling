// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private readonly record struct StaticAxis(double Anchor, double Fraction, double Space)
    {
        public double Available(double? low, double? high, double extent)
            => low.HasValue || high.HasValue ? extent - (low ?? 0) - (high ?? 0) : Space;

        public static StaticAxis AtEdge(double edge, bool fromHigh, double start, double extent)
            => new(edge, fromHigh ? 1 : 0, fromHigh ? edge - start : start + extent - edge);
    }

    // CSS Position 3 §§3.5.1–3.5.3. The hypothetical parent determines
    // the rectangle and alignment axes. The actual containing block limits
    // the available space for automatic sizing.
    private (StaticAxis X, StaticAxis Y) StaticPosition(Box.Box box, PositionedProps props, Rect cb,
        double parentX, double parentY, ComputedStyle? initialStyle)
    {
        var autoX = !props.Left.Resolve(cb.Width).HasValue && !props.Right.Resolve(cb.Width).HasValue;
        var autoY = !props.Top.Resolve(cb.Height).HasValue && !props.Bottom.Resolve(cb.Height).HasValue;
        if ((!autoX && !autoY) || box.Parent is not { } parent || box.Style is not { } style)
        {
            return (StaticAxis.AtEdge(parentX + box.StaticX, box.StaticFromRight, cb.X, cb.Width),
                StaticAxis.AtEdge(parentY + box.StaticY, box.StaticFromBottom, cb.Y, cb.Height));
        }

        var topLayer = box.InTopLayer;
        var parentStyle = topLayer ? initialStyle : parent.Style;
        var mode = ModeOf(parentStyle);
        var horizontal = mode is WritingMode.HorizontalTb;
        var inlineLevel = BlockLayout.IsInlineLevelOutOfFlow(box);
        var (staticX, staticY) = (box.StaticX, box.StaticY);
        var blockReversed = !horizontal && mode is WritingMode.VerticalRl or WritingMode.SidewaysRl;
        if (!inlineLevel && parent is InlineBox && box.StaticLineSize > 0
            && style.Get(PropertyId.AlignSelf) is CssKeyword { Name: "auto" or "normal" }
            && IsReversed(parent.Style) != IsReversed(InlineFormattingRoot(parent).Style)
            && HasPrecedingContentOnLine(InlineFormattingRoot(parent), box, !horizontal, blockReversed,
                horizontal ? staticY : staticX))
        {
            // A block-level hypothetical box after text starts on the next
            // line even when its inline parent has the opposite direction.
            if (horizontal)
            {
                staticY += box.StaticLineSize;
            }
            else if (blockReversed)
            {
                staticX -= box.StaticLineSize;
            }
            else
            {
                staticX += box.StaticLineSize;
            }
        }
        var fromRight = box.StaticFromRight;
        var fromBottom = box.StaticFromBottom;
        if (inlineLevel && parent is InlineBox)
        {
            // The inline pass records the visual start of the hypothetical
            // box, so that coordinate is its left or top edge, not its end.
            if (horizontal)
            {
                fromRight = false;
            }
            else
            {
                fromBottom = false;
            }
        }
        var x = StaticAxis.AtEdge(parentX + staticX, fromRight, cb.X, cb.Width);
        var y = StaticAxis.AtEdge(parentY + staticY, fromBottom, cb.Y, cb.Height);
        var grid = !topLayer && parent.Kind != BoxKind.AnonymousBlock && BlockLayout.IsGridContainer(parentStyle);
        if (!topLayer && parent.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(parentStyle))
        {
            // Flex layout aligns the hypothetical sole item at its final size.
            return (x, y);
        }

        var inline = !topLayer && !grid && (parent is InlineBox { Metrics: not null } || BlockLayout.IsInlineLevelOutOfFlow(box));
        var width = Math.Max(0, parent.Frame.Width - parent.Border.Horizontal - parent.Padding.Horizontal);
        var height = Math.Max(0, parent.Frame.Height - parent.Border.Vertical - parent.Padding.Vertical);
        var rectangle = topLayer ? _initialContainingBlock
            : grid ? ReferenceEquals(parent, box.ContainingBlockBox) ? cb : new Rect(parentX, parentY, width, height)
            : horizontal
                ? inline ? new Rect(x.Anchor, y.Anchor, 0, box.StaticLineSize) : new Rect(parentX, y.Anchor, width, 0)
                : inline ? new Rect(x.Anchor - (box.StaticFromRight ? box.StaticLineSize : 0), y.Anchor, box.StaticLineSize, 0)
                    : new Rect(x.Anchor, parentY, 0, height);
        var (reverseX, reverseY) = ReversedAxes(mode, parentStyle);
        if (inline)
        {
            // Use the base direction of the line, not the direction of
            // the individual inline run that contains the static box.
            (reverseX, reverseY) = (box.StaticFromRight, box.StaticFromBottom);
        }
        var (selfX, selfY) = ReversedAxes(ModeOf(style), style);
        if (autoX)
        {
            x = Axis(x, horizontal, reverseX, selfX, rectangle.X, rectangle.Width, cb.X, cb.Width);
        }
        if (autoY)
        {
            y = Axis(y, !horizontal, reverseY, selfY, rectangle.Y, rectangle.Height, cb.Y, cb.Height);
        }
        return (x, y);

        StaticAxis Axis(StaticAxis original, bool inlineAxis, bool reverse, bool self,
            double low, double span, double start, double extent)
        {
            var value = style.Get(inlineAxis ? PropertyId.JustifySelf : PropertyId.AlignSelf);
            if (value is CssKeyword { Name: "auto" } && !topLayer && (grid || (inlineAxis && !inline)))
            {
                // Only inherit an item alignment that would have applied
                // to the hypothetical in-flow child.
                value = parentStyle?.Get(inlineAxis ? PropertyId.JustifyItems : PropertyId.AlignItems) ?? value;
            }
            var alignment = ResolveAlignment(value, inlineAxis, reverse, self, mode);
            if (alignment.Position is null && !topLayer)
            {
                return original;
            }
#if STARLING_BLOOD_ENGINE
            Span<double> sizes = [low, span, start, extent];
            if (Starling.Codecs.BloodNative.StaticAlignment(alignment.Position ?? "start", (int)alignment.Edges, sizes) is { } valid)
            {
                return valid ? new StaticAxis(sizes[0], sizes[1], sizes[2]) : original;
            }
#endif
            var fraction = alignment.Fraction();
            var anchor = low + fraction * span;
            var before = anchor - start;
            var after = extent - before;
            var available = fraction switch
            {
                1 => before,
                0 => after,
                _ => 2 * Math.Abs(Math.Min(before, after)),
            };
            return new StaticAxis(anchor, fraction, Math.Max(0, available));
        }
    }

    private static bool IsReversed(ComputedStyle? style)
        => style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };

    private static Box.Box InlineFormattingRoot(Box.Box parent)
    {
        var root = parent;
        while (root is InlineBox && root.Parent is { } next)
        {
            root = next;
        }

        return root;
    }

    private static bool HasPrecedingContentOnLine(Box.Box root, Box.Box target, bool vertical, bool reversed, double blockCoordinate)
    {
        var found = false;
        var stack = new Stack<Box.Box>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            if (ReferenceEquals(node, target))
            {
                return found;
            }

            if (node is TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    var block = vertical ? reversed ? fragment.X + fragment.Width : fragment.X : fragment.Y;
                    if (fragment.Text.Length > 0 && fragment.Width > 0 && fragment.Height > 0
                        && Math.Abs(block - blockCoordinate) < 0.01)
                    {
                        found = true;
                    }
                }

                continue;
            }

            if (node.Style is { } nodeStyle && (BlockLayout.IsOutOfFlow(nodeStyle) || BlockLayout.IsFloat(nodeStyle)))
            {
                continue;
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        return false;
    }
}
