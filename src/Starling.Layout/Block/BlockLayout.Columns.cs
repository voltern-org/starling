// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal sealed partial class BlockLayout
{
    private static bool SpansColumns(Box.Box child)
        => child is not AnonymousBlockBox && child.Style?.Get(PropertyId.ColumnSpan) is CssKeyword { Name: "all" }
            && !IsFloat(child.Style) && !IsOutOfFlow(child.Style);

    private double? ColumnIntrinsicWidth(Box.Box box, bool minimum)
    {
        if (box.Kind == BoxKind.AnonymousBlock || box.Style is not { } style || IsGridContainer(style)
            || style.Get(PropertyId.WritingMode) is not CssKeyword { Name: "horizontal-tb" }
            || ColumnLayout.Resolve(style, 0, _viewport) is not { } columns)
        {
            return null;
        }

        // Measure a single unfragmented column at the intrinsic constraint.
        // A spanner contributes once across the entire multicol container.
        var probe = minimum ? 0 : IntrinsicSizes.ProbeWidth;
        var wrappers = new HashSet<Box.Box>();
        var children = box.Children;
        if (FindFragmentableAncestors(box, probe, wrappers))
        {
            children = [];
            CollectColumnContents(box, wrappers, children);
        }

        LayoutBlockChildren(box, probe, null, measure: true, reuseHeight: false, outer: null, children: children);
        box.ItemLaidConstraint = null;
        box.LaidConstraint = null;
        var spans = children.FindAll(SpansColumns);
        var ordinary = spans.Count == 0 ? children : children.FindAll(child => !SpansColumns(child));
        var single = IntrinsicSizes.ContentExtent(box, ordinary, maxContent: !minimum);
        var preferred = ResolveLength(style, PropertyId.ColumnWidth, null, _viewport, allowAuto: true);
        var count = style.Get(PropertyId.ColumnCount) is CssNumber specified ? Math.Max(1, specified.Value) : 1;
        var gap = columns.Gap * (count - 1);
        var width = minimum && preferred is { } fixedWidth
            ? Math.Min(single, fixedWidth)
            : Math.Max(single, preferred ?? 0) * count + gap;
        return spans.Count == 0 ? width : Math.Max(width, IntrinsicSizes.ContentExtent(box, spans, maxContent: !minimum));
    }

    // CSS Multicol 1 §2: an out-of-flow descendant whose containing block
    // fragments contributes to column balancing without enlarging that box.
    internal double ColumnBlockEnd(Box.Box box)
    {
        var end = box.Frame.Bottom;
        if (box.Children.Count == 0 || box.Style is not { } style)
        {
            return end;
        }

        var containsFixed = Position.PositionLayout.ContainsFixedDescendants(box, style);
        if (style.PositionScheme == PositionScheme.Static && !containsFixed)
        {
            return end;
        }

        var height = box.Frame.Height - box.Border.Vertical;
        var width = box.Frame.Width - box.Border.Horizontal;
        foreach (var child in box.Children)
        {
            var position = child.Style?.PositionScheme;
            if (position != PositionScheme.Absolute && !(containsFixed && position == PositionScheme.Fixed))
            {
                continue;
            }

            var insets = Position.PositionParser.Parse(child.Style);
            var top = insets.Top.Resolve(height);
            double bottom;
            if (top is null && insets.Bottom.Resolve(height) is { } inset)
            {
                bottom = height - inset;
            }
            else
            {
                ResolveBoxModel(child, width);
                if (ClampedHeight(child, height) is not { } childHeight)
                {
                    continue;
                }

                bottom = (top ?? box.Padding.Top + child.StaticY) + child.Margin.Vertical + child.Padding.Vertical + child.Border.Vertical + childHeight;
            }

            end = Math.Max(end, box.Frame.Y + box.Border.Top + bottom);
        }

        return end;
    }

    private double LayoutColumns(Box.Box parent, ColumnLayout columns, double width, double? height, bool measure, bool reuseHeight)
    {
        var wrappers = new HashSet<Box.Box>();
        FindFragmentableAncestors(parent, columns.Width, wrappers);
        var children = parent.Children;
        if (wrappers.Count > 0)
        {
            children = [];
            CollectColumnContents(parent, wrappers, children);
        }

        var rtl = parent.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var first = 0;
        var y = 0d;
        if (parent.Element is { Namespace: Starling.Dom.Element.HtmlNamespace, LocalName: "fieldset" })
        {
            // HTML §15.3.12: the rendered legend is the first box. Only the
            // anonymous fieldset content after it takes the column properties.
            var legend = parent.Children.Find(child => child.Element is { Namespace: Starling.Dom.Element.HtmlNamespace, LocalName: "legend" }
                && !IsFloat(child.Style) && !IsOutOfFlow(child.Style));
            if (legend is not null)
            {
                if (children[0] != legend)
                {
                    if (children == parent.Children)
                    {
                        children = [.. children];
                    }

                    children.Remove(legend);
                    children.Insert(0, legend);
                }

                y = LayoutBlockChildren(parent, width, height, measure, reuseHeight, outer: null, first: 0, end: 1, children);
                first = 1;
            }
        }

        for (var i = first; i < children.Count; i++)
        {
            var child = children[i];
            if (child is AnonymousBlockBox anonymous)
            {
                anonymous.ColumnLineStarts = [];
                anonymous.LaidConstraint = null;
            }
            else if (!SpansColumns(child) && (IsGridContainer(child.Style) || IsFlexContainer(child.Style)) && child.Style is { } rowStyle
                && rowStyle.Get(PropertyId.BreakInside) is CssKeyword { Name: "auto" }
                && rowStyle.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" }
                && !child.Children.Exists(item => IsOutOfFlow(item.Style)))
            {
                child.ColumnRows = new ColumnRows();
                child.LaidConstraint = null;
            }
            else if (SpansColumns(child))
            {
                y += PlaceSet(i, followedBySpanner: true);
                var firstSpanner = i;
                while (i + 1 < children.Count && SpansColumns(children[i + 1]))
                {
                    i++;
                }

                // Adjacent spanners share ordinary block flow, including
                // collapse of the margins between them (CSS Multicol 1 §6).
                var spanHeight = LayoutBlockChildren(parent, width, height, measure, reuseHeight, outer: null, firstSpanner, i + 1, children,
                    trimBlockStart: firstSpanner == 0, trimBlockEnd: i + 1 == children.Count);
                for (var j = firstSpanner; j <= i; j++)
                {
                    var spanner = children[j];
                    spanner.Frame = spanner.Frame.Translate(0, y);
                }

                y += spanHeight;
                first = i + 1;
            }
        }

        var usedHeight = y + PlaceSet(children.Count, followedBySpanner: false);
        if (wrappers.Count > 0)
        {
            RestoreColumnAncestors(parent, wrappers);
        }

        return usedHeight;

        double PlaceSet(int end, bool followedBySpanner)
        {
            if (first == end)
            {
                return 0;
            }

            var naturalHeight = LayoutBlockChildren(parent, columns.Width, height, measure, reuseHeight, outer: null, first, end, children,
                trimBlockStart: first == 0, trimBlockEnd: end == children.Count);
            var remaining = height is { } limit ? Math.Max(0, limit - y) : (double?)null;
            var (used, occupied) = columns.Place(parent, naturalHeight, width, remaining, rtl, first, end, followedBySpanner, children, this, canSliceSubtree: null);
            var length = followedBySpanner ? used : Math.Max(used, remaining ?? 0);
            columns.RecordRules(parent, occupied, width, rtl, y, length, horizontal: false);
            if (y != 0)
            {
                for (var i = first; i < end; i++)
                {
                    var child = children[i];
                    if (IsOutOfFlow(child.Style))
                    {
                        child.StaticY += y;
                    }
                    else
                    {
                        child.Frame = child.Frame.Translate(0, y);
                    }
                }
            }

            return used;
        }
    }
    // An in-flow block can span through ancestors in the same formatting
    // context. A transformed ancestor establishes the containing block for
    // fixed descendants and prevents spanning (CSS Multicol 1 §6.1).
    private bool FindFragmentableAncestors(Box.Box parent, double width, HashSet<Box.Box> wrappers)
    {
        var found = false;
        foreach (var child in parent.Children)
        {
            if (SpansColumns(child))
            {
                found = true;
                continue;
            }

            if (child.Children.Count == 0 || !IsBlockFlowWithoutFormattingContext(child) || child.Style is not { } style
                || Position.PositionLayout.ContainsFixedDescendants(child, style)
                || style.GetColor(PropertyId.BackgroundColor).A != 0 || style.BackgroundLayers.Count != 0
                || style.Get(PropertyId.Width) is not CssKeyword { Name: "auto" }
                || style.Get(PropertyId.Height) is not CssKeyword { Name: "auto" })
            {
                continue;
            }

            if (ResolveBoxEdges(child, width) != (Edges.Zero, Edges.Zero, Edges.Zero))
            {
                continue;
            }

            // A plain block can share the column breaks between its own blocks
            // and lines. A wrapper with explicit break constraints stays intact.
            var containsSpanner = FindFragmentableAncestors(child, width, wrappers);
            if (containsSpanner || style.Get(PropertyId.BreakInside) is CssKeyword { Name: "auto" }
                && style.Get(PropertyId.BreakBefore) is CssKeyword { Name: "auto" }
                && style.Get(PropertyId.BreakAfter) is CssKeyword { Name: "auto" }
                && style.Get(PropertyId.MinWidth) is CssKeyword { Name: "auto" } && style.Get(PropertyId.MaxWidth) is CssKeyword { Name: "none" }
                && style.Get(PropertyId.MinHeight) is CssKeyword { Name: "auto" } && style.Get(PropertyId.MaxHeight) is CssKeyword { Name: "none" }
                && HasInnerBreak(child, wrappers))
            {
                wrappers.Add(child);
            }

            found |= containsSpanner;
        }

        return found;
    }

    private static bool HasInnerBreak(Box.Box block, HashSet<Box.Box> wrappers)
    {
        var sawBlock = false;
        foreach (var child in block.Children)
        {
            if (IsOutOfFlow(child.Style) || IsFloat(child.Style))
            {
                continue;
            }

            if (sawBlock || child is AnonymousBlockBox || wrappers.Contains(child))
            {
                return true;
            }

            sawBlock = true;
        }

        return false;
    }

    private static void CollectColumnContents(Box.Box parent, HashSet<Box.Box> wrappers, List<Box.Box> flow)
    {
        foreach (var child in parent.Children)
        {
            if (wrappers.Contains(child))
            {
                CollectColumnContents(child, wrappers, flow);
            }
            else
            {
                flow.Add(child);
            }
        }
    }

    private static void RestoreColumnAncestors(Box.Box parent, HashSet<Box.Box> wrappers)
    {
        foreach (var wrapper in parent.Children)
        {
            if (!wrappers.Contains(wrapper))
            {
                continue;
            }

            RestoreColumnAncestors(wrapper, wrappers);
            var left = double.PositiveInfinity;
            var top = double.PositiveInfinity;
            var right = double.NegativeInfinity;
            var bottom = double.NegativeInfinity;
            foreach (var child in wrapper.Children)
            {
                if (!IsOutOfFlow(child.Style))
                {
                    left = Math.Min(left, child.Frame.X);
                    top = Math.Min(top, child.Frame.Y);
                    right = Math.Max(right, child.Frame.Right);
                    bottom = Math.Max(bottom, child.Frame.Bottom);
                }
            }

            wrapper.Frame = new Rect(left, top, right - left, bottom - top);
            wrapper.LaidConstraint = null;
            foreach (var child in wrapper.Children)
            {
                if (IsOutOfFlow(child.Style))
                {
                    child.StaticX -= left;
                    child.StaticY -= top;
                }
                else
                {
                    child.Frame = child.Frame.Translate(-left, -top);
                }
            }
        }
    }
}
