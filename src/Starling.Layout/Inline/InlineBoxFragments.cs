// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

/// <summary>
/// One line fragment of a <c>display:inline</c> box: its border box, in the
/// coordinates of the box's text fragments, and whether it carries the box's
/// start or end padding and border.
/// </summary>
public readonly record struct InlineBoxFragment(Rect BorderBox, bool HasStartEdge, bool HasEndEdge);

/// <summary>
/// The line fragments of a <c>display:inline</c> box, which has no frame of
/// its own. Paint draws its background and border around them, and script
/// reads them as the element's client rects.
/// </summary>
public static class InlineBoxFragments
{
    /// <summary>
    /// Appends one fragment per line that holds text of <paramref name="box"/>
    /// or of the <c>display:inline</c> boxes inside it, in line order. Each
    /// surrounds the box's content area on that line (CSS 2.1 §10.6.1) with its
    /// block-axis padding and border. With <c>box-decoration-break: slice</c>
    /// only the first fragment has the start edge and only the last has the
    /// end edge; with <c>clone</c> every fragment has both (CSS Break 3 §5.4).
    /// A collapsed space can still carry the box's opening decoration.
    /// A box without text has one fragment where its content sits on its line.
    /// </summary>
    public static void Collect(InlineBox box, InlineBoxMetrics metrics, List<InlineBoxFragment> fragments)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(fragments);

        if (IsVertical(box))
        {
            CollectVertical(box, metrics, fragments);
            return;
        }

        var lines = new List<LineExtent>();
        CollectLineExtents(box, lines);
        if (lines.Count > 1 && lines.Exists(static line => line.Order != 0))
        {
            MergeVisualRuns(lines);
        }

        var padding = metrics.Padding;
        var border = metrics.Border;
        var clone = Clones(box);
        var top = padding.Top + border.Top;
        var height = top + metrics.ContentAreaHeight + padding.Bottom + border.Bottom;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = clone || (box.StartsInline && i == 0);
            var last = clone || (box.EndsInline && i == lines.Count - 1);

            // CSS Text 3 §4.1.2: the collapsible space where a line breaks is
            // removed, so a fragment the box continues past ends at its last ink.
            var right = i == lines.Count - 1 || (lines[i + 1].Y == line.Y && lines[i + 1].ColumnIndex == line.ColumnIndex)
                ? line.Right : line.TrimmedRight;
            if (double.IsNegativeInfinity(right))
            {
                if (!first || (padding.Left == 0 && border.Left == 0 && !clone))
                {
                    continue;
                }
                right = line.Left;
            }

            var left = line.Left - (first ? padding.Left + border.Left : 0);
            right += last ? padding.Right + border.Right : 0;
            var rect = new Rect(left, line.BaselineY - metrics.ContentAreaAscent - top, right - left, height);
            fragments.Add(new InlineBoxFragment(rect, first, last));
        }
    }

    internal static void CollectWithBoundaries(InlineBox box, InlineBoxMetrics metrics, List<InlineBoxFragment> fragments)
    {
        if (TryCollectBoundaryRects(box, out var before, out var after))
        {
            if (before is not null)
            {
                foreach (var fragment in before)
                {
                    fragments.Add(new InlineBoxFragment(fragment, false, false));
                }
            }

            Collect(box, metrics, fragments);
            if (after is not null)
            {
                foreach (var fragment in after)
                {
                    fragments.Add(new InlineBoxFragment(fragment, false, false));
                }
            }

            return;
        }

        Collect(box, metrics, fragments);
    }

    /// <summary>True when <paramref name="box"/> is an in-flow
    /// <c>display:inline</c> box, which lays out as line fragments.</summary>
    public static bool IsFragmented(InlineBox box, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InlineBoxMetrics? metrics)
    {
        ArgumentNullException.ThrowIfNull(box);
        metrics = box.Metrics;
        return metrics is not null && IsFlowInline(box);
    }

    /// <summary>
    /// Collects every box that represents <paramref name="box"/>'s element,
    /// in box-tree order. An inline box split around block children is
    /// replaced by several pieces that share one element, and its geometry
    /// spans all of them.
    /// </summary>
    internal static void CollectPieces(InlineBox box, List<InlineBox> pieces)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(pieces);
        if (box.Element is not { } element)
        {
            pieces.Add(box);
            return;
        }

        var scanRoot = (Box.Box)box;
        while (scanRoot.Parent is { } parent
            && (parent is AnonymousBlockBox || (parent is InlineBox inline && IsFlowDisplay(inline))))
        {
            scanRoot = parent;
        }

        var root = scanRoot.Parent ?? scanRoot;

        AddPieces(root);
        if (pieces.Count == 0)
        {
            pieces.Add(box);
        }

        void AddPieces(Box.Box node)
        {
            if (node is InlineBox inline && ReferenceEquals(inline.Element, element))
            {
                pieces.Add(inline);
            }

            foreach (var child in node.Children)
            {
                AddPieces(child);
            }
        }
    }

    /// <summary>
    /// Appends the border box of each line fragment of <paramref name="box"/>
    /// as CSSOM View client rects count them, in the coordinates of
    /// <see cref="Collect(InlineBox, InlineBoxMetrics, List{InlineBoxFragment})"/>.
    /// Unlike the painted fragments, they also cover the
    /// atomic inline and replaced boxes inside: such a box widens the line
    /// fragment it sits on, or adds its own border box when no text shares its
    /// line.
    /// </summary>
    public static void CollectBorderBoxes(InlineBox box, InlineBoxMetrics metrics, List<Rect> rects)
    {
        ArgumentNullException.ThrowIfNull(rects);
        List<Rect>? before = null;
        List<Rect>? after = null;
        if (TryCollectBoundaryRects(box, out before, out after) && before is not null)
        {
            foreach (var fragment in before)
            {
                rects.Add(fragment);
            }
        }

        var lines = new List<InlineBoxFragment>();
        Collect(box, metrics, lines);
        var first = rects.Count;
        foreach (var line in lines)
        {
            rects.Add(line.BorderBox);
        }

        AddAtomicContent(box, rects, first);
        if (after is not null)
        {
            foreach (var fragment in after)
            {
                rects.Add(fragment);
            }
        }
    }

    private static bool TryCollectBoundaryRects(InlineBox box, out List<Rect>? before, out List<Rect>? after)
    {
        before = null;
        after = null;
        if (!box.IsInlineSplitPiece || box.Element is not { } element)
        {
            return false;
        }

        var pieces = new List<InlineBox>();
        CollectPieces(box, pieces);
        var pieceIndex = pieces.FindIndex(piece => ReferenceEquals(piece, box));
        if (pieceIndex < 0)
        {
            return false;
        }

        var branch = BranchOf(box, out var flowParent);
        if (flowParent is null)
        {
            return false;
        }

        var branchIndex = flowParent.Children.IndexOf(branch);
        if (branchIndex < 0)
        {
            return false;
        }

        var vertical = IsVerticalStyle(flowParent.Style);
        var children = flowParent.Children;
        if (pieceIndex == 0)
        {
            var firstBlock = -1;
            for (var i = 0; i < branchIndex; i++)
            {
                if (IsSplitBlock(children[i], element))
                {
                    firstBlock = i;
                    break;
                }
            }

            if (firstBlock >= 0)
            {
                before = [];
                if (TryOpeningAnchor(flowParent, children, firstBlock, vertical, out var anchor))
                {
                    before.Add(ToPieceLocal(anchor, box, flowParent));
                }

                for (var i = firstBlock; i < branchIndex; i++)
                {
                    if (IsSplitBlock(children[i], element) && TryBlockLineRect(flowParent, children[i], vertical, out var blockRect))
                    {
                        before.Add(ToPieceLocal(blockRect, box, flowParent));
                    }
                }
            }
        }

        var nextBranch = children.Count;
        for (var i = pieceIndex + 1; i < pieces.Count; i++)
        {
            var next = BranchOf(pieces[i], out var nextFlow);
            if (!ReferenceEquals(nextFlow, flowParent))
            {
                continue;
            }

            var nextIndex = children.IndexOf(next);
            if (nextIndex >= 0)
            {
                nextBranch = nextIndex;
                break;
            }
        }

        for (var i = branchIndex + 1; i < nextBranch; i++)
        {
            if (IsSplitBlock(children[i], element) && TryBlockLineRect(flowParent, children[i], vertical, out var blockRect))
            {
                (after ??= []).Add(ToPieceLocal(blockRect, box, flowParent));
            }
        }

        return before is not null || after is not null;
    }

    private static Box.Box BranchOf(InlineBox box, out Box.Box? flowParent)
    {
        Box.Box current = box;
        while (current.Parent is { } parent
            && (parent is AnonymousBlockBox || (parent is InlineBox inline && IsFlowDisplay(inline))))
        {
            current = parent;
        }

        flowParent = current.Parent;
        return current;
    }

    private static Rect ToPieceLocal(Rect flowRect, InlineBox piece, Box.Box flowParent)
    {
        double x = 0;
        double y = 0;
        for (var current = piece.Parent; current is not null && !ReferenceEquals(current, flowParent); current = current.Parent)
        {
            x += current.Frame.X + current.Border.Left + current.Padding.Left;
            y += current.Frame.Y + current.Border.Top + current.Padding.Top;
        }

        return new Rect(flowRect.X - x, flowRect.Y - y, flowRect.Width, flowRect.Height);
    }

    private static bool IsSplitBlock(Box.Box box, Element element)
    {
        if (box is TextBox or InlineBox or AnonymousBlockBox)
        {
            return false;
        }

        if (box.Kind is not (BoxKind.BlockContainer or BoxKind.Replaced))
        {
            return false;
        }

        if (box.Style is { } style && (Block.BlockLayout.IsOutOfFlow(style) || Block.BlockLayout.IsFloat(style)))
        {
            return false;
        }

        if (box.Kind == BoxKind.Replaced && box.Style?.Get(PropertyId.Display) is CssKeyword display
            && display.Name.StartsWith("inline", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (box.Element is not { } node)
        {
            return false;
        }

        for (var current = node; current is not null; current = current.ParentElement)
        {
            if (ReferenceEquals(current, element))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryBlockLineRect(Box.Box flowParent, Box.Box block, bool vertical, out Rect rect)
    {
        rect = default;
        if (flowParent.Style is not { } style)
        {
            return false;
        }

        var reversed = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }
            ^ style.Get(PropertyId.WritingMode) is CssKeyword { Name: "sideways-lr" };
        if (vertical)
        {
            var inlineExtent = Math.Max(0, flowParent.Frame.Height - flowParent.Border.Vertical - flowParent.Padding.Vertical);
            if (Block.ColumnLayout.Resolve(style, inlineExtent, Size.Empty) is { Count: > 1 } tracks)
            {
                var index = ColumnIndexAt(tracks, inlineExtent, block.Frame.Y, block.Frame.Height, reversed);
                var origin = ColumnOrigin(tracks, inlineExtent, index, reversed);
                rect = new Rect(block.Frame.X, origin, block.Frame.Width, tracks.Width);
                return true;
            }

            rect = new Rect(block.Frame.X, 0, block.Frame.Width, inlineExtent);
            return true;
        }

        var contentWidth = Math.Max(0, flowParent.Frame.Width - flowParent.Border.Horizontal - flowParent.Padding.Horizontal);
        if (Block.ColumnLayout.Resolve(style, contentWidth, Size.Empty) is { Count: > 1 } columns)
        {
            var index = ColumnIndexAt(columns, contentWidth, block.Frame.X, block.Frame.Width, reversed);
            var origin = ColumnOrigin(columns, contentWidth, index, reversed);
            rect = new Rect(origin, block.Frame.Y, columns.Width, block.Frame.Height);
            return true;
        }

        rect = new Rect(0, block.Frame.Y, contentWidth, block.Frame.Height);
        return true;
    }

    private static int ColumnIndexAt(Block.ColumnLayout tracks, double inlineExtent, double start, double extent, bool reversed)
    {
        var best = 0;
        var bestOverlap = double.NegativeInfinity;
        for (var i = 0; i < tracks.Count; i++)
        {
            var origin = ColumnOrigin(tracks, inlineExtent, i, reversed);
            var overlap = extent > 0
                ? Math.Min(origin + tracks.Width, start + extent) - Math.Max(origin, start)
                : -Math.Abs(start - origin);
            if (overlap > bestOverlap)
            {
                best = i;
                bestOverlap = overlap;
            }
        }

        return best;
    }

    private static double ColumnOrigin(Block.ColumnLayout tracks, double inlineExtent, int index, bool reversed)
    {
        var offset = index * (tracks.Width + tracks.Gap);
        return reversed ? inlineExtent - tracks.Width - offset : offset;
    }

    private static bool TryOpeningAnchor(Box.Box flowParent, List<Box.Box> children, int firstBlockIndex, bool vertical, out Rect rect)
    {
        rect = default;
        if (!TryBlockLineRect(flowParent, children[firstBlockIndex], vertical, out var blockLine))
        {
            return false;
        }

        if (firstBlockIndex > 0 && children[firstBlockIndex - 1] is AnonymousBlockBox previous
            && !vertical && TryLastLineOpening(previous, out var opening))
        {
            var originX = previous.Frame.X + previous.Border.Left + previous.Padding.Left;
            var originY = previous.Frame.Y + previous.Border.Top + previous.Padding.Top;
            rect = new Rect(opening.X + originX, opening.Y + originY, opening.Width, opening.Height);
            return true;
        }

        rect = new Rect(blockLine.X, blockLine.Y, 0, 0);
        return true;
    }

    private static bool TryLastLineOpening(AnonymousBlockBox previous, out Rect opening)
    {
        opening = default;
        var fragments = new List<TextFragment>();
        CollectTextFragments(previous, fragments);
        if (fragments.Count == 0)
        {
            return false;
        }

        var lastTop = double.NegativeInfinity;
        foreach (var fragment in fragments)
        {
            lastTop = Math.Max(lastTop, fragment.Y);
        }

        var left = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var top = double.PositiveInfinity;
        var bottom = double.NegativeInfinity;
        foreach (var fragment in fragments)
        {
            if (!fragment.Y.Equals(lastTop))
            {
                continue;
            }

            left = Math.Min(left, fragment.X);
            right = Math.Max(right, fragment.X + fragment.Width);
            top = Math.Min(top, fragment.Y);
            bottom = Math.Max(bottom, fragment.Y + fragment.Height);
        }

        if (!double.IsFinite(left) || !double.IsFinite(right))
        {
            return false;
        }

        var rtl = previous.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        opening = new Rect(rtl ? left : right, top, 0, Math.Max(0, bottom - top));
        return true;
    }

    private static void CollectTextFragments(Box.Box box, List<TextFragment> fragments)
    {
        if (box is InlineBox { EmptyAnchor: { } anchor })
        {
            fragments.AddRange(anchor.Fragments);
        }

        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                fragments.AddRange(text.Fragments);
            }
            else if (child is InlineBox or AnonymousBlockBox)
            {
                CollectTextFragments(child, fragments);
            }
        }
    }

    private static bool IsVerticalStyle(ComputedStyle? style)
        => style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" };

    private static void AddAtomicContent(Box.Box box, List<Rect> rects, int first)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox || Block.BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            if (child is InlineBox nested && IsFlowInline(nested))
            {
                AddAtomicContent(nested, rects, first);
                continue;
            }

            var frame = child.Frame;
            var merged = false;
            for (var i = first; i < rects.Count; i++)
            {
                var line = rects[i];
                if (frame.Y < line.Bottom && frame.Bottom > line.Y)
                {
                    var left = Math.Min(line.X, frame.X);
                    rects[i] = new Rect(left, line.Y, Math.Max(line.Right, frame.Right) - left, line.Height);
                    merged = true;
                    break;
                }
            }

            if (!merged)
            {
                var at = first;
                while (at < rects.Count && rects[at].Y <= frame.Y)
                {
                    at++;
                }

                rects.Insert(at, frame);
            }
        }
    }

    /// <summary>True when every line fragment of <paramref name="box"/> has its
    /// own start and end edges (CSS Break 3 §5.4 <c>box-decoration-break: clone</c>).</summary>
    public static bool Clones(InlineBox box)
        => box.Style?.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" };

    internal static bool IsFlowDisplay(InlineBox box) => box.Style?.Get(PropertyId.Display) is CssKeyword
        { Name: "inline" or "ruby" or "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container" };

    private static bool IsFlowInline(InlineBox box) =>
        IsFlowDisplay(box) && box.Frame.Height == 0 && !Block.BlockLayout.IsOutOfFlow(box.Style);

    private static bool IsVertical(InlineBox box) => IsVerticalStyle(box.Style);

    // In vertical writing modes the text fragments are projected into physical
    // coordinates: X is the line's column and Y advances along the line.
    // Each line fragment therefore spans Y between its first and last text,
    // while its block-axis width is the inline box's content area.
    private static void CollectVertical(InlineBox box, InlineBoxMetrics metrics, List<InlineBoxFragment> fragments)
    {
        var runs = new List<VerticalRun>();
        CollectVerticalRuns(box, runs);
        var columnsContext = FindVerticalColumns(box);
        var lines = new List<VerticalLine>();
        foreach (var original in runs)
        {
            var run = original;
            if (columnsContext is { } verticalColumns)
            {
                run = run with { ColumnIndex = verticalColumns.ColumnAt(run.Y + run.Height / 2) };
            }

            VerticalLine? line = null;
            foreach (var candidate in lines)
            {
                if (candidate.ColumnIndex == run.ColumnIndex && candidate.X.Equals(run.X))
                {
                    line = candidate;
                    break;
                }
            }

            if (line is null)
            {
                line = new VerticalLine(run.ColumnIndex, run.X, run.Width);
                lines.Add(line);
            }
            else
            {
                line.Width = Math.Max(line.Width, run.Width);
            }

            line.Baseline = double.IsNaN(line.Baseline) ? run.Baseline : line.Baseline;
            line.Top = Math.Min(line.Top, run.Y);
            line.Bottom = Math.Max(line.Bottom, run.Y + run.Height);
        }

        var padding = metrics.Padding;
        var border = metrics.Border;
        var clone = Clones(box);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = clone || (box.StartsInline && i == 0);
            var last = clone || (box.EndsInline && i == lines.Count - 1);
            // A trimmed box keeps its untrimmed baseline: in vertical writing
            // the content area spans from descent left of the alphabetic
            // baseline to ascent right of it, so only the trimmed side moves.
            var trimmed = box.Style?.Get(PropertyId.TextBoxTrim) is CssKeyword { Name: "trim-start" or "trim-end" or "trim-both" };
            var contentX = trimmed && !double.IsNaN(line.Baseline)
                ? line.X + line.Width - line.Baseline - (metrics.ContentAreaHeight - metrics.ContentAreaAscent)
                : line.X + (line.Width - metrics.ContentAreaHeight) / 2;
            var top = first ? padding.Top + border.Top : 0;
            var bottom = last ? padding.Bottom + border.Bottom : 0;
            var left = contentX - padding.Left - border.Left;
            var width = metrics.ContentAreaHeight + padding.Horizontal + border.Horizontal;
            var rect = new Rect(left, line.Top - top, width, line.Bottom - line.Top + top + bottom);
            fragments.Add(new InlineBoxFragment(rect, first, last));
        }
    }

    private static VerticalColumnsContext? FindVerticalColumns(InlineBox box)
    {
        var top = box;
        while (top.Parent is InlineBox parent && IsFlowDisplay(parent))
        {
            top = parent;
        }

        if (top.Parent is not { } owner)
        {
            return null;
        }

        for (var ancestor = owner; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (!IsVerticalStyle(ancestor.Style) || ancestor.Style is not { } style)
            {
                continue;
            }

            var inlineExtent = Math.Max(0, ancestor.Frame.Height - ancestor.Border.Vertical - ancestor.Padding.Vertical);
            if (inlineExtent <= 0 || Block.ColumnLayout.Resolve(style, inlineExtent, Size.Empty) is not { Count: > 1 } tracks)
            {
                continue;
            }

            double offsetY = 0;
            for (var current = owner; !ReferenceEquals(current, ancestor); current = current.Parent!)
            {
                offsetY += current.Frame.Y + current.Border.Top + current.Padding.Top;
            }

            var reversed = (style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
                ^ style.Get(PropertyId.WritingMode) is CssKeyword { Name: "sideways-lr" };
            return new VerticalColumnsContext(tracks, inlineExtent, offsetY, reversed);
        }

        return null;
    }

    private readonly record struct VerticalColumnsContext(Block.ColumnLayout Tracks, double InlineExtent, double OffsetY, bool Reversed)
    {
        public int ColumnAt(double localY)
        {
            var position = localY + OffsetY;
            var best = 0;
            var bestDistance = double.PositiveInfinity;
            for (var i = 0; i < Tracks.Count; i++)
            {
                var origin = ColumnOrigin(Tracks, InlineExtent, i, Reversed);
                if (position >= origin && position <= origin + Tracks.Width)
                {
                    return i;
                }

                var distance = position < origin ? origin - position : position - (origin + Tracks.Width);
                if (distance < bestDistance)
                {
                    best = i;
                    bestDistance = distance;
                }
            }

            return best;
        }
    }

    private static void CollectVerticalRuns(Box.Box box, List<VerticalRun> runs)
    {
        var before = runs.Count;
        foreach (var child in box.Children)
        {
            switch (child)
            {
                case TextBox text:
                    foreach (var fragment in text.Fragments)
                    {
                        // Collapsed white space has no advance along a vertical
                        // line and must not stretch the inline box around it.
                        if (fragment.Height <= 0)
                        {
                            continue;
                        }

                        runs.Add(new VerticalRun(fragment.ColumnIndex, fragment.X, fragment.Width, fragment.Y, fragment.Height, fragment.Baseline));
                    }

                    break;
                case InlineBox nested when IsFlowInline(nested):
                    CollectVerticalRuns(nested, runs);
                    break;
            }
        }

        if (runs.Count == before && box is InlineBox { EmptyAnchor: { } anchor })
        {
            foreach (var fragment in anchor.Fragments)
            {
                runs.Add(new VerticalRun(fragment.ColumnIndex, fragment.X, fragment.Width, fragment.Y, fragment.Height, fragment.Baseline));
            }
        }
    }

    private readonly record struct VerticalRun(int ColumnIndex, double X, double Width, double Y, double Height, double Baseline);

    private sealed class VerticalLine(int columnIndex, double x, double width)
    {
        public int ColumnIndex { get; } = columnIndex;
        public double X { get; } = x;
        public double Width { get; set; } = width;
        public double Baseline { get; set; } = double.NaN;
        public double Top { get; set; } = double.PositiveInfinity;
        public double Bottom { get; set; } = double.NegativeInfinity;
    }

    /// <summary>One line's share of the box. <see cref="TrimmedRight"/> excludes
    /// collapsible white space at the end of the line.</summary>
    private record struct LineExtent(int ColumnIndex, double Y, double BaselineY, double Left, double Right, double TrimmedRight, int Order = 0)
    {
        public required double Height { get; init; }
    }

    // An intervening run from outside this box splits the decoration, even
    // when both pieces land on the same baseline (CSS Break 3 §5.4).
    private static void MergeVisualRuns(List<LineExtent> lines)
    {
        lines.Sort(static (a, b) =>
        {
            var column = a.ColumnIndex.CompareTo(b.ColumnIndex);
            var row = a.Y.CompareTo(b.Y);
            return column != 0 ? column : row != 0 ? row : a.Order.CompareTo(b.Order);
        });
        var count = 1;
        for (var i = 1; i < lines.Count; i++)
        {
            var previous = lines[count - 1];
            var current = lines[i];
            if (current.ColumnIndex == previous.ColumnIndex && current.Y == previous.Y
                && (previous.Order == 0 || current.Order == previous.Order + 1))
            {
                lines[count - 1] = previous with
                {
                    Left = Math.Min(previous.Left, current.Left),
                    Right = Math.Max(previous.Right, current.Right),
                    TrimmedRight = Math.Max(previous.TrimmedRight, current.TrimmedRight),
                    Height = Math.Max(previous.Height, current.Height),
                    Order = current.Order,
                };
            }
            else
            {
                lines[count++] = current;
            }
        }
        lines.RemoveRange(count, lines.Count - count);
    }

    private static void CollectLineExtents(Box.Box box, List<LineExtent> lines)
    {
        if (box is InlineBox { EmptyAnchor: { } anchor }
            && box.Style?.Get(PropertyId.Display) is CssKeyword { Name: "ruby" })
        {
            foreach (var fragment in anchor.Fragments)
            {
                AddToLine(lines, fragment, collapses: false, preserve: true);
            }

            // The anchor already accounts for the widest level.
            return;
        }

        CollectTextExtents(box, lines);
        CollectAtomicExtents(box, lines);
    }

    private static void CollectTextExtents(Box.Box box, List<LineExtent> lines)
    {
        if (box is InlineBox { EmptyAnchor: { } anchor })
        {
            foreach (var fragment in anchor.Fragments)
            {
                AddToLine(lines, fragment, collapses: false, preserve: true);
            }
        }

        foreach (var child in box.Children)
        {
            switch (child)
            {
                case TextBox text:
                    var collapses = WhiteSpaceMode.Resolve(text.Style).CollapseSpaces;
                    foreach (var fragment in text.Fragments)
                    {
                        AddToLine(lines, fragment, collapses);
                    }

                    break;
                case InlineBox nested when IsFlowInline(nested):
                    CollectTextExtents(nested, lines);
                    break;
            }
        }
    }

    private static void CollectAtomicExtents(Box.Box box, List<LineExtent> lines)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox)
            {
                continue;
            }

            if (child is InlineBox nested && IsFlowInline(nested))
            {
                CollectAtomicExtents(nested, lines);
                continue;
            }

            if (!Block.BlockLayout.IsOutOfFlow(child.Style))
            {
                AddFrameToLine(lines, child.Frame);
            }
        }
    }

    private static void AddFrameToLine(List<LineExtent> lines, Rect frame)
    {
        if (frame.Width <= 0 && frame.Height <= 0)
        {
            return;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (frame.Y < line.Y + line.Height && frame.Bottom > line.Y)
            {
                lines[i] = line with
                {
                    Left = Math.Min(line.Left, frame.X),
                    Right = Math.Max(line.Right, frame.Right),
                    TrimmedRight = Math.Max(line.TrimmedRight, frame.Right),
                };
                return;
            }
        }
    }

    private static void AddToLine(List<LineExtent> lines, TextFragment fragment, bool collapses, bool preserve = false)
    {
        var right = fragment.X + fragment.Width;
        var trimmedRight = preserve ? right
            : fragment.Text.Length == 0 || (collapses && WhiteSpaceMode.IsTrimmableSpace(fragment.Text)) ? double.NegativeInfinity : right;
        for (var i = 0; fragment.VisualOrder == 0 && i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Order == 0 && line.Y.Equals(fragment.Y) && line.ColumnIndex == fragment.ColumnIndex)
            {
                lines[i] = line with
                {
                    Left = Math.Min(line.Left, fragment.X),
                    Right = Math.Max(line.Right, right),
                    TrimmedRight = Math.Max(line.TrimmedRight, trimmedRight),
                };
                return;
            }
        }

        lines.Add(new LineExtent(fragment.ColumnIndex, fragment.Y, fragment.Y + fragment.Baseline, fragment.X, right, trimmedRight, fragment.VisualOrder)
        {
            Height = fragment.Height,
        });
    }

}
