// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Compositor;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private int? _anchorVersion;

    private Rect AnchorBounds(Box.Box anchor, Box.Box target)
    {
        var cb = target.ContainingBlockBox;
        if (_anchorVersion is null && _scroll is { } scroll)
        {
            var dependent = cb is null && target.FixedToViewport != AnchorIndex.InViewport(anchor);
            for (var ancestor = anchor.ContainingBlockBox; !dependent && ancestor is not null && ancestor != cb;
                ancestor = ancestor.ContainingBlockBox)
            {
                dependent = BoxCoordinates.ScrollsOverflow(ancestor.Style);
            }
            if (dependent)
            {
                _anchorVersion = scroll.OffsetVersion;
            }
        }
        return Anchors(target).Measure(anchor, target, _scroll);
    }

    // CSS Anchor Positioning §6.6. The conditioned box still participates
    // in layout and exposes its own visibility value to CSSOM.
    private void ResolveAnchorVisibility(Box.Box box, PlacementContext context, PositionedProps props, Rect bounds)
    {
        if (box.Style?.Get(PropertyId.PositionVisibility) is not { } visibility)
        {
            return;
        }
        if (visibility is CssKeyword single)
        {
            box.HiddenByAnchor = Hidden(single.Name);
        }
        else if (visibility is CssValueList list)
        {
            foreach (var value in list.Values)
            {
                if (value is CssKeyword keyword && Hidden(keyword.Name))
                {
                    box.HiddenByAnchor = true;
                    break;
                }
            }
        }

        bool Hidden(string condition) => condition switch
        {
            "anchor-valid" => box.AnchorLayout is { Anchor: null, ReferencesDefault: true },
            "anchor-visible" => box.AnchorLayout?.Anchor is { } anchor && AnchorHidden(anchor, box),
            "no-overflow" => !Fit(box, context, props, bounds, byHeight: false).Fits,
            _ => false,
        };
    }

    private bool AnchorHidden(Box.Box anchor, Box.Box target)
    {
        if (anchor.HiddenByAnchor || anchor.Style?.Get(PropertyId.Visibility) is CssKeyword { Name: "hidden" or "collapse" })
        {
            return true;
        }

        Rect? ink = null;
        var nonzero = false;
        var cb = target.ContainingBlockBox;
        for (var node = anchor.ContainingBlockBox; node is not null && node != cb; node = node.ContainingBlockBox)
        {
            if (node.HiddenByAnchor)
            {
                return true;
            }
            if (node.Style is not { } style || !BoxCoordinates.ClipsContents(node, style))
            {
                continue;
            }
            if (ink is null)
            {
                ink = AnchorBounds(anchor, target);
                nonzero = ink.Value.Width > 0 && ink.Value.Height > 0;
            }
            var clip = AnchorIndex.Bounds(node, cb, _scroll, target.FixedToViewport);
            var clipped = ink.Value;
            var both = node.HasPaintContainment(style);
            if (both || style.Get(PropertyId.OverflowX) is not CssKeyword { Name: "visible" })
            {
                var left = Math.Max(clipped.X, clip.X + node.Border.Left);
                var right = Math.Min(clipped.Right, clip.Right - node.Border.Right);
                clipped = clipped with { X = left, Width = right - left };
            }
            if (both || style.Get(PropertyId.OverflowY) is not CssKeyword { Name: "visible" })
            {
                var top = Math.Max(clipped.Y, clip.Y + node.Border.Top);
                var bottom = Math.Min(clipped.Bottom, clip.Bottom - node.Border.Bottom);
                clipped = clipped with { Y = top, Height = bottom - top };
            }
            if (clipped.Width < 0 || clipped.Height < 0 || (nonzero && (clipped.Width == 0 || clipped.Height == 0)))
            {
                return true;
            }
            ink = clipped;
        }
        return false;
    }
}
