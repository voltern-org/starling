// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal sealed partial class BlockLayout
{
    internal (double Width, double Height) PositionedReplacedSize(ImageBox image, double width, double height)
        => _inline.ResolveBlockReplacedSize(image, width, height);

    internal (double Min, double Max) VerticalIntrinsicInlineSizes(Box.Box box, double availableBlockSize)
    {
        if (box.Kind == BoxKind.AnonymousBlock)
        {
            _inline.Layout(box, 0, measure: true, verticalLines: true, availableBlockSize);
            var minimum = IntrinsicSizes.ContentExtent(box);
            _inline.Layout(box, IntrinsicSizes.ProbeWidth, measure: true, verticalLines: true, availableBlockSize);
            return (minimum, IntrinsicSizes.ContentExtent(box));
        }

        double min = 0, max = 0;
        foreach (var child in box.Children)
        {
            if (IsOutOfFlow(child.Style))
            {
                continue;
            }

            ResolveBoxModel(child, 0);
            (double Min, double Max) sizes;
            if (ClampedHeight(child, null) is { } height)
            {
                sizes = (height, height);
            }
            else if (child is ImageBox image)
            {
                var imageHeight = _inline.ResolveBlockReplacedSize(image, availableBlockSize, null).Height;
                sizes = (imageHeight, imageHeight);
            }
            else if (child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" })
            {
                var specifiedWidth = ResolveLength(child.Style, PropertyId.Width, availableBlockSize, _viewport, allowAuto: true);
                var available = specifiedWidth.HasValue ? availableBlockSize : FitContentWidth(child, availableBlockSize, availableBlockSize);
                var width = ContentWidth(child, availableBlockSize, availableWidth: available);
                var naturalHeight = LayoutItem(child, width, null, subgrid: default, measure: true);
                sizes = (naturalHeight, naturalHeight);
            }
            else
            {
                sizes = VerticalIntrinsicInlineSizes(child, availableBlockSize);
            }

            var edges = child.Margin.Vertical + child.Border.Vertical + child.Padding.Vertical;
            min = Math.Max(min, sizes.Min + edges);
            max = Math.Max(max, sizes.Max + edges);
        }

        return (min, max);
    }

    internal double LayoutVerticalItem(Box.Box box, double inlineSize, double? blockSize, double availableBlockSize, bool measure)
    {
        var mode = (box.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "vertical-lr";
        if (box.Kind == BoxKind.AnonymousBlock)
        {
            var natural = _inline.Layout(box, inlineSize, measure, verticalLines: true, blockSize ?? availableBlockSize);
            var fromBottom = (box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr");
            ProjectVerticalLine(box, blockSize ?? natural, inlineSize, mode is "vertical-rl" or "sideways-rl", fromBottom);
            return natural;
        }

        return LayoutVerticalBlocks(box, blockSize, inlineSize, availableBlockSize, mode, measure);
    }

    private double LayoutVerticalBlocks(Box.Box parent, double? blockSize, double inlineSize, double availableBlockSize, string mode, bool measure)
    {
        var blockReversed = mode is "vertical-rl" or "sideways-rl";
        var inlineReversed = (parent.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr");
        var columns = ColumnLayout.Resolve(parent.Style, inlineSize, _viewport);
        var children = parent.Children;
        if (columns is not { } tracks)
        {
            var naturalWidth = MeasureSet(0, children.Count, inlineSize);
            if (blockReversed)
            {
                var usedWidth = blockSize ?? naturalWidth;
                foreach (var child in children)
                {
                    if (IsOutOfFlow(child.Style))
                    {
                        child.StaticX = usedWidth - child.StaticX;
                    }
                    else
                    {
                        child.Frame = child.Frame with { X = usedWidth - child.Frame.Right };
                    }
                }
            }

            return naturalWidth;
        }

        var wrappers = new HashSet<Box.Box>();
        if (FindFragmentableAncestors(parent, tracks.Width, wrappers))
        {
            children = [];
            CollectColumnContents(parent, wrappers, children);
        }
        else
        {
            wrappers.Clear();
        }

        var blockStart = 0d;
        for (var first = 0; first < children.Count;)
        {
            var spanning = SpansColumns(children[first]);
            var end = first + 1;
            while (end < children.Count && SpansColumns(children[end]) == spanning)
            {
                end++;
            }

            var columnInlineSize = spanning ? inlineSize : tracks.Width;
            var used = MeasureSet(first, end, columnInlineSize);
            var usedBlockSize = blockSize ?? used;
            if (!spanning)
            {
                // Column placement takes logical (inline, block) coordinates.
                for (var i = first; i < end; i++)
                {
                    var frame = children[i].Frame;
                    if (!IsOutOfFlow(children[i].Style))
                    {
                        children[i].Frame = new Rect(frame.Y, frame.X, frame.Height, frame.Width);
                    }
                }

                var remaining = blockSize is { } size ? Math.Max(0, size - blockStart) : (double?)null;
                var followedBySpanner = end < children.Count;
                var result = tracks.Place(parent, used, inlineSize, remaining, inlineReversed, first, end, followedBySpanner,
                    children, block: null, canSliceSubtree: CanSliceVerticalSubtree);
                used = result.Height;
                usedBlockSize = blockSize ?? used;
                var length = followedBySpanner ? used : Math.Max(used, remaining ?? 0);
                var ruleStart = blockReversed ? usedBlockSize - blockStart - length : blockStart;
                tracks.RecordRules(parent, result.Occupied, inlineSize, inlineReversed, ruleStart, length, horizontal: true);
            }

            for (var i = first; i < end; i++)
            {
                var child = children[i];
                if (IsOutOfFlow(child.Style))
                {
                    var start = blockStart + child.StaticX;
                    child.StaticX = blockReversed ? usedBlockSize - start : start;
                    continue;
                }

                var frame = child.Frame;
                if (!spanning)
                {
                    var x = blockReversed ? usedBlockSize - blockStart - frame.Bottom : blockStart + frame.Y;
                    child.Frame = new Rect(x, frame.X, frame.Height, frame.Width);
                    if (child.BlockFragments is { } logical)
                    {
                        PlaceVerticalFragments(child, logical, blockReversed);
                    }
                }
                else if (blockReversed || blockStart != 0)
                {
                    child.Frame = frame with { X = blockReversed ? usedBlockSize - blockStart - frame.Right : blockStart + frame.X };
                }
            }

            blockStart += used;
            first = end;
        }

        if (wrappers.Count > 0)
        {
            RestoreColumnAncestors(parent, wrappers);
        }

        return blockStart;

        double MeasureSet(int first, int end, double inlineSize)
        {
            var widthBasis = blockSize ?? availableBlockSize;
            var collapseWithChildren = columns is null && IsBlockFlowWithoutFormattingContext(parent)
                && parent.Parent?.Style?.Get(PropertyId.WritingMode) is CssKeyword parentMode && parentMode.Name == mode;
            var atStart = true;
            var cursor = 0d;
            var after = default(MarginStrut);
            for (var i = first; i < end; i++)
            {
                var child = children[i];
                child.BlockFragments = null;
                _abort.ThrowIfCancellationRequested();
                if (IsOutOfFlow(child.Style))
                {
                    child.SetStaticPosition(cursor + after.Collapsed, inlineReversed ? inlineSize : 0,
                        fromRight: blockReversed, fromBottom: inlineReversed);
                    continue;
                }

                ResolveBoxModel(child, inlineSize);
                var margin = child.Margin;
                double borderWidth, borderHeight;
                if (child.Kind == BoxKind.AnonymousBlock)
                {
                    borderWidth = _inline.Layout(child, inlineSize, measure, verticalLines: true, widthBasis);
                    ProjectVerticalLine(child, borderWidth, inlineSize, blockReversed, inlineReversed);
                    borderHeight = inlineSize;
                }
                else if (child is ImageBox image)
                {
                    var size = _inline.ResolveBlockReplacedSize(image, widthBasis, inlineSize);
                    borderWidth = size.Width + child.Padding.Horizontal + child.Border.Horizontal;
                    borderHeight = size.Height + child.Padding.Vertical + child.Border.Vertical;
                }
                else
                {
                    var availableHeight = Math.Max(0, inlineSize - margin.Vertical - child.Padding.Vertical - child.Border.Vertical);
                    var contentHeight = ClampedHeight(child, inlineSize) ?? ClampHeight(child, availableHeight, inlineSize);
                    var specified = ResolveLength(child.Style, PropertyId.Width, blockSize, _viewport, allowAuto: true);
                    var childMode = child.Style?.Get(PropertyId.WritingMode) as CssKeyword;
                    double contentWidth;
                    if (childMode is { Name: not "horizontal-tb" } && !IsGridContainer(child.Style) && !IsFlexContainer(child.Style) && !Table.TableLayout.IsTable(child))
                    {
                        var fixedWidth = ContentBoxSize(child, specified, horizontal: true) ?? TransferredWidth(child, contentHeight);
                        var natural = LayoutVerticalBlocks(child, fixedWidth, contentHeight, widthBasis, childMode.Name, measure);
                        contentWidth = ClampWidth(child, fixedWidth ?? natural, widthBasis, widthBasis);
                        if (contentWidth != (fixedWidth ?? natural))
                        {
                            LayoutVerticalBlocks(child, contentWidth, contentHeight, widthBasis, childMode.Name, measure);
                        }

                        borderHeight = contentHeight + child.Border.Vertical + child.Padding.Vertical;
                    }
                    else
                    {
                        var natural = specified.HasValue ? widthBasis : FitContentWidth(child, widthBasis, widthBasis);
                        contentWidth = ContentWidth(child, widthBasis, TransferredWidth(child, contentHeight), availableWidth: natural);
                        borderHeight = LayoutAtWidth(child, contentWidth, contentHeight, inlineSize, measure, reuseHeight: false, floats: null);
                    }

                    borderWidth = contentWidth + child.Padding.Horizontal + child.Border.Horizontal;
                }

                var before = MarginStrut.Of(blockReversed ? child.Margin.Right : child.Margin.Left);
                if (atStart && collapseWithChildren &&
                    (blockReversed ? parent.Border.Right + parent.Padding.Right : parent.Border.Left + parent.Padding.Left) == 0)
                {
                    var own = parent.Margin;
                    var collapsed = before.Append(MarginStrut.Of(blockReversed ? own.Right : own.Left)).Collapsed;
                    parent.Margin = blockReversed ? own with { Right = collapsed } : own with { Left = collapsed };
                }
                else
                {
                    cursor += after.Append(before).Collapsed;
                }

                atStart = false;
                after = MarginStrut.Of(blockReversed ? child.Margin.Left : child.Margin.Right);
                var inlineStart = inlineReversed ? inlineSize - margin.Bottom - borderHeight : margin.Top;
                child.Frame = new Rect(cursor, inlineStart, borderWidth, borderHeight);
                cursor += borderWidth;
                child.LaidConstraint = null;
            }

            return Math.Max(0, cursor + after.Collapsed);
        }
    }

    // Inline content and nested formatting contexts have their own break opportunities.
    // This path projects only continuous block geometry onto the column fragments.
    private static bool CanSliceVerticalSubtree(Box.Box box)
    {
        if (box is not BlockBox || box.Style is not { } style || !ColumnLayout.CanSliceBlock(box, style)
            || IsFlexContainer(style) || IsGridContainer(style) || box.ColumnRuleSets is not null
            || style.Get(PropertyId.ColumnCount) is not CssKeyword { Name: "auto" }
            || style.Get(PropertyId.ColumnWidth) is not CssKeyword { Name: "auto" }
            || style.Get(PropertyId.BreakInside) is not CssKeyword { Name: "auto" }
            || box.Padding != Edges.Zero || box.Border != Edges.Zero)
        {
            return false;
        }

        foreach (var child in box.Children)
        {
            if (child.Style?.Get(PropertyId.BreakBefore) is not CssKeyword { Name: "auto" }
                || child.Style.Get(PropertyId.BreakAfter) is not CssKeyword { Name: "auto" }
                || !CanSliceVerticalSubtree(child))
            {
                return false;
            }
        }

        return true;
    }

    private static void PlaceVerticalFragments(Box.Box box, IReadOnlyList<BlockFragment> logical, bool reversed)
    {
        var axis = reversed ? BlockFragmentAxis.RightToLeft : BlockFragmentAxis.LeftToRight;
        var parts = new BlockFragment[logical.Count];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = logical[i];
            var rect = part.BorderBox;
            var x = reversed ? box.Frame.Width - rect.Bottom : rect.Y;
            parts[i] = part with { BorderBox = new Rect(x, rect.X, rect.Height, rect.Width), Axis = axis };
        }

        box.BlockFragments = parts;
        BlockFragmentation.ProjectChildren(box, parts);
    }

    private static void ProjectVerticalLine(Box.Box box, double blockSize, double inlineSize, bool fromRight, bool fromBottom)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                for (var i = 0; i < text.Fragments.Count; i++)
                {
                    var f = text.Fragments[i];
                    text.Fragments[i] = f with
                    {
                        X = fromRight ? blockSize - f.Y - f.Height : f.Y,
                        Y = f.X,
                        Width = f.Height,
                        Height = f.Width,
                        Sideways = true,
                    };
                }
            }
            else if (IsOutOfFlow(child.Style))
            {
                child.SetStaticPosition(fromRight ? blockSize - child.StaticY : child.StaticY,
                    fromBottom ? inlineSize - child.StaticX : child.StaticX, fromRight, fromBottom);
            }
            else if (child is ImageBox image)
            {
                var f = image.Frame;
                image.Frame = new Rect(fromRight ? blockSize - f.Bottom : f.Y, f.X, f.Height, f.Width);
            }
            else if (child is InlineBox { Frame.Width: 0, Frame.Height: 0 })
            {
                ProjectVerticalLine(child, blockSize, inlineSize, fromRight, fromBottom);
            }
            else
            {
                var frame = child.Frame;
                child.Frame = frame with { X = fromRight ? blockSize - frame.Y - frame.Width : frame.Y, Y = frame.X };
            }
        }
    }
}
