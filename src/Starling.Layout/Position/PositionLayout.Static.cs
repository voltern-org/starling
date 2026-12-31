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
        var x = StaticAxis.AtEdge(parentX + box.StaticX, box.StaticFromRight, cb.X, cb.Width);
        var y = StaticAxis.AtEdge(parentY + box.StaticY, box.StaticFromBottom, cb.Y, cb.Height);
        var autoX = !props.Left.Resolve(cb.Width).HasValue && !props.Right.Resolve(cb.Width).HasValue;
        var autoY = !props.Top.Resolve(cb.Height).HasValue && !props.Bottom.Resolve(cb.Height).HasValue;
        if ((!autoX && !autoY) || box.Parent is not { } parent || box.Style is not { } style)
        {
            return (x, y);
        }

        var topLayer = box.InTopLayer;
        var parentStyle = topLayer ? initialStyle : parent.Style;
        var mode = ModeOf(parentStyle);
        var horizontal = mode is WritingMode.HorizontalTb;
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
}
