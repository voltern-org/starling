// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    [Flags]
    private enum AlignmentEdges
    {
        None = 0,
        ParentStartHigh = 1,
        SelfStartHigh = 2,
        Unsafe = 4,
        LastBaseline = 8,
        LineLeftHigh = 16,
        Scrollable = 32,
    }

    // CSS Position 3 §§4.1–4.3. The containing block selects the axes.
    // Self-relative edges use the item's parallel axis, which can differ.
    private (AxisAlignment X, AxisAlignment Y) PositionedAlignment(
        Box.Box box, PositionKind kind, WritingMode mode, ComputedStyle? containingStyle)
    {
        var (reverseX, reverseY) = ReversedAxes(mode, containingStyle);
        var (selfX, selfY) = ReversedAxes(ModeOf(box.Style), box.Style);
        var horizontal = mode is WritingMode.HorizontalTb;
        var scrollable = kind is PositionKind.Absolute && !box.InTopLayer
            && (box.ContainingBlockBox is { } cb ? StickyLayout.IsScrollContainer(cb) : box.Parent is not null);
        var stretchNormal = box is not ImageBox && !Table.TableLayout.IsTable(box);
        var limit = kind is PositionKind.Fixed ? FixedScrollableOverflowLimit(box) : null;
        return (Axis(xAxis: true, reverseX, selfX), Axis(xAxis: false, reverseY, selfY));

        AxisAlignment Axis(bool xAxis, bool reverse, bool self)
        {
            var inline = xAxis == horizontal;
            var alignment = ResolveAlignment(box.Style?.Get(inline ? PropertyId.JustifySelf : PropertyId.AlignSelf),
                inline, reverse, self, mode, scrollable, stretchNormal);
            if (limit is { } area && !alignment.ExplicitOverflow)
            {
                alignment = alignment with { OverflowLimit = xAxis ? (area.X, area.Right) : (area.Y, area.Bottom) };
            }
            return alignment;
        }
    }

    // CSS Align 3 §4.4.1.2: a fixed-positioned box with default overflow
    // alignment and a default anchor that scrolls with the content uses the
    // scroll container's scrollable overflow area as its overflow limit rect.
    private Rect? FixedScrollableOverflowLimit(Box.Box box)
    {
        if (!box.FixedToViewport || box.InTopLayer || box.AnchorLayout?.Anchor is not { } anchor
            || anchor.FixedToViewport || StickyLayout.ScrollContainerOf(anchor) is not null)
        {
            return null;
        }

        var root = box;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        var local = _initialContainingBlock;
        var frame = NaturalFrameOf(root);
        var left = Math.Min(local.X, Math.Min(frame.X, frame.X - root.Margin.Left));
        var top = Math.Min(local.Y, Math.Min(frame.Y, frame.Y - root.Margin.Top));
        var right = Math.Max(local.Right, Math.Max(frame.Right, frame.Right + root.Margin.Right));
        var bottom = Math.Max(local.Bottom, Math.Max(frame.Bottom, frame.Bottom + root.Margin.Bottom));
        return new Rect(left, top, right - left, bottom - top);
    }

    private static AxisAlignment ResolveAlignment(CssValue? value, bool inline, bool reverse, bool self,
        WritingMode mode, bool scrollable = false, bool stretchNormal = false)
    {
        var (keyword, qualifier) = value switch
        {
            CssKeyword single => (single.Name, null),
            CssValueList { Values: [CssKeyword first, CssKeyword second] } => (second.Name, first.Name),
            _ => (null, null),
        };
        if (keyword == "anchor-center")
        {
            keyword = "center";
        }
        var normal = keyword is null or "auto" or "normal" or "legacy";
        var edges = (reverse ? AlignmentEdges.ParentStartHigh : AlignmentEdges.None)
            | (self ? AlignmentEdges.SelfStartHigh : AlignmentEdges.None)
            | (qualifier == "unsafe" ? AlignmentEdges.Unsafe : AlignmentEdges.None)
            | (qualifier == "last" ? AlignmentEdges.LastBaseline : AlignmentEdges.None)
            | (inline && mode is WritingMode.SidewaysLr ? AlignmentEdges.LineLeftHigh : AlignmentEdges.None)
            | (scrollable ? AlignmentEdges.Scrollable : AlignmentEdges.None);
        return new(normal ? null : keyword, edges, inline, normal ? stretchNormal : keyword == "stretch")
        {
            ExplicitOverflow = qualifier is "safe" or "unsafe",
        };
    }

    private readonly record struct AxisAlignment(string? Position, AlignmentEdges Edges, bool Inline, bool Stretch,
        double Before = 0, double After = 0, double? Target = null, bool IgnoreAutoMargins = false)
    {
        public bool ExplicitOverflow { get; init; }

        public (double Start, double End)? OverflowLimit { get; init; }

        public bool Reversed => (Edges & AlignmentEdges.ParentStartHigh) != 0;

        public double Fraction()
        {
            if (Position == "center")
            {
                return 0.5;
            }
            var high = Position switch
            {
                "end" or "flex-end" or "flow-end" => !Reversed,
                "self-start" => (Edges & AlignmentEdges.SelfStartHigh) != 0,
                "self-end" => (Edges & AlignmentEdges.SelfStartHigh) == 0,
                "left" => (Edges & AlignmentEdges.LineLeftHigh) != 0,
                "right" => (Edges & AlignmentEdges.LineLeftHigh) == 0,
                "baseline" => Reversed != ((Edges & AlignmentEdges.LastBaseline) != 0),
                _ => Reversed,
            };
            return high ? 1 : 0;
        }

        public double Coordinate(double extent, double lowInset, double highInset, double marginBox)
        {
            if (Position is null)
            {
                return Reversed ? extent - highInset - marginBox : lowInset;
            }
            // Overflow alignment uses the original containing block, even
            // when position-area reduced the available space for sizing.
            extent += Before + After;
            lowInset += Before;
            highInset += After;
#if STARLING_BLOOD_ENGINE
            Span<double> sizes = [extent, lowInset, highInset, marginBox, Target ?? 0];
            var flags = (int)Edges | (Target.HasValue ? 64 : 0);
            if (OverflowLimit is null && Starling.Codecs.BloodNative.AbsoluteAlignment(Position, flags, sizes) is { } valid)
            {
                return (valid ? sizes[0] : lowInset) - Before;
            }
#endif
            var low = lowInset;
            var high = extent - highInset;
            if (high < low)
            {
                // The weaker inset yields to preserve the logical start.
                low = high = Reversed ? high : low;
            }

            var free = high - low - marginBox;
            var offset = low + Fraction() * free;
            if (Target is { } target)
            {
                var far = high - marginBox;
                offset = Math.Clamp(target - marginBox / 2, Math.Min(low, far), Math.Max(low, far));
            }

            // CSS Align 3 §4.4.1.2. Prefer the requested position if the
            // margin box fits in the union of the original and inset boxes.
            if (free < 0 && (Edges & AlignmentEdges.Unsafe) == 0)
            {
                var first = Math.Min(0, low);
                var last = Math.Max(extent, high) - marginBox;
                if (OverflowLimit is { } limit)
                {
                    first = Math.Min(first, limit.Start);
                    last = Math.Max(last, limit.End - marginBox);
                }
                if ((Edges & AlignmentEdges.Scrollable) != 0)
                {
                    offset = Reversed ? Math.Min(offset, last) : Math.Max(offset, first);
                }
                else
                {
                    offset = first <= last ? Math.Clamp(offset, first, last) : Reversed ? last : first;
                }
            }
            return (double.IsFinite(offset) ? offset : lowInset) - Before;
        }
    }
}
