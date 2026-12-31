// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private readonly record struct PlacementContext(Rect Bounds, double ParentX, double ParentY,
        ComputedStyle? InitialStyle, ComputedStyle? ContainingStyle);

    private readonly record struct PositionCandidate(ComputedStyle Style, PositionedProps Props, Rect Bounds,
        AnchorPlacement? Placement, AnchorLayoutStyle? Layout, double Score, bool Fits);

    private void PlaceCandidate(Box.Box box, PlacementContext context, PositionedProps props, Rect cb, AnchorPlacement? placement)
    {
        var (x, y) = StaticPosition(box, props, cb, context.ParentX, context.ParentY, context.InitialStyle);
        PlaceAbsoluteOrFixed(box, props, cb, context.ParentX, context.ParentY, x, y, context.ContainingStyle, placement);
    }

    // CSS Anchor Positioning 1 §6.5. Compare the candidate's own margin
    // rectangle with its inset-modified containing block. Descendant
    // overflow and changes to the scrollable extent do not enter the test.
    private (PositionedProps, Rect) TryOptions(Box.Box box, PlacementContext context, ComputedStyle original,
        IReadOnlyList<CssValue> options)
    {
        var parent = AnchorAxes.Of(context.ContainingStyle);
        var self = AnchorAxes.Of(original);
        var order = (original.Get(PropertyId.PositionTryOrder) as CssKeyword)?.Name;
        var sort = order is not (null or "normal");
        var byHeight = order == "most-height" || (parent.Vertical ? order == "most-inline-size" : order == "most-block-size");
        var previous = PositionFallbackObserver.Read(box, original, _style);
        var selected = TryCandidate(box, context, original, default, byHeight);
        var selectedIndex = -1;
        if (!selected.Fits || previous >= 0 || (sort && previous != -1))
        {
            // §6.5 allows bounding repeated subtree layout for very long lists.
            var count = Math.Min(options.Count, 64);
            for (var i = 0; i < count; i++)
            {
                if (options[i] is not CssPositionOption option)
                {
                    continue;
                }

                var style = original;
                var flip = default(PositionFlip);
                if (option.Area is { } area)
                {
                    if (!original.CanApplyPositionFallback(PropertyId.PositionArea))
                    {
                        continue;
                    }
                    style = style.WithOverrides(new Dictionary<PropertyId, CssValue> { [PropertyId.PositionArea] = area });
                }
                else
                {
                    if (option.Name is { } name)
                    {
                        if (_style?.ApplyPositionRule(name, original, box.Element ?? box.Generated?.Origin, box.Parent?.Style) is not { } named)
                        {
                            continue;
                        }
                        style = named;
                    }
                    if (!option.Tactics.IsEmpty)
                    {
                        flip = PositionFlip.Compose(option.Tactics.Span, parent);
                        style = flip.Transform(style, parent, self);
                    }
                }

                var candidate = TryCandidate(box, context, style, flip, byHeight);
                if (i == previous && (candidate.Fits || !selected.Fits)
                    || candidate.Fits && (!selected.Fits || (sort && candidate.Score > selected.Score)))
                {
                    selected = candidate;
                    selectedIndex = i;
                }
                if (selected.Fits && (selectedIndex == previous || (!sort && i >= previous)))
                {
                    break;
                }
            }
            // Only the chosen layout is kept. Ties preserve source order,
            // including the base style at the start of the options list.
            if (!ReferenceEquals(box.Style, selected.Style))
            {
                box.Style = selected.Style;
                PlaceCandidate(box, context, selected.Props, selected.Bounds, selected.Placement);
            }
        }
        box.AnchorLayout = selected.Layout is { } layout ? layout with { Option = selectedIndex }
            : new(selected.Style, selected.Bounds, false, false, Option: selectedIndex);
        return (selected.Props, selected.Bounds);
    }

    private PositionCandidate TryCandidate(Box.Box box, PlacementContext context, ComputedStyle style,
        PositionFlip flip, bool byHeight)
    {
        box.AnchorLayout = null;
        box.Style = style;
        var props = PositionParser.Parse(style, _viewport);
        var bounds = context.Bounds;
        var placement = ResolveAnchors(box, context.ContainingStyle, ref props, ref bounds, flip);
        PlaceCandidate(box, context, props, bounds, placement);
        var (score, fits) = Fit(box, context, props, bounds, byHeight);
        return new(box.Style, props, bounds, placement, box.AnchorLayout, score, fits);
    }

    private static (double Score, bool Fits) Fit(Box.Box box, PlacementContext context, PositionedProps props,
        Rect bounds, bool byHeight)
    {
        var top = props.Top.Resolve(bounds.Height) ?? 0;
        var right = props.Right.Resolve(bounds.Width) ?? 0;
        var bottom = props.Bottom.Resolve(bounds.Height) ?? 0;
        var left = props.Left.Resolve(bounds.Width) ?? 0;
        var x = context.ParentX + box.Frame.X - box.Margin.Left;
        var y = context.ParentY + box.Frame.Y - box.Margin.Top;
        var width = box.Frame.Width + box.Margin.Horizontal;
        var height = box.Frame.Height + box.Margin.Vertical;
#if STARLING_BLOOD_ENGINE
        Span<double> metrics = [bounds.X, bounds.Y, bounds.Width, bounds.Height, top, right, bottom, left, x, y, width, height];
        if (Starling.Codecs.BloodNative.AnchorTry(byHeight ? 1 : 0, metrics) is { } fits)
        {
            return (metrics[0], fits);
        }
#endif
        var availableWidth = bounds.Width - left - right;
        var availableHeight = bounds.Height - top - bottom;
        const double epsilon = 1e-7;
        return (byHeight ? availableHeight : availableWidth, availableWidth >= 0 && availableHeight >= 0
            && x >= bounds.X + left - epsilon && y >= bounds.Y + top - epsilon
            && x + width <= bounds.Right - right + epsilon && y + height <= bounds.Bottom - bottom + epsilon);
    }
}
