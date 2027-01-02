// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal sealed partial class BlockLayout
{
    internal (double Width, double Height) PositionedReplacedSize(ImageBox image, double width, double height)
        => _inline.ResolveBlockReplacedSize(image, width, height, width);

    private double? OrthogonalInlineSize(Box.Box box, double blockSize, double? available)
    {
        if (box.Style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" }
            || box.Parent?.Style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: "horizontal-tb" }
            || IsFlexContainer(box.Style) || IsGridContainer(box.Style) || Table.TableLayout.IsTable(box)
            || IntrinsicSizes.ContainedHeight(box) is not null)
        {
            return null;
        }

        // CSS Writing Modes 4 §7.3.1. An indefinite block size can
        // still have a definite maximum or a finite scrollport.
        var definite = available is not null;
        var constraint = available ?? MaxInlineSpace(box.Parent);
        if (!definite)
        {
            for (var ancestor = box.Parent.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if ((Scroll.ScrollOverflowMeasurer.Classify(ancestor) & Scroll.ScrollBoxFlags.ScrollContainer) != 0)
                {
                    constraint = Math.Min(constraint, ClampedHeight(ancestor, null) ?? MaxInlineSpace(ancestor));
                    break;
                }
            }
        }
        var cap = available ?? _viewport.Height;
        var fallback = Math.Min(constraint, cap);
        if (box.Style.Get(PropertyId.Height) is not CssKeyword { Name: "auto" })
        {
            // An indefinite containing block substitutes the fallback size
            // for a percentage inline size (§7.3.1, §7.3.2).
            var resolved = ResolveHeight(box.Style, PropertyId.Height, fallback, _viewport, allowAuto: true);
            return resolved is { } value ? ClampHeight(box, value, fallback) : null;
        }
        var width = ResolveLength(box.Style, PropertyId.Width, IntrinsicSizes.PercentageBasis(blockSize), _viewport, allowAuto: true);
        var resolvedWidth = ContentBoxSize(box, width, horizontal: true) ?? blockSize;
        // An orthogonal box with a preferred aspect ratio derives an
        // automatic inline size from its definite block size.
        if (box.Style?.Get(PropertyId.Height) is null or CssKeyword { Name: "auto" or "min-content" or "max-content" or "fit-content" }
            && ContentBoxSize(box, width, horizontal: true) is { } aspectWidth
            && IntrinsicSizes.TryGetPreferredRatio(box.Style, out var preferredRatio))
        {
            var ratioInline = IntrinsicSizes.RatioContentHeight(box, aspectWidth, preferredRatio);
            if (box.Style?.Get(PropertyId.MinHeight) is CssKeyword { Name: "auto" }
                && box.Style.Get(PropertyId.OverflowY) is not CssKeyword { Name: "hidden" or "scroll" or "auto" })
            {
                ratioInline = Math.Max(ratioInline, VerticalIntrinsicInlineSizes(box, resolvedWidth, aspectWidth).Min);
            }
            return ClampHeight(box, ratioInline, available ?? fallback);
        }
        var (min, max) = VerticalIntrinsicInlineSizes(box, resolvedWidth);
        var edges = box.Margin.Vertical + box.Border.Vertical + box.Padding.Vertical;
#if STARLING_BLOOD_ENGINE
        Span<double> values = [min, max, constraint, cap, edges];
        if (Starling.Codecs.BloodNative.TryWritingMetrics(values, 0))
        {
            return ClampHeight(box, values[0], available ?? fallback);
        }
#endif
        var fit = Math.Min(max, Math.Max(min, fallback - edges));
        return ClampHeight(box, fit, available ?? fallback);

        double MaxInlineSpace(Box.Box ancestor)
        {
            if (ancestor.Style?.Get(PropertyId.MaxHeight) is CssKeyword { Name: "none" })
            {
                return _viewport.Height;
            }
            var maximum = ResolveHeight(ancestor.Style, PropertyId.MaxHeight, null, _viewport, allowAuto: true);
            return ContentBoxSize(ancestor, maximum, horizontal: false) is { } maxHeight
                ? ClampHeight(ancestor, maxHeight, null) : _viewport.Height;
        }
    }

    // CSS Writing Modes 3 §7.3.1 fallback size in the horizontal axis.
    private double OrthogonalFallbackWidth(Box.Box containingBlock)
    {
        var result = MaxBlockWidth(containingBlock);
        for (var ancestor = containingBlock.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if ((Scroll.ScrollOverflowMeasurer.Classify(ancestor) & Scroll.ScrollBoxFlags.ScrollContainer) != 0)
            {
                result = Math.Min(result, ClampedWidth(ancestor) ?? MaxBlockWidth(ancestor));
                break;
            }
        }
        return Math.Min(result, _viewport.Width);

        double MaxBlockWidth(Box.Box ancestor)
        {
            if (ancestor.Style?.Get(PropertyId.MaxWidth) is CssKeyword { Name: "none" })
            {
                return _viewport.Width;
            }
            var maximum = ResolveMaxLength(ancestor.Style, PropertyId.MaxWidth, null, _viewport);
            return ContentBoxSize(ancestor, maximum, horizontal: true) is { } maxWidth
                ? ClampedBlockWidth(ancestor, maxWidth) ?? maxWidth : _viewport.Width;
        }

        double? ClampedWidth(Box.Box ancestor)
            => ClampedBlockWidth(ancestor,
                ResolveLength(ancestor.Style, PropertyId.Width, null, _viewport, allowAuto: true));
    }

    private double? ClampedBlockWidth(Box.Box box, double? width)
    {
        if (ContentBoxSize(box, width, horizontal: true) is not { } used)
        {
            return null;
        }
        if (box.Style is not { } style)
        {
            return used;
        }
        if (style.Get(PropertyId.MaxWidth) is not CssKeyword { Name: "none" }
            && ContentBoxSize(box, ResolveMaxLength(style, PropertyId.MaxWidth, null, _viewport), horizontal: true) is { } max
            && used > max)
        {
            used = max;
        }
        if (ContentBoxSize(box, ResolveLength(style, PropertyId.MinWidth, null, _viewport), horizontal: true) is { } min
            && used < min)
        {
            used = min;
        }
        return used;
    }

    internal (double Min, double Max) VerticalIntrinsicInlineSizes(Box.Box box, double availableBlockSize, double? definiteWidth = null)
    {
        if (IntrinsicSizes.ContainedHeight(box) is { } contained)
        {
            return (contained, contained);
        }

        if (Inline.InlineLayout.IsRangeInput(box.Element))
        {
            return (RangeControlLayout.InlineSize, RangeControlLayout.InlineSize);
        }

        if (box.ScrollsInput)
        {
            var advance = _inline.InputContentWidth(box);
            return (advance, advance);
        }

        if (box.Kind == BoxKind.AnonymousBlock)
        {
            var mode = (box.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "vertical-lr";
            var axes = VerticalFloatAxes(mode);
            _inline.Layout(box, 0, measure: true, verticalLines: true, availableBlockSize, new FloatSpace(new FloatContext(0), 0, 0, axes));
            var minimum = IntrinsicSizes.ContentExtent(box, null, false, this);
            _inline.Layout(box, IntrinsicSizes.ProbeWidth, measure: true, verticalLines: true, availableBlockSize, new FloatSpace(new FloatContext(IntrinsicSizes.ProbeWidth), 0, 0, axes));
            return (minimum, IntrinsicSizes.ContentExtent(box, null, true, this));
        }

        double min = 0, max = 0;
        var floats = new MaxContentFloatRun();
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
                var imageHeight = _inline.ResolveBlockReplacedSize(image, availableBlockSize, null, availableBlockSize).Height;
                sizes = (imageHeight, imageHeight);
            }
            else if (child.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" })
            {
                var naturalHeight = OrthogonalContentHeight(child, availableBlockSize);
                sizes = (naturalHeight, naturalHeight);
            }
            else
            {
                sizes = VerticalIntrinsicInlineSizes(child, availableBlockSize);
            }

            var floor = IntrinsicInlineFloor(child, definiteWidth, vertical: true);
            sizes = (Math.Max(floor, sizes.Min), Math.Max(floor, sizes.Max));
            var edges = child.Margin.Vertical + child.Border.Vertical + child.Padding.Vertical;
            min = Math.Max(min, sizes.Min + edges);
            max = Math.Max(max, floats.Add(child.Style, sizes.Max + edges));
        }

        return (min, Math.Max(min, max));
    }

    internal double LayoutVerticalItem(Box.Box box, double inlineSize, double? blockSize, double availableBlockSize, bool measure)
    {
        if (Inline.InlineLayout.IsRangeInput(box.Element))
        {
            return RangeControlLayout.BlockSize;
        }

        if (box.ScrollsInput)
        {
            _inline.LayoutBlockTextControl(box, blockSize ?? availableBlockSize);
            return box.TextControlWidth ?? 0;
        }

        var mode = (box.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "vertical-lr";
        if (box.Kind == BoxKind.AnonymousBlock)
        {
            var floats = new FloatSpace(new FloatContext(inlineSize), 0, 0, VerticalFloatAxes(mode));
            var natural = _inline.Layout(box, inlineSize, measure, verticalLines: true, blockSize ?? availableBlockSize, floats);
            var fromBottom = (box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ floats.Axes.InlineReversed;
            var extent = Math.Max(natural, floats.Context.MaxFloatBottom());
            ProjectVerticalLine(box, blockSize ?? extent, inlineSize, floats.Axes, fromBottom);
            return extent;
        }

        return LayoutVerticalBlocks(box, blockSize, inlineSize, availableBlockSize, mode, measure);
    }

    private static FloatShapeAxes VerticalFloatAxes(string mode)
        => new(Vertical: true, BlockReversed: mode is "vertical-rl" or "sideways-rl", InlineReversed: mode == "sideways-lr");

    private double LayoutVerticalBlocks(Box.Box parent, double? blockSize, double inlineSize, double availableBlockSize, string mode, bool measure, FloatSpace? outer = null)
    {
        var axes = VerticalFloatAxes(mode);
        var blockReversed = axes.BlockReversed;
        var inlineReversed = (parent.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr");
        var columns = ColumnLayout.Resolve(parent.Style, inlineSize, _viewport);
        var children = parent.Children;
        if (columns is not { } tracks)
        {
            using var group = measure ? null : _inline.OpenTextGroup(parent);
            var naturalWidth = MeasureSet(0, children.Count, inlineSize);
            var usedWidth = blockSize ?? naturalWidth;
            var shift = !measure && parent.Style?.Get(PropertyId.AlignContent) is { } alignment and not CssKeyword { Name: "normal" }
                ? BlockAlignment.Offset(alignment, usedWidth, naturalWidth) : 0;
            if (blockReversed || shift != 0)
            {
                foreach (var child in children)
                {
                    if (IsOutOfFlow(child.Style))
                    {
                        child.StaticX = blockReversed ? usedWidth - child.StaticX - shift : child.StaticX + shift;
                    }
                    else
                    {
                        child.Frame = child.Frame with { X = blockReversed ? usedWidth - child.Frame.Right - shift : child.Frame.X + shift };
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

        foreach (var child in children)
        {
            if (child is AnonymousBlockBox anonymous)
            {
                anonymous.ColumnLineStarts = [];
                anonymous.LaidConstraint = null;
            }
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
                    children, block: null, canSliceSubtree: CanSliceVerticalSubtree, vertical: true, blockReversed);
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
            var floats = outer ?? new FloatSpace(new FloatContext(inlineSize), 0, 0, axes);
            var collapseWithChildren = columns is null && IsBlockFlowWithoutFormattingContext(parent)
                && parent.Parent?.Style?.Get(PropertyId.WritingMode) is CssKeyword parentMode && parentMode.Name == mode;
            var atStart = true;
            var cursor = 0d;
            var after = default(MarginStrut);
            var (trimsStart, trimsEnd) = MarginTrimOf(parent.Style);
            var trimmingStart = trimsStart && first == 0;
            var trimEnd = trimsEnd && end == children.Count;
            var trailing = trimEnd ? new List<Box.Box>() : null;
            var baseCursor = 0d;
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
                if (IsFloat(child.Style))
                {
                    LayoutVerticalFloatBox(child, inlineSize, widthBasis, measure);
                    PlaceFloat(child, floats, inlineSize, cursor + after.Collapsed);
                    var logical = child.Frame;
                    child.Frame = logical with
                    {
                        X = logical.Y,
                        Y = axes.InlineReversed ? inlineSize - logical.X - logical.Height : logical.X,
                    };
                    continue;
                }

                var margin = child.Margin;
                var clearSide = GetClearSide(child.Style);
                var collapseAtStart = atStart && collapseWithChildren && clearSide is null
                    && (blockReversed ? parent.Border.Right + parent.Padding.Right : parent.Border.Left + parent.Padding.Left) == 0;
                var before = trimmingStart ? default : MarginStrut.Of(blockReversed ? margin.Right : margin.Left);
                var start = collapseAtStart ? cursor : cursor + after.Append(before).Collapsed;
                if (clearSide is { } clear)
                {
                    start = Math.Max(start, floats.Context.ClearY(clear) - floats.Y);
                }

                var justification = BlockJustification.For(child);
                double borderWidth, borderHeight;
                if (child.Kind == BoxKind.AnonymousBlock)
                {
                    borderWidth = _inline.Layout(child, inlineSize, measure, verticalLines: true, widthBasis, floats with { Y = floats.Y + start });
                    if (measure || !_inline.DeferVerticalProjection(child, borderWidth, inlineSize, axes, inlineReversed))
                    {
                        ProjectVerticalLine(child, borderWidth, inlineSize, axes, inlineReversed);
                    }
                    borderHeight = inlineSize;
                }
                else if (child is ImageBox image)
                {
                    var size = _inline.ResolveBlockReplacedSize(image, widthBasis, inlineSize, widthBasis);
                    borderWidth = size.Width + child.Padding.Horizontal + child.Border.Horizontal;
                    borderHeight = size.Height + child.Padding.Vertical + child.Border.Vertical;
                    margin = VerticalInlineMargins(child, inlineSize - margin.Vertical - borderHeight);
                }
                else
                {
                    var childMode = child.Style?.Get(PropertyId.WritingMode) as CssKeyword;
                    var horizontal = childMode is null or { Name: "horizontal-tb" };
                    // An auto-width orthogonal block's used block size is indefinite
                    // for its children's percentages; a flex or grid item's is
                    // assigned by its container.
                    var definiteItem = parent.Parent?.Style is { } containerStyle
                        && (IsFlexContainer(containerStyle) || IsGridContainer(containerStyle));
                    var definiteBlockSize = !definiteItem && parent.Style?.Get(PropertyId.Width) is CssKeyword { Name: "auto" }
                        ? null : blockSize;
                    var childWidthBasis = horizontal && definiteBlockSize is null ? OrthogonalFallbackWidth(parent) : widthBasis;
                    var specified = ResolveLength(child.Style, PropertyId.Width, horizontal ? childWidthBasis : definiteBlockSize, _viewport, allowAuto: true);
                    var specifiedContentWidth = ContentBoxSize(child, specified, horizontal: true);
                    var availableHeight = Math.Max(0, inlineSize - margin.Vertical - child.Padding.Vertical - child.Border.Vertical);
                    double? contentHeight = horizontal ? null
                        : ClampedHeight(child, inlineSize)
                            ?? ClampHeight(child, VerticalInlineSize(child, availableHeight, inlineSize,
                                specifiedContentWidth ?? IntrinsicSizes.ProbeWidth, justification.FitAuto), inlineSize);
                    if (!horizontal)
                    {
                        margin = VerticalInlineMargins(child, availableHeight - contentHeight!.Value);
                    }

                    var stretchWidth = StretchInlineWidth(child, blockSize, blockSize, _viewport);
                    if (blockSize is { } definite && IsStretchKeyword(child.Style?.Get(PropertyId.Width))
                        && IsBlockFlowWithoutFormattingContext(parent))
                    {
                        var left = parent.Padding.Left + parent.Border.Left == 0 ? 0 : margin.Left;
                        var right = parent.Padding.Right + parent.Border.Right == 0 ? 0 : margin.Right;
                        stretchWidth = StretchContentFromMarginBox(child, definite, left + right, horizontal: true);
                    }
                    double contentWidth;
                    if (childMode is { Name: not "horizontal-tb" } && !IsGridContainer(child.Style) && !IsFlexContainer(child.Style) && !Table.TableLayout.IsTable(child))
                    {
                        var height = contentHeight!.Value;
                        var cyclic = definiteBlockSize is null && child.Style?.Get(PropertyId.Width) is CssPercentage;
                        var fixedWidth = specifiedContentWidth
                            ?? stretchWidth
                            ?? TransferredWidth(child, height, cyclic)
                            ?? IntrinsicSizes.ContainedWidth(child);
                        FloatSpace? shared = null;
                        if (childMode.Name == mode && IsBlockFlowWithoutFormattingContext(child))
                        {
                            var inlineExtent = height + child.Border.Vertical + child.Padding.Vertical;
                            var childContentInlineStart = VerticalInlineOffset(child, justification, margin, inlineSize, inlineExtent, inlineReversed)
                                + child.Border.Top + child.Padding.Top;
                            var blockStart = blockReversed
                                ? child.Border.Right + child.Padding.Right
                                : child.Border.Left + child.Padding.Left;
                            var logicalInlineOffset = axes.InlineReversed ? inlineSize - childContentInlineStart - height : childContentInlineStart;
                            shared = floats with { X = floats.X + logicalInlineOffset, Y = floats.Y + start + blockStart };
                        }

                        var floatCount = floats.Context.Count;
                        var natural = LayoutVerticalBlocks(child, fixedWidth, height, widthBasis, childMode.Name, measure, shared);
                        contentWidth = ClampWidth(child, fixedWidth ?? natural, widthBasis, widthBasis, naturalBlockSize: natural);
                        if (contentWidth != (fixedWidth ?? natural))
                        {
                            floats.Context.Rollback(floatCount);
                            LayoutVerticalBlocks(child, contentWidth, height, widthBasis, childMode.Name, measure, shared);
                        }

                        borderHeight = height + child.Border.Vertical + child.Padding.Vertical;
                    }
                    else
                    {
                        // An orthogonal child's physical height is its own block
                        // size, which is content-based when auto. justify-self:
                        // stretch still fills this container's inline size.
                        var explicitHeight = horizontal
                            ? ClampedHeight(child, inlineSize)
                                ?? (justification.Position == "stretch" ? availableHeight : null)
                            : contentHeight;
                        var stretch = Math.Max(0, childWidthBasis - margin.Horizontal - child.Padding.Horizontal - child.Border.Horizontal);
                        var natural = stretchWidth ?? (specified.HasValue ? stretch : FitContentWidth(child, stretch, childWidthBasis));
                        contentWidth = ContentWidth(child, childWidthBasis, TransferredWidth(child, explicitHeight), availableWidth: natural);
                        borderHeight = LayoutAtWidth(child, contentWidth, explicitHeight, inlineSize, measure, reuseHeight: false, floats: null);
                        if (horizontal)
                        {
                            margin = VerticalInlineMargins(child, inlineSize - margin.Vertical - borderHeight);
                        }
                    }

                    borderWidth = contentWidth + child.Padding.Horizontal + child.Border.Horizontal;
                }

                if (child is ImageBox)
                {
                    margin = VerticalInlineMargins(child, inlineSize - margin.Vertical - borderHeight);
                }
                before = trimmingStart ? default : MarginStrut.Of(blockReversed ? child.Margin.Right : child.Margin.Left);
                var collapsing = IsVerticalSelfCollapsing(child, borderWidth);
                if (collapseAtStart)
                {
                    var own = parent.Margin;
                    var collapsed = before.Append(MarginStrut.Of(blockReversed ? own.Right : own.Left)).Collapsed;
                    parent.Margin = blockReversed ? own with { Right = collapsed } : own with { Left = collapsed };
                }
                else
                {
                    cursor = Math.Max(start, cursor + after.Append(before).Collapsed);
                }

                atStart = false;
                after = collapsing && trimmingStart
                    ? default
                    : MarginStrut.Of(blockReversed ? child.Margin.Left : child.Margin.Right);
                var inlineStart = VerticalInlineOffset(child, justification, margin, inlineSize, borderHeight, inlineReversed);
                child.Frame = new Rect(cursor, inlineStart, borderWidth, borderHeight);
                cursor += borderWidth;
                if (collapsing)
                {
                    if (trimEnd)
                    {
                        trailing!.Add(child);
                    }
                }
                else
                {
                    trimmingStart = false;
                    if (trimEnd)
                    {
                        trailing!.Clear();
                        baseCursor = cursor;
                    }
                }

                child.LaidConstraint = null;
            }

            if (trimEnd)
            {
                cursor = baseCursor;
                after = default;
                if (trailing is not null)
                {
                    foreach (var child in trailing)
                    {
                        child.Frame = child.Frame with { X = baseCursor };
                    }
                }
            }

            var extent = Math.Max(0, cursor + after.Collapsed);
            if (collapseWithChildren && blockSize is null && after.Collapsed > 0
                && (blockReversed ? parent.Border.Left + parent.Padding.Left : parent.Border.Right + parent.Padding.Right) == 0)
            {
                // CSS 2.2 §8.3.1: the last child's block-end margin collapses
                // with an auto-height parent's own block-end margin instead of
                // extending the parent's content size.
                var own = parent.Margin;
                var collapsed = after.Append(MarginStrut.Of(blockReversed ? own.Left : own.Right)).Collapsed;
                parent.Margin = blockReversed ? own with { Left = collapsed } : own with { Right = collapsed };
                extent = Math.Max(0, cursor);
            }
            return outer is null ? Math.Max(extent, floats.Context.MaxFloatBottom()) : extent;
        }
    }

    private static double VerticalInlineOffset(Box.Box child, BlockJustification justification, Edges margin,
        double available, double borderHeight, bool reversed)
        => justification.Active
            ? margin.Top + justification.Offset(child, available, margin.Vertical + borderHeight, vertical: true)
            : reversed ? available - margin.Bottom - borderHeight : margin.Top;

    private double OrthogonalContentHeight(Box.Box child, double availableBlockSize)
    {
        var specifiedWidth = ResolveLength(child.Style, PropertyId.Width, availableBlockSize, _viewport, allowAuto: true);
        var stretch = Math.Max(0, availableBlockSize - child.Margin.Horizontal - child.Padding.Horizontal - child.Border.Horizontal);
        var available = specifiedWidth.HasValue ? stretch : FitContentWidth(child, stretch, availableBlockSize);
        var width = ContentWidth(child, availableBlockSize, availableWidth: available);
        return LayoutItem(child, width, null, subgrid: default, measure: true);
    }

    private double VerticalInlineSize(Box.Box child, double available, double inlineSize, double widthBasis, bool fitAuto)
    {
        if (child.Style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: not "horizontal-tb" })
        {
            return fitAuto && child.Style?.Get(PropertyId.Height) is CssKeyword { Name: "auto" }
                ? OrthogonalContentHeight(child, widthBasis) : available;
        }
        var height = child.Style.Get(PropertyId.Height);
        var kind = height switch
        {
            CssKeyword { Name: "auto" } when fitAuto => 3,
            CssKeyword { Name: "min-content" } => 1,
            CssKeyword { Name: "max-content" } => 2,
            CssKeyword { Name: "fit-content" } => 3,
            CssFunctionValue { Name: "fit-content", Arguments.Count: 1 } => 3,
            _ => 0,
        };
        if (kind == 0)
        {
            return available;
        }
        if (height is CssFunctionValue function)
        {
            available = function.Arguments[0] switch
            {
                CssLength length => ToPx(length, _viewport),
                CssPercentage percent => inlineSize * percent.Value / 100d,
                _ => available,
            };
        }
        var (min, max) = VerticalIntrinsicInlineSizes(child, widthBasis);
#if STARLING_BLOOD_ENGINE
        Span<double> values = [kind, min, max, available];
        if (Starling.Codecs.BloodNative.TryWritingMetrics(values, 3))
        {
            return values[0];
        }
#endif
        return kind switch
        {
            1 => min,
            2 => max,
            _ => Math.Min(max, Math.Max(min, available)),
        };
    }

    private static Edges VerticalInlineMargins(Box.Box child, double free)
    {
        var margin = child.Margin;
        if (free <= 0)
        {
            return margin;
        }
        var top = IsAutoMargin(child.Style, PropertyId.MarginTop);
        var bottom = IsAutoMargin(child.Style, PropertyId.MarginBottom);
        if (!top && !bottom)
        {
            return margin;
        }
#if STARLING_BLOOD_ENGINE
        Span<double> values = [(top ? 1 : 0) + (bottom ? 2 : 0), free];
        if (Starling.Codecs.BloodNative.TryWritingMetrics(values, 4))
        {
            return child.Margin = margin with { Top = top ? values[0] : margin.Top, Bottom = bottom ? values[1] : margin.Bottom };
        }
#endif
        var share = top && bottom ? free / 2 : free;
        return child.Margin = margin with { Top = top ? share : margin.Top, Bottom = bottom ? share : margin.Bottom };
    }

    internal void LayoutVerticalFloatBox(Box.Box child, double inlineSize, double blockSize, bool measure,
        bool inlineContents = false, bool orthogonal = false, double? percentageHeight = null)
    {
        if (child is ImageBox || child.Style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: not "horizontal-tb" } mode
            || IsGridContainer(child.Style) || IsFlexContainer(child.Style) || Table.TableLayout.IsTable(child))
        {
            LayoutFloatBox(child, blockSize, inlineSize);
            return;
        }

        ResolveBoxModel(child, orthogonal ? blockSize : inlineSize);
        var heightBasis = orthogonal ? percentageHeight : inlineSize;
        var height = ClampedHeight(child, heightBasis) ?? IntrinsicSizes.ContainedHeight(child);
        if (height is null)
        {
            var available = Math.Max(0, inlineSize - child.Margin.Vertical - child.Border.Vertical - child.Padding.Vertical);
            var (min, max) = inlineContents ? InlineIntrinsicSizes() : VerticalIntrinsicInlineSizes(child, blockSize);
            var fit = Math.Max(min, Math.Min(available, max));
#if STARLING_BLOOD_ENGINE
            Span<double> values = [3, min, max, available];
            if (Starling.Codecs.BloodNative.TryWritingMetrics(values, 3))
            {
                fit = values[0];
            }
#endif
            height = ClampHeight(child, fit, heightBasis);
        }

        var specified = ResolveLength(child.Style, PropertyId.Width, blockSize, _viewport, allowAuto: true);
        var width = ContentBoxSize(child, specified, horizontal: true) ?? TransferredWidth(child, height.Value)
            ?? IntrinsicSizes.ContainedWidth(child);
        var natural = LayoutContentsAtWidth(width);
        var usedWidth = ClampWidth(child, width ?? natural, blockSize, blockSize, naturalBlockSize: natural);
        if (usedWidth != (width ?? natural))
        {
            LayoutContentsAtWidth(usedWidth);
        }

        child.Frame = new Rect(0, 0, usedWidth + child.Padding.Horizontal + child.Border.Horizontal,
            height.Value + child.Padding.Vertical + child.Border.Vertical);
        NoteRelaid(child);

        (double Min, double Max) InlineIntrinsicSizes()
        {
            var axes = VerticalFloatAxes(mode.Name);
            _inline.Layout(child, 0, measure: true, verticalLines: true, blockSize, new FloatSpace(new FloatContext(0), 0, 0, axes));
            var minimum = IntrinsicSizes.ContentExtent(child, null, false, this);
            _inline.Layout(child, IntrinsicSizes.ProbeWidth, measure: true, verticalLines: true, blockSize, new FloatSpace(new FloatContext(IntrinsicSizes.ProbeWidth), 0, 0, axes));
            return (minimum, IntrinsicSizes.ContentExtent(child, null, true, this));
        }

        double LayoutContentsAtWidth(double? contentWidth)
        {
            if (!inlineContents)
            {
                return LayoutVerticalBlocks(child, contentWidth, height.Value, blockSize, mode.Name, measure);
            }

            var axes = VerticalFloatAxes(mode.Name);
            var floats = new FloatSpace(new FloatContext(height.Value), 0, 0, axes);
            var natural = _inline.Layout(child, height.Value, measure, verticalLines: true, contentWidth ?? blockSize, floats);
            var fromBottom = (child.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ axes.InlineReversed;
            var extent = Math.Max(natural, floats.Context.MaxFloatBottom());
            ProjectVerticalLine(child, contentWidth ?? extent, height.Value, axes, fromBottom);
            return extent;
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
                || child.Style.Get(PropertyId.BreakAfter) is not CssKeyword { Name: "auto" })
            {
                return false;
            }

            if (child is AnonymousBlockBox)
            {
                continue;
            }

            if (!CanSliceVerticalSubtree(child))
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

    internal static void ProjectVerticalLine(Box.Box box, double blockSize, double inlineSize, FloatShapeAxes axes, bool fromBottom)
        => ProjectVerticalLine(box, blockSize, inlineSize, axes, fromBottom,
            VerticalTextIndent(box, inlineSize, fromBottom));

    private static void ProjectVerticalLine(Box.Box box, double blockSize, double inlineSize, FloatShapeAxes axes,
        bool fromBottom, double indent)
    {
        var fromRight = axes.BlockReversed;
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
                        Y = ProjectInline(f.X, f.Width) - (f.Y == 0 ? indent : 0),
                        Width = f.Height,
                        Height = f.Width,
                        Sideways = true,
                        Counterclockwise = axes.InlineReversed,
                    };
                }
            }
            else if (IsOutOfFlow(child.Style))
            {
                child.SetStaticPosition(fromRight ? blockSize - child.StaticY : child.StaticY,
                    fromBottom ? inlineSize - child.StaticX : child.StaticX, fromRight, fromBottom);
            }
            else if (IsFloat(child.Style))
            {
                var frame = child.Frame;
                child.Frame = frame with { X = fromRight ? blockSize - frame.Y - frame.Width : frame.Y, Y = ProjectInline(frame.X, frame.Height) };
            }
            else if (child is InlineBox { Frame.Width: 0, Frame.Height: 0 })
            {
                ProjectVerticalLine(child, blockSize, inlineSize, axes, fromBottom, indent);
            }
            else
            {
                var frame = child.Frame;
                child.Frame = new Rect(fromRight ? blockSize - frame.Bottom : frame.Y,
                    ProjectInline(frame.X, frame.Width), frame.Height, frame.Width);
            }
        }

        double ProjectInline(double start, double width) => axes.InlineReversed ? inlineSize - start - width : start;
    }

    private static double VerticalTextIndent(Box.Box box, double inlineSize, bool fromBottom)
    {
        if (!fromBottom || box.Style is not { } style
            || style.Get(PropertyId.WritingMode) is not CssKeyword { Name: "vertical-lr" or "vertical-rl" }
            || style.Get(PropertyId.Direction) is not CssKeyword { Name: "rtl" })
        {
            return 0;
        }

        // The reversed inline axis shifts the first line by its start indent.
        var value = style.Get(PropertyId.TextIndent);
        if (value is CssValueList { Values: [var first, ..] } list)
        {
            foreach (var item in list.Values)
            {
                if (item is CssKeyword { Name: "hanging" })
                {
                    return 0;
                }
            }

            value = first;
        }

        return ResolveLength(value, inlineSize, viewport: null, allowAuto: false) ?? 0;
    }
}
