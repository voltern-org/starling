// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Tree;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private Dictionary<Element, (double X, double Y)>? _inlineRelativeShifts;

    private Dictionary<Element, (double X, double Y)>? PushRelativeInlineShifts()
    {
        var previous = _inlineRelativeShifts;
        _inlineRelativeShifts = null;
        return previous;
    }

    private void PopRelativeInlineShifts(Dictionary<Element, (double X, double Y)>? previous)
    {
        _inlineRelativeShifts = previous;
    }

    private void RecordInlineRelativeShift(Box.Box box, double dx, double dy)
    {
        if (box.Kind is not BoxKind.Inline || box.Element is not { } element || (dx == 0 && dy == 0))
        {
            return;
        }

        (_inlineRelativeShifts ??= new Dictionary<Element, (double X, double Y)>(ReferenceEqualityComparer.Instance))[element] = (dx, dy);
    }

    private (double X, double Y) InlineAncestorRelativeShift(Box.Box box)
    {
        if (_inlineRelativeShifts is not { Count: > 0 } || box.Element is not { } origin)
        {
            return default;
        }

        var stop = box.Parent?.Element;
        double x = 0, y = 0;
        for (var node = origin.ParentNode; node is Element element && !ReferenceEquals(element, stop); node = element.ParentNode)
        {
            if (_inlineRelativeShifts.TryGetValue(element, out var shift))
            {
                x += shift.X;
                y += shift.Y;
            }
        }

        return (x, y);
    }

    private (double X, double Y) RelativeOffsetOf(Box.Box box, PositionedProps props)
    {
        var containing = RelativeContainingBlock(box);
        var cbWidth = containing is null
            ? _viewport.Width
            : System.Math.Max(0, containing.Frame.Width - containing.Padding.Horizontal - containing.Border.Horizontal);
        var cbHeight = containing is null ? _viewport.Height : DefiniteContentHeight(containing);

        var leftPx = props.Left.Resolve(cbWidth);
        var rightPx = props.Right.Resolve(cbWidth);
        var topPx = props.Top.Resolve(cbHeight);
        var bottomPx = props.Bottom.Resolve(cbHeight);

        var style = containing?.Style ?? box.Parent?.Style;
        var (reverseX, reverseY) = ReversedAxes(ModeOf(style), style);
        var dx = reverseX ? -rightPx ?? leftPx ?? 0 : leftPx ?? -rightPx ?? 0;
        var dy = reverseY ? -bottomPx ?? topPx ?? 0 : topPx ?? -bottomPx ?? 0;
        return (dx, dy);
    }

    // The containing block of an in-flow box is the nearest ancestor block
    // container's content box; anonymous blocks and non-atomic inline boxes
    // do not establish one.
    private static Box.Box? RelativeContainingBlock(Box.Box box)
    {
        for (var parent = box.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is Box.AnonymousBlockBox || parent.Kind is BoxKind.Text)
            {
                continue;
            }

            if (parent is InlineBox inline && BoxTreeBuilder.IsNonAtomicInline(inline))
            {
                continue;
            }

            return parent;
        }

        return null;
    }

    private static Box.Box? InFlowContainingBlock(Box.Box box) => RelativeContainingBlock(box);

    private static Box.Box? OutOfFlowContainingBlock(Box.Box box)
    {
        var kind = PositionParser.ParseKind(box.Style);
        for (var ancestor = box.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Style is null || ancestor.Kind is BoxKind.Text or BoxKind.AnonymousBlock)
            {
                continue;
            }

            if (kind is PositionKind.Fixed)
            {
                if (ContainsFixedDescendants(ancestor, ancestor.Style))
                {
                    return ancestor;
                }
            }
            else if (PositionParser.ParseKind(ancestor.Style) is not PositionKind.Static)
            {
                return ancestor;
            }
        }

        return null;
    }

    private double? DefiniteContentHeight(Box.Box box)
    {
        if (box.Style is not { } style)
        {
            return null;
        }

        var positioned = BlockLayout.IsOutOfFlow(style);
        var containing = positioned ? OutOfFlowContainingBlock(box) : InFlowContainingBlock(box);
        var basis = positioned
            ? (containing is null ? _viewport.Height : System.Math.Max(0, containing.Frame.Height - containing.Border.Vertical))
            : (containing is null ? _viewport.Height : DefiniteContentHeight(containing));
        var height = style.Get(PropertyId.Height);

        if (height is CssKeyword { Name: "stretch" })
        {
            if (basis is not { } available)
            {
                return null;
            }

            return ClampContentHeight(box, StretchContentHeight(box, available), available);
        }

        if (BlockLayout.ResolveHeight(style, PropertyId.Height, basis, _viewport, allowAuto: true) is { } raw
            && BlockLayout.ContentBoxSize(box, raw, horizontal: false) is { } content)
        {
            return ClampContentHeight(box, content, basis);
        }

        if (height is null or CssKeyword { Name: "auto" or "min-content" or "max-content" or "fit-content" }
            or CssFunctionValue { Name: "fit-content" } or CssPercentage or CssCalc or CssCalcSize)
        {
            if (IntrinsicSizes.TryGetPreferredRatio(style, out var ratio))
            {
                var contentWidth = System.Math.Max(0, box.Frame.Width - box.Padding.Horizontal - box.Border.Horizontal);
                var transferred = IntrinsicSizes.RatioContentHeight(box, contentWidth, ratio);
                return ClampContentHeight(box, transferred, basis);
            }

            if ((height is null or CssKeyword { Name: "auto" } or CssPercentage or CssCalc or CssCalcSize)
                && IsStretchedByParent(box))
            {
                var frameHeight = System.Math.Max(0, box.Frame.Height - box.Padding.Vertical - box.Border.Vertical);
                return ClampContentHeight(box, frameHeight, basis);
            }

            if (positioned && (height is null or CssKeyword { Name: "auto" }))
            {
                return ImplicitPositionedContentHeight(box, containing, style);
            }
        }

        return null;
    }

    private double ClampContentHeight(Box.Box box, double height, double? basis)
        => _block.ClampHeight(box, height, basis);

    private static double StretchContentHeight(Box.Box box, double available)
        => System.Math.Max(0, available - box.Margin.Vertical - box.Padding.Vertical - box.Border.Vertical);

    private double? ImplicitPositionedContentHeight(Box.Box box, Box.Box? containing, ComputedStyle style)
    {
        var props = PositionParser.Parse(style, _viewport);
        var cbWidth = containing is null
            ? _viewport.Width
            : System.Math.Max(0, containing.Frame.Width - containing.Border.Horizontal);
        var cbHeight = containing is null
            ? _viewport.Height
            : System.Math.Max(0, containing.Frame.Height - containing.Border.Vertical);
        var top = props.Top.Resolve(cbHeight);
        var bottom = props.Bottom.Resolve(cbHeight);
        if (top is not { } t || bottom is not { } b)
        {
            return null;
        }

        var marginTop = BlockLayout.ResolveLength(style, PropertyId.MarginTop, cbWidth, _viewport) ?? 0;
        var marginBottom = BlockLayout.ResolveLength(style, PropertyId.MarginBottom, cbWidth, _viewport) ?? 0;
        var content = cbHeight - t - b - marginTop - marginBottom - box.Padding.Vertical - box.Border.Vertical;
        return ClampContentHeight(box, System.Math.Max(0, content), cbHeight);
    }

    private bool IsStretchedByParent(Box.Box box)
    {
        if (box.Parent is not { } parent || parent.Style is not { } parentStyle || box.Style is not { } style
            || box.Kind is BoxKind.AnonymousBlock)
        {
            return false;
        }

        if (!BlockLayout.IsGridContainer(parentStyle) && !BlockLayout.IsFlexContainer(parentStyle))
        {
            return false;
        }

        if (IsAutoMargin(box, PropertyId.MarginTop) || IsAutoMargin(box, PropertyId.MarginBottom))
        {
            return false;
        }

        var alignment = style.Get(PropertyId.AlignSelf);
        if (alignment is null or CssKeyword { Name: "auto" })
        {
            alignment = parentStyle.Get(PropertyId.AlignItems);
        }

        if (alignment is not (null or CssKeyword { Name: "normal" or "stretch" }))
        {
            return false;
        }

        if (BlockLayout.IsFlexContainer(parentStyle)
            && parentStyle.Get(PropertyId.FlexDirection) is CssKeyword { Name: "column" or "column-reverse" })
        {
            return false;
        }

        return DefiniteContentHeight(parent) is not null;
    }
}
