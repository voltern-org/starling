// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    // The four two-bit fields map physical sides, in CSS order. Applying
    // all flips as one permutation preserves the order of diagonal flips
    // and keeps nested anchor queries relative to their original axis.
    private readonly record struct PositionFlip(int Mapping)
    {
        private static ReadOnlySpan<PropertyId> Insets =>
            [PropertyId.Top, PropertyId.Right, PropertyId.Bottom, PropertyId.Left];

        private static ReadOnlySpan<PropertyId> Margins =>
            [PropertyId.MarginTop, PropertyId.MarginRight, PropertyId.MarginBottom, PropertyId.MarginLeft];

        public static PositionFlip Compose(ReadOnlySpan<byte> tactics, AnchorAxes parent)
        {
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.AnchorFlip(tactics, parent.Flags) is > 0 and var mapped)
            {
                return new(mapped);
            }
#endif
            var result = 256;
            for (var side = 0; side < 4; side++)
            {
                var destination = side;
                foreach (var tactic in tactics)
                {
                    if (tactic == 3)
                    {
                        destination ^= parent.XReversed != parent.YReversed ? 1 : 3;
                        continue;
                    }
                    var flipX = tactic == 4 || (tactic == 1 && parent.Vertical) || (tactic == 2 && !parent.Vertical);
                    if ((destination % 2 != 0) == flipX)
                    {
                        destination ^= 2;
                    }
                }
                result |= destination << (side * 2);
            }
            return new(result);
        }

        private int To(int side) => Mapping == 0 ? side : (Mapping >> (side * 2)) & 3;
        private bool SwapsAxes => (To(0) & 1) != 0;
        private bool Reverses(bool horizontal) => To(horizontal ? 3 : 0) is 1 or 2;

        private bool Opposes(bool horizontal, AnchorAxes axes)
        {
            var reverse = Reverses(horizontal);
            return SwapsAxes && axes.XReversed != axes.YReversed ? !reverse : reverse;
        }

        public ComputedStyle Transform(ComputedStyle style, AnchorAxes parent, AnchorAxes self)
        {
            Dictionary<PropertyId, CssValue> overrides = [];
            for (var side = 0; side < 4; side++)
            {
                var destination = To(side);
                if (side != destination)
                {
                    Set(Insets[destination], style.Get(Insets[side]));
                    Set(Margins[destination], style.Get(Margins[side]));
                }
            }
            if (SwapsAxes)
            {
                Swap(PropertyId.Width, PropertyId.Height);
                Swap(PropertyId.MinWidth, PropertyId.MinHeight);
                Swap(PropertyId.MaxWidth, PropertyId.MaxHeight);
            }
            var x = parent.Vertical ? PropertyId.AlignSelf : PropertyId.JustifySelf;
            var y = parent.Vertical ? PropertyId.JustifySelf : PropertyId.AlignSelf;
            Set(SwapsAxes ? y : x, Alignment(style.Get(x), true, parent, self));
            Set(SwapsAxes ? x : y, Alignment(style.Get(y), false, parent, self));
            if (PositionArea(style.Get(PropertyId.PositionArea), default, default, parent, self) is { } area)
            {
                var xt = TransformTrack(area.XTrack, true);
                var yt = TransformTrack(area.YTrack, false);
                if (SwapsAxes)
                {
                    (xt, yt) = (yt, xt);
                }
                var first = TrackName(xt, true);
                var second = TrackName(yt, false);
                if (xt is AreaTrack.Center or AreaTrack.All && yt is AreaTrack.Center or AreaTrack.All && !parent.Vertical)
                {
                    (first, second) = (second, first);
                }
                Set(PropertyId.PositionArea, new CssValueList([new CssKeyword(first), new CssKeyword(second)]));
            }
            return style.WithOverrides(overrides);

            void Set(PropertyId property, CssValue value)
            {
                if (style.CanApplyPositionFallback(property))
                {
                    overrides[property] = value;
                }
            }

            void Swap(PropertyId a, PropertyId b)
            {
                Set(a, style.Get(b));
                Set(b, style.Get(a));
            }
        }

        private AreaTrack TransformTrack(AreaTrack track, bool horizontal) => !Reverses(horizontal) ? track : track switch
        {
            AreaTrack.Low => AreaTrack.High,
            AreaTrack.High => AreaTrack.Low,
            AreaTrack.SpanLow => AreaTrack.SpanHigh,
            AreaTrack.SpanHigh => AreaTrack.SpanLow,
            _ => track,
        };

        private static string TrackName(AreaTrack track, bool horizontal) => track switch
        {
            AreaTrack.Low => horizontal ? "left" : "top",
            AreaTrack.High => horizontal ? "right" : "bottom",
            AreaTrack.SpanLow => horizontal ? "span-left" : "span-top",
            AreaTrack.SpanHigh => horizontal ? "span-right" : "span-bottom",
            AreaTrack.Center => "center",
            _ => "span-all",
        };

        private CssValue Alignment(CssValue value, bool horizontal, AnchorAxes parent, AnchorAxes self)
        {
            if (value is CssValueList { Values: [var qualifier, CssKeyword position] })
            {
                return new CssValueList([qualifier, Alignment(position, horizontal, parent, self)]);
            }
            if (value is not CssKeyword keyword)
            {
                return value;
            }
            var reverse = Opposes(horizontal, parent);
            var own = Opposes(horizontal, self);
            var changed = keyword.Name switch
            {
                "start" or "flow-start" or "flex-start" when reverse => "end",
                "end" or "flow-end" or "flex-end" when reverse => "start",
                "self-start" when own => "self-end",
                "self-end" when own => "self-start",
                "left" when Reverses(horizontal) => "right",
                "right" when Reverses(horizontal) => "left",
                _ => null,
            };
            return changed is null ? value : new CssKeyword(changed);
        }

        public PropertyId Source(PropertyId property)
        {
            if (Mapping == 0)
            {
                return property;
            }
            for (var i = 0; i < 4; i++)
            {
                if (Insets[To(i)] == property)
                {
                    return Insets[i];
                }
                if (Margins[To(i)] == property)
                {
                    return Margins[i];
                }
            }
            return !SwapsAxes ? property : property switch
            {
                PropertyId.Width => PropertyId.Height,
                PropertyId.Height => PropertyId.Width,
                PropertyId.MinWidth => PropertyId.MinHeight,
                PropertyId.MinHeight => PropertyId.MinWidth,
                PropertyId.MaxWidth => PropertyId.MaxHeight,
                PropertyId.MaxHeight => PropertyId.MaxWidth,
                _ => property,
            };
        }

        public string Dimension(string dimension) => !SwapsAxes ? dimension : dimension switch
        {
            "width" => "height",
            "height" => "width",
            "inline" => "block",
            "block" => "inline",
            "self-inline" => "self-block",
            "self-block" => "self-inline",
            _ => dimension,
        };

        public string Side(string side, ref double fraction, bool horizontal, AnchorAxes parent, AnchorAxes self)
        {
            if (Mapping == 0)
            {
                return side;
            }
            var physical = side switch { "top" => 0, "right" => 1, "bottom" => 2, "left" => 3, _ => -1 };
            if (physical >= 0)
            {
                return To(physical) switch { 0 => "top", 1 => "right", 2 => "bottom", _ => "left" };
            }
            var sourceX = horizontal != SwapsAxes;
            if (Opposes(sourceX, parent))
            {
                if (side == "percentage")
                {
                    fraction = 1 - fraction;
                }
                else if (side is "start" or "end")
                {
                    return side == "start" ? "end" : "start";
                }
            }
            if (Opposes(sourceX, self) && side is "self-start" or "self-end")
            {
                return side == "self-start" ? "self-end" : "self-start";
            }
            return side;
        }
    }
}
