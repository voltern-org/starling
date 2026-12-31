// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Position;

// CSSOM needs the resolved queries and percentage basis from the latest
// layout. Keep the original style available for subsequent positioning.
internal sealed record AnchorLayoutStyle(ComputedStyle Style, Rect ContainingBlock, bool ZeroX, bool ZeroY,
    Box.Box? Anchor = null, bool ReferencesDefault = false, int Option = -2, bool FollowsX = false, bool FollowsY = false)
{
    public bool AppliesTo(string property)
    {
        if (!PropertyRegistry.TryGetPropertyId(property, out var id))
        {
            return false;
        }
        return StyleEngine.PhysicalProperty(Style, id) is PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left
            or PropertyId.Width or PropertyId.Height or PropertyId.MinWidth or PropertyId.MinHeight or PropertyId.MaxWidth or PropertyId.MaxHeight
            or PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft
            or PropertyId.AlignSelf or PropertyId.JustifySelf or PropertyId.PositionAnchor or PropertyId.PositionArea;
    }
}

internal sealed partial class PositionLayout
{
    private static ReadOnlySpan<PropertyId> QueryProperties =>
    [
        PropertyId.Top, PropertyId.Right, PropertyId.Bottom, PropertyId.Left,
        PropertyId.Width, PropertyId.Height, PropertyId.MinWidth, PropertyId.MinHeight,
        PropertyId.MaxWidth, PropertyId.MaxHeight, PropertyId.MarginTop, PropertyId.MarginRight,
        PropertyId.MarginBottom, PropertyId.MarginLeft,
    ];

    private AnchorPlacement? ResolveAnchors(Box.Box box, ComputedStyle? containingStyle,
        ref PositionedProps props, ref Rect cb, PositionFlip flip = default)
    {
        if (box.Style is not { } style)
        {
            return null;
        }

        var region = style.Get(PropertyId.PositionArea);
        var justify = IsAnchorCenter(style.Get(PropertyId.JustifySelf));
        var align = IsAnchorCenter(style.Get(PropertyId.AlignSelf));
        var referencesDefault = justify || align || region is not CssKeyword { Name: "none" };
        if (!referencesDefault && style.Get(PropertyId.PositionAnchor) is CssKeyword { Name: "auto" or "normal" or "none" }
            && (box.Element is null || Starling.Dom.HtmlPopover.ImplicitAnchor(box.Element) is null) && !HasQuery(style))
        {
            return null;
        }

        var index = Anchors(box);
        var anchor = index.Default(box);
        if (anchor is not null && !box.FixedToViewport)
        {
            cb = ScrollableBlock(box.ContainingBlockBox, index.Root, cb);
        }
        var original = cb;
        var parent = AnchorAxes.Of(containingStyle);
        var self = AnchorAxes.Of(style);
        Rect? bounds = anchor is null ? null : AnchorBounds(anchor, box);
        var area = bounds is { } reference ? PositionArea(region, cb, reference, parent, self) : null;
        if (area is { } chosen)
        {
            cb = chosen.Bounds;
        }

        var followsX = area is { XTrack: not AreaTrack.All } || (parent.Vertical ? align : justify);
        var followsY = area is { YTrack: not AreaTrack.All } || (parent.Vertical ? justify : align);
        Dictionary<PropertyId, CssValue>? resolved = null;
        foreach (var property in QueryProperties)
        {
            var value = style.Get(property);
            if (AnchorQueries.Contains(value))
            {
                (resolved ??= [])[property] = ResolveQuery(box, style, property, value, index, anchor, bounds, cb, parent, self,
                    style.CanApplyPositionFallback(property) ? flip : default, out var usesDefault, out var follows);
                referencesDefault |= usesDefault;
                if (follows)
                {
                    followsX |= property is PropertyId.Left or PropertyId.Right;
                    followsY |= property is PropertyId.Top or PropertyId.Bottom;
                }
            }
        }
        if (resolved is not null)
        {
            box.Style = style.WithOverrides(resolved);
            props = PositionParser.Parse(box.Style, _viewport);
        }
        if (bounds is not { } rect || (area is null && !justify && !align))
        {
            if (resolved is not null || anchor is not null || referencesDefault)
            {
                box.AnchorLayout = new(box.Style, cb, false, false, anchor, referencesDefault, FollowsX: followsX, FollowsY: followsY);
            }
            return null;
        }

        // CSS Anchor Positioning §4. Use zero insets for sizing. Preserve
        // which sides were auto for the default alignment in each axis.
        var x = parent.Vertical ? align : justify;
        var y = parent.Vertical ? justify : align;
        box.AnchorLayout = new(box.Style, cb, area is not null || x, area is not null || y, anchor,
            referencesDefault, FollowsX: followsX, FollowsY: followsY);
        var placement = new AnchorPlacement(original, rect, area, x, y, props);
        if (area is not null || x)
        {
            props = props with { Left = Definite(props.Left), Right = Definite(props.Right) };
        }
        if (area is not null || y)
        {
            props = props with { Top = Definite(props.Top), Bottom = Definite(props.Bottom) };
        }
        return placement;

        static Inset Definite(Inset inset) => Auto(inset) ? Inset.Pixels(0) : inset;

        static bool IsAnchorCenter(CssValue value)
            => value is CssKeyword { Name: "anchor-center" } or CssValueList { Values: [_, CssKeyword { Name: "anchor-center" }] };

        static bool HasQuery(ComputedStyle style)
        {
            foreach (var property in QueryProperties)
            {
                if (AnchorQueries.Contains(style.Get(property)))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static bool Auto(Inset inset) => inset.Value is null or CssKeyword { Name: "auto" };

    private readonly record struct AnchorPlacement(Rect Original, Rect Anchor, AnchorArea? Area, bool CenterX,
        bool CenterY, PositionedProps Props)
    {
        public AxisAlignment Apply(AxisAlignment alignment, bool horizontal)
        {
            var center = horizontal ? CenterX : CenterY;
            if (!center && Area is null)
            {
                return alignment;
            }
            var bounds = Area?.Bounds ?? Original;
            var before = horizontal ? bounds.X - Original.X : bounds.Y - Original.Y;
            var after = horizontal ? Original.Right - bounds.Right : Original.Bottom - bounds.Bottom;
            if (alignment.Position is null && Area is { } area)
            {
                var kind = horizontal ? area.X : area.Y;
                var lowAuto = Auto(horizontal ? Props.Left : Props.Top);
                var highAuto = Auto(horizontal ? Props.Right : Props.Bottom);
                if (lowAuto != highAuto)
                {
                    kind = lowAuto ? AreaAlignment.High : AreaAlignment.Low;
                    alignment = alignment with { Edges = alignment.Edges | AlignmentEdges.Unsafe };
                }
                center = kind == AreaAlignment.AnchorCenter;
                var position = kind is AreaAlignment.Center or AreaAlignment.AnchorCenter ? "center"
                    : (kind == AreaAlignment.High) == alignment.Reversed ? "start" : "end";
                alignment = alignment with { Position = position, Stretch = false };
            }
            var target = horizontal ? Anchor.X - Original.X + Anchor.Width / 2 : Anchor.Y - Original.Y + Anchor.Height / 2;
            return alignment with { Before = before, After = after, Target = center ? target : null, IgnoreAutoMargins = true };
        }
    }

    private CssValue ResolveQuery(Box.Box box, ComputedStyle style, PropertyId property, CssValue value,
        AnchorIndex index, Box.Box? defaultAnchor, Rect? bounds, Rect cb, AnchorAxes parent, AnchorAxes self,
        PositionFlip flip, out bool referencesDefault, out bool followsScroll)
    {
        var horizontal = property is PropertyId.Left or PropertyId.Right or PropertyId.Width or PropertyId.MinWidth
            or PropertyId.MaxWidth or PropertyId.MarginLeft or PropertyId.MarginRight;
        var usesDefault = false;
        var follows = false;
        var result = AnchorQueries.Resolve(value, Pixels);
        referencesDefault = usesDefault;
        followsScroll = follows;
        return result ?? PropertyRegistry.InitialValue(property);

        double? Pixels(CssValue query)
        {
            var name = query is CssAnchor inset ? inset.Name : ((CssAnchorSize)query).Name;
            usesDefault |= name is null;
            var source = name is null ? defaultAnchor : index.Find(box, name, style.AnchorTree(flip.Source(property)));
            if (source is null)
            {
                return null;
            }
            var sameScroller = defaultAnchor is not null && (source == defaultAnchor
                || NearestScroller(source, horizontal) == NearestScroller(defaultAnchor, horizontal));
            var anchor = source == defaultAnchor && bounds is { } current ? current
                : sameScroller ? AnchorBounds(source, box) : AnchorIndex.Bounds(source, box.ContainingBlockBox);
            if (query is CssAnchorSize size)
            {
                return AnchorSize(flip.Dimension(size.Dimension ?? "auto"), anchor, horizontal, parent.Vertical, self.Vertical);
            }
            var side = ((CssAnchor)query).Side;
            var percent = side switch
            {
                CssKeyword => 0d,
                CssPercentage p => p.Value / 100,
                CssCalc calc => BlockLayout.ResolveCalcPx(calc, 1, _viewport),
                _ => null,
            };
            if (percent is not { } fraction)
            {
                return null;
            }
            var edge = flip.Side(side is CssKeyword keyword ? keyword.Name : "percentage", ref fraction, horizontal, parent, self);
            var pixels = AnchorInset(edge, fraction, anchor, cb, horizontal,
                property is PropertyId.Right or PropertyId.Bottom, horizontal ? parent.XReversed : parent.YReversed,
                horizontal ? self.XReversed : self.YReversed);
            follows |= pixels is not null && sameScroller;
            return pixels;
        }
    }

    private static Box.Box? NearestScroller(Box.Box box, bool horizontal)
    {
        var property = horizontal ? PropertyId.OverflowX : PropertyId.OverflowY;
        for (var ancestor = box.ContainingBlockBox; ancestor is not null; ancestor = ancestor.ContainingBlockBox)
        {
            if (ancestor.Style?.Get(property) is CssKeyword { Name: "scroll" or "auto" or "hidden" })
            {
                return ancestor;
            }
        }
        return null;
    }

    private static double? AnchorSize(string side, Rect anchor, bool horizontal, bool vertical, bool selfVertical)
    {
#if STARLING_BLOOD_ENGINE
        var flags = 16 | (horizontal ? 1 : 0) | (vertical ? 32 : 0) | (selfVertical ? 64 : 0);
        Span<double> values = [anchor.X, anchor.Y, anchor.Width, anchor.Height, 0];
        if (Starling.Codecs.BloodNative.AnchorQuery(side, flags, values) is { } valid)
        {
            return valid ? values[0] : null;
        }
#endif
        return side switch
        {
            "auto" => horizontal ? anchor.Width : anchor.Height,
            "width" => anchor.Width,
            "height" => anchor.Height,
            "inline" => vertical ? anchor.Height : anchor.Width,
            "block" => vertical ? anchor.Width : anchor.Height,
            "self-inline" => selfVertical ? anchor.Height : anchor.Width,
            "self-block" => selfVertical ? anchor.Width : anchor.Height,
            _ => null,
        };
    }

    private static double? AnchorInset(string side, double fraction, Rect anchor, Rect cb,
        bool horizontal, bool high, bool reverse, bool selfReverse)
    {
        var origin = horizontal ? cb.X : cb.Y;
        var extent = horizontal ? cb.Width : cb.Height;
        var start = horizontal ? anchor.X : anchor.Y;
        var length = horizontal ? anchor.Width : anchor.Height;
#if STARLING_BLOOD_ENGINE
        var flags = (horizontal ? 1 : 0) | (high ? 2 : 0) | (reverse ? 4 : 0) | (selfReverse ? 8 : 0);
        Span<double> values = [origin, extent, start, length, fraction];
        if (Starling.Codecs.BloodNative.AnchorQuery(side, flags, values) is { } valid)
        {
            return valid ? values[0] : null;
        }
#endif
        var point = side switch
        {
            "percentage" => reverse ? 1 - fraction : fraction,
            "center" => 0.5,
            "inside" => high ? 1 : 0,
            "outside" => high ? 0 : 1,
            "start" => reverse ? 1 : 0,
            "end" => reverse ? 0 : 1,
            "self-start" => selfReverse ? 1 : 0,
            "self-end" => selfReverse ? 0 : 1,
            "left" when horizontal => 0,
            "right" when horizontal => 1,
            "top" when !horizontal => 0,
            "bottom" when !horizontal => 1,
            _ => double.NaN,
        };
        var distance = start - origin + length * point;
        var result = high ? extent - distance : distance;
        return double.IsFinite(result) ? result : null;
    }
}
