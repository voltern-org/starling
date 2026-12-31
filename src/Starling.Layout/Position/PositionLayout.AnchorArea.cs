// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Values;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private enum AreaAlignment { Low, Center, High, AnchorCenter }
    private enum AreaTrack { Low, Center, High, SpanLow, SpanHigh, All }
    private readonly record struct AnchorArea(Rect Bounds, AreaAlignment X, AreaAlignment Y,
        AreaTrack XTrack, AreaTrack YTrack);

    private readonly record struct AnchorAxes(bool Vertical, bool XReversed, bool YReversed)
    {
        public static AnchorAxes Of(ComputedStyle? style)
        {
            var mode = ModeOf(style);
            var (x, y) = ReversedAxes(mode, style);
            return new(mode is not WritingMode.HorizontalTb, x, y);
        }

        public int Flags => (Vertical ? 1 : 0) | (XReversed ? 2 : 0) | (YReversed ? 4 : 0);
    }

    // CSS Anchor Positioning 1 §3.1. The grid reaches at least as far
    // as the anchor box when it extends beyond its containing block.
    private static AnchorArea? PositionArea(CssValue area, Rect cb, Rect anchor, AnchorAxes parent, AnchorAxes self)
    {
        var (first, second) = area switch
        {
            CssKeyword single => (single.Name, "none"),
            CssValueList { Values: [CssKeyword a, CssKeyword b] } => (a.Name, b.Name),
            _ => ("none", "none"),
        };
        if (first == "none")
        {
            return null;
        }
#if STARLING_BLOOD_ENGINE
        Span<double> values = [cb.X, cb.Y, cb.Width, cb.Height, anchor.X, anchor.Y, anchor.Width, anchor.Height];
        if (Starling.Codecs.BloodNative.AnchorArea(first, second, parent.Flags | (self.Flags << 3), values) is { } valid)
        {
            return valid ? new AnchorArea(new Rect(values[0], values[1], values[2], values[3]),
                (AreaAlignment)values[4], (AreaAlignment)values[5], (AreaTrack)values[6], (AreaTrack)values[7]) : null;
        }
#endif
        bool? IsHorizontal(ReadOnlySpan<char> token)
        {
            var axes = Strip(ref token);
            if (token.StartsWith("block-", StringComparison.Ordinal))
            {
                return axes.Vertical;
            }
            if (token.StartsWith("inline-", StringComparison.Ordinal))
            {
                return !axes.Vertical;
            }
            return token switch
            {
                "left" or "right" or "x-start" or "x-end" => true,
                "top" or "bottom" or "y-start" or "y-end" => false,
                _ => null,
            };
        }

        AnchorAxes Strip(ref ReadOnlySpan<char> token)
        {
            if (token.StartsWith("span-", StringComparison.Ordinal))
            {
                token = token[5..];
            }
            if (token.StartsWith("self-", StringComparison.Ordinal))
            {
                token = token[5..];
                return self;
            }
            return parent;
        }

        AreaTrack Track(ReadOnlySpan<char> token, bool horizontal)
        {
            if (token is "center" or "span-all")
            {
                return token is "center" ? AreaTrack.Center : AreaTrack.All;
            }
            var span = token.StartsWith("span-", StringComparison.Ordinal);
            var axes = Strip(ref token);
            var reverse = horizontal ? axes.XReversed : axes.YReversed;
            var high = token switch
            {
                "left" or "top" => false,
                "right" or "bottom" => true,
                _ => token.EndsWith("end", StringComparison.Ordinal) != reverse,
            };
            return span
                ? high ? AreaTrack.SpanHigh : AreaTrack.SpanLow
                : high ? AreaTrack.High : AreaTrack.Low;
        }

        var firstAxis = IsHorizontal(first);
        if (second == "none")
        {
            second = firstAxis.HasValue ? "span-all" : first;
        }
        var own = first.Contains("self-", StringComparison.Ordinal) || second.Contains("self-", StringComparison.Ordinal);
        var xFirst = firstAxis ?? !IsHorizontal(second) ?? (own ? self.Vertical : parent.Vertical);
        var xTrack = Track(xFirst ? first : second, true);
        var yTrack = Track(xFirst ? second : first, false);
        var x = Axis(xTrack, cb.X, cb.Right, anchor.X, anchor.Right);
        var y = Axis(yTrack, cb.Y, cb.Bottom, anchor.Y, anchor.Bottom);
        return new AnchorArea(new Rect(x.Low, y.Low, x.High - x.Low, y.High - y.Low), x.Alignment, y.Alignment, xTrack, yTrack);

        static (double Low, double High, AreaAlignment Alignment) Axis(
            AreaTrack track, double low, double high, double anchorLow, double anchorHigh)
        {
            low = Math.Min(low, anchorLow);
            high = Math.Max(high, anchorHigh);
            return track switch
            {
                AreaTrack.Low => (low, anchorLow, AreaAlignment.High),
                AreaTrack.High => (anchorHigh, high, AreaAlignment.Low),
                AreaTrack.SpanLow => (low, anchorHigh, AreaAlignment.High),
                AreaTrack.SpanHigh => (anchorLow, high, AreaAlignment.Low),
                AreaTrack.Center => (anchorLow, anchorHigh, AreaAlignment.Center),
                _ => (low, high, AreaAlignment.AnchorCenter),
            };
        }
    }
}
