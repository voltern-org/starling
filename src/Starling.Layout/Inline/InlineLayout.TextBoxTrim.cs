// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

// CSS Inline 3 §6.2: text-box-trim removes the leading above the first
// formatted line and below the last formatted line of a block container.
internal sealed partial class InlineLayout
{
    /// <summary>
    /// CSS Inline 3 §6.2: trims a non-root inline box's content box on the
    /// sides its own <c>text-box-trim</c> names. The box's layout bounds stay
    /// as its line-height derives them; only the painted content area changes.
    /// </summary>
    private InlineBoxMetrics? TryTrimInlineBox(ComputedStyle? style, double fontSize, FontSpec spec, InlineBoxMetrics metrics)
    {
        if (style?.Get(PropertyId.TextBoxTrim) is not CssKeyword trim
            || trim.Name is not ("trim-start" or "trim-end" or "trim-both"))
        {
            return null;
        }

        var (over, under) = ResolveTextEdge(style.Get(PropertyId.TextBoxEdge));
        var edges = _measurer.TextEdgeMetrics(fontSize, spec);
        var ascent = metrics.ContentAreaAscent;
        var descent = metrics.ContentAreaHeight - metrics.ContentAreaAscent;
        var underIsStart = style.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-lr" or "sideways-lr" };
        var start = trim.Name is "trim-start" or "trim-both";
        var end = trim.Name is "trim-end" or "trim-both";
        if (start)
        {
            if (underIsStart)
            {
                descent = UnderDepth(under, edges);
            }
            else
            {
                ascent = OverHeight(over, edges);
            }
        }

        if (end)
        {
            if (underIsStart)
            {
                ascent = OverHeight(over, edges);
            }
            else
            {
                descent = UnderDepth(under, edges);
            }
        }

        return metrics with { ContentAreaAscent = ascent, ContentAreaHeight = ascent + descent };
    }

    /// <summary>
    /// Applies the block-container text-box-trim requests that reach the lines
    /// laid out for <paramref name="container"/>. Returns the trimmed content
    /// height and moves the trimmed content and line boxes.
    /// </summary>
    private double ApplyTextBoxTrim(
        Box.Box container,
        ComputedStyle? firstLineStyle,
        List<LineSpan> lines,
        List<double> lineBaselines,
        List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> placedImages,
        List<InlineBox> placedAtomics,
        List<Box.Box> staticBoxes,
        double contentHeight)
    {
        if (lines.Count == 0 || contentHeight <= 0 || container.Style is not { } style)
        {
            return contentHeight;
        }

        var writingMode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
        if (writingMode is not ("horizontal-tb" or "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr"))
        {
            return contentHeight;
        }

        var vertical = writingMode is not "horizontal-tb";
        var blockStartIsOver = writingMode is "horizontal-tb" or "vertical-rl" or "sideways-rl";
        var startRequested = TextBoxTrimRequested(container, start: true, vertical);
        var endRequested = TextBoxTrimRequested(container, start: false, vertical);
        if (!startRequested && !endRequested)
        {
            return contentHeight;
        }

        var firstLine = 0;
        while (firstLine < lines.Count - 1 && lines[firstLine].Height <= 0)
        {
            firstLine++;
        }

        var lastLine = lines.Count - 1;
        while (lastLine > 0 && (lines[lastLine].Height <= 0 || lines[lastLine].Top >= contentHeight - 0.01))
        {
            lastLine--;
        }

        var startTrim = 0d;
        if (startRequested && lines[firstLine].Height > 0)
        {
            var line = lines[firstLine];
            var baseline = lineBaselines.Count > firstLine ? lineBaselines[firstLine] - line.Top : line.Height / 2;
            var (metrics, over, under) = TrimMetrics(firstLineStyle ?? style);
            startTrim = blockStartIsOver
                ? Math.Clamp(baseline - OverHeight(over, metrics), 0, line.Height)
                : Math.Clamp(line.Height - baseline - UnderDepth(under, metrics), 0, line.Height);
        }

        var endTrim = 0d;
        if (endRequested && lastLine >= firstLine && lines[lastLine].Height > 0)
        {
            var line = lines[lastLine];
            var baseline = lineBaselines.Count > lastLine ? lineBaselines[lastLine] - line.Top : line.Height / 2;
            var endStyle = lastLine == firstLine && firstLineStyle is not null ? firstLineStyle : style;
            var (metrics, over, under) = TrimMetrics(endStyle);
            endTrim = blockStartIsOver
                ? Math.Clamp(line.Height - baseline - UnderDepth(under, metrics), 0, line.Height)
                : Math.Clamp(baseline - OverHeight(over, metrics), 0, line.Height);
        }

        if (startTrim == 0 && endTrim == 0)
        {
            return contentHeight;
        }

        if (startTrim + endTrim > contentHeight)
        {
            var scale = contentHeight / (startTrim + endTrim);
            startTrim *= scale;
            endTrim *= scale;
        }

        var oldLines = lines.ToArray();
        foreach (var (owner, index) in fragments)
        {
            var fragment = owner.Fragments[index];
            var lineIndex = LineAt(oldLines, fragment.Y);
            if (lineIndex == lastLine && endTrim > 0 && !vertical)
            {
                fragment = fragment with { Height = Math.Max(0, fragment.Height - endTrim) };
            }

            if (startTrim != 0)
            {
                fragment = fragment with { Y = fragment.Y - startTrim };
            }

            owner.Fragments[index] = fragment;
        }

        if (startTrim != 0)
        {
            foreach (var image in placedImages)
            {
                image.Frame = image.Frame with { Y = image.Frame.Y - startTrim };
            }

            foreach (var atomic in placedAtomics)
            {
                atomic.Frame = atomic.Frame with { Y = atomic.Frame.Y - startTrim };
            }

            foreach (var box in staticBoxes)
            {
                box.StaticY -= startTrim;
            }

            foreach (var child in container.Children)
            {
                if (Block.BlockLayout.IsFloat(child.Style))
                {
                    child.Frame = child.Frame with { Y = child.Frame.Y - startTrim };
                }
            }

            if (!vertical)
            {
                ShiftTrimRequesterFloats(container, startTrim);
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i > 0)
            {
                line = line with { Top = line.Top - startTrim };
            }

            if (i == firstLine)
            {
                line = line with { Height = Math.Max(0, line.Height - startTrim) };
            }

            if (i == lastLine)
            {
                line = line with { Height = Math.Max(0, line.Height - endTrim) };
            }

            lines[i] = line;
        }

        var trimmed = Math.Max(0, contentHeight - startTrim - endTrim);
        foreach (var line in lines)
        {
            if (line.ClearFloor is { } floor)
            {
                trimmed = Math.Max(trimmed, floor);
            }
        }

        return trimmed;
    }

    private (TextEdgeMetrics Metrics, string Over, string Under) TrimMetrics(ComputedStyle? style)
    {
        var fontSize = ResolveFontSize(style);
        var spec = ResolveFontSpec(style);
        var (over, under) = ResolveTextEdge(style?.Get(PropertyId.TextBoxEdge));
        return (_measurer.TextEdgeMetrics(fontSize, spec), over, under);
    }

    // A trimmed first line moves its block's out-of-flow floats with the line's
    // block-start content.
    private static void ShiftTrimRequesterFloats(Box.Box container, double startTrim)
    {
        var child = container;
        while (child.Parent is { } parent && IsBlockFlowContainer(parent)
            && IsFlowEdgeChild(parent, child, start: true) && !HasBlockEdge(child, start: true))
        {
            if (RequestsTrim(parent.Style, start: true))
            {
                foreach (var sibling in parent.Children)
                {
                    if (Block.BlockLayout.IsFloat(sibling.Style))
                    {
                        sibling.Frame = sibling.Frame with { Y = sibling.Frame.Y - startTrim };
                    }
                }

                return;
            }

            child = parent;
        }
    }

    private static (string Over, string Under) ResolveTextEdge(CssValue? value)
    {
        switch (value)
        {
            case CssKeyword { Name: "text" or "auto" }:
                return ("text", "text");
            case CssKeyword { Name: "cap" or "ex" }:
                return (value is CssKeyword keyword ? keyword.Name : "text", "text");
            case CssKeyword { Name: "alphabetic" }:
                return ("text", "alphabetic");
            case CssKeyword { Name: var single }:
                return (single, single);
            case CssValueList { Values: [CssKeyword over, CssKeyword under] }:
                return (over.Name, under.Name);
            default:
                return ("text", "text");
        }
    }

    private static double OverHeight(string edge, TextEdgeMetrics metrics) => edge switch
    {
        "cap" => metrics.CapOver,
        "ex" => metrics.XOver,
        "ideographic" => metrics.IdeographicOver,
        "ideographic-ink" => metrics.IdeographicInkOver,
        "alphabetic" => 0,
        _ => metrics.TextOver,
    };

    private static double UnderDepth(string edge, TextEdgeMetrics metrics) => edge switch
    {
        "alphabetic" => -metrics.Alphabetic,
        "ideographic" => -metrics.IdeographicUnder,
        "ideographic-ink" => -metrics.IdeographicInkUnder,
        _ => -metrics.TextUnder,
    };

    private static bool TextBoxTrimRequested(Box.Box container, bool start, bool vertical)
    {
        if (RequestsTrim(container.Style, start))
        {
            return true;
        }

        var child = container;
        while (child.Parent is { } parent)
        {
            if (!IsBlockFlowContainer(parent) || IsVertical(parent.Style) != vertical)
            {
                return false;
            }

            if (!IsFlowEdgeChild(parent, child, start))
            {
                return false;
            }

            if (HasBlockEdge(child, start))
            {
                return false;
            }

            if (RequestsTrim(parent.Style, start))
            {
                return true;
            }

            child = parent;
        }

        return false;
    }

    private bool TryTrimControlTextBox(Box.Box control, double lineHeight, out double startTrim, out double endTrim)
    {
        startTrim = 0;
        endTrim = 0;
        if (control.Style is not { } style
            || style.Get(PropertyId.TextBoxTrim) is not CssKeyword trim
            || trim.Name is not ("trim-start" or "trim-end" or "trim-both"))
        {
            return false;
        }

        var fontSize = ResolveFontSize(style);
        var spec = ResolveFontSpec(style);
        var metrics = _measurer.TextEdgeMetrics(fontSize, spec);
        var (over, under) = ResolveTextEdge(style.Get(PropertyId.TextBoxEdge));
        var baseline = _measurer.Baseline(fontSize, spec, lineHeight);
        if (trim.Name is "trim-start" or "trim-both")
        {
            startTrim = Math.Clamp(baseline - OverHeight(over, metrics), 0, lineHeight);
        }

        if (trim.Name is "trim-end" or "trim-both")
        {
            endTrim = Math.Clamp(lineHeight - baseline - UnderDepth(under, metrics), 0, lineHeight);
        }

        if (startTrim + endTrim > lineHeight)
        {
            var scale = lineHeight / (startTrim + endTrim);
            startTrim *= scale;
            endTrim *= scale;
        }

        return startTrim > 0 || endTrim > 0;
    }

    private static void ShiftControlText(Box.Box box, double dy)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                for (var i = 0; i < text.Fragments.Count; i++)
                {
                    text.Fragments[i] = text.Fragments[i] with { Y = text.Fragments[i].Y + dy };
                }
            }
            else if (child.Kind == BoxKind.AnonymousBlock)
            {
                ShiftControlText(child, dy);
            }
        }
    }

    private static bool RequestsTrim(ComputedStyle? style, bool start)
    {
        var keyword = start ? "trim-start" : "trim-end";
        return style?.Get(PropertyId.TextBoxTrim) is CssKeyword trim
            && trim.Name is var name && (name == keyword || name == "trim-both");
    }

    private static bool IsBlockFlowContainer(Box.Box box)
        => (box.Kind == BoxKind.BlockContainer || box.Kind == BoxKind.AnonymousBlock)
            && !Block.BlockLayout.IsFlexContainer(box.Style)
            && !Block.BlockLayout.IsGridContainer(box.Style)
            && !Table.TableLayout.IsTable(box);

    private static bool IsVertical(ComputedStyle? style)
        => style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" };

    private static bool IsFlowEdgeChild(Box.Box parent, Box.Box child, bool start)
    {
        Box.Box? edge = null;
        foreach (var candidate in parent.Children)
        {
            if (candidate is MarkerBox { Position: MarkerPosition.Outside }
                || Block.BlockLayout.IsOutOfFlow(candidate.Style)
                || Block.BlockLayout.IsFloat(candidate.Style)
                || candidate is AnonymousBlockBox && IsEmptySplitPieceBucket(candidate))
            {
                continue;
            }

            edge = candidate;
            if (start)
            {
                break;
            }
        }

        return ReferenceEquals(edge, child);
    }

    // A split inline box can leave an empty anonymous piece before the block
    // it wrapped. It generates no formatted line, so it is not the first or
    // last formatted line of its block container. Other empty anonymous
    // blocks still have no first formatted line and block propagation.
    private static bool IsEmptySplitPieceBucket(Box.Box box)
    {
        if (HasLineContent(box))
        {
            return false;
        }

        var split = false;
        var onlySplit = true;
        Walk(box);
        return split && onlySplit;

        void Walk(Box.Box node)
        {
            foreach (var child in node.Children)
            {
                if (child is TextBox text)
                {
                    if (text.Text.Length > 0 && text.Text.AsSpan().ContainsAnyExcept(" \t\r\n\f"))
                    {
                        onlySplit = false;
                    }

                    continue;
                }

                if (child is InlineBox inline)
                {
                    if (!inline.IsInlineSplitPiece)
                    {
                        onlySplit = false;
                    }
                    else
                    {
                        split = true;
                    }
                }

                Walk(child);
            }
        }
    }

    private static bool HasLineContent(Box.Box box)
    {
        if (box is TextBox text)
        {
            if (text.Text.Length == 0)
            {
                return false;
            }

            if (text.Text.AsSpan().ContainsAnyExcept(" \t\r\n\f")
                || text.Style?.Get(PropertyId.WhiteSpaceCollapse) is CssKeyword { Name: "preserve" or "preserve-breaks" or "preserve-spaces" or "break-spaces" })
            {
                return true;
            }

            return false;
        }

        if (box is ImageBox)
        {
            return true;
        }

        if (box is InlineBox inline && inline.Children.Count == 0)
        {
            var display = inline.Style?.Get(PropertyId.Display) as CssKeyword;
            return inline.IsFormWidget || display?.Name is "inline-block" or "inline-flex" or "inline-grid" or "inline-table";
        }

        foreach (var child in box.Children)
        {
            if (HasLineContent(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasBlockEdge(Box.Box box, bool start)
        => start ? box.Border.Top + box.Padding.Top != 0 : box.Border.Bottom + box.Padding.Bottom != 0;
}
