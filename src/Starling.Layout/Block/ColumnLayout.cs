// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal readonly record struct ColumnRuleSet(double FirstCenter, double Step, int RuleCount, double Start, double Length, bool Horizontal);

// Temporary row boundaries and item placement during column fragmentation.
internal sealed class ColumnRows
{
    public List<double> Starts { get; } = [];
    public Dictionary<Box.Box, int> Items { get; } = [];
    public List<ColumnLayout.Break> Boundaries { get; } = [];
}

internal readonly record struct ColumnLayout(double Width, double Gap, int Count)
{
    public static ColumnLayout? Resolve(ComputedStyle? style, double availableWidth, Size viewport)
    {
        if (style is null)
        {
            return null;
        }

        var specifiedCount = style.Get(PropertyId.ColumnCount) as CssNumber;
        if (specifiedCount is null && style.Get(PropertyId.ColumnWidth) is CssKeyword { Name: "auto" })
        {
            return null;
        }

        var gap = BlockLayout.ResolveLength(style, PropertyId.ColumnGap, availableWidth, viewport)
            ?? BlockLayout.ResolveLength(style, PropertyId.FontSize, null, viewport) ?? 16;
        var count = specifiedCount?.Value ?? int.MaxValue;
        if (BlockLayout.ResolveLength(style, PropertyId.ColumnWidth, availableWidth, viewport, allowAuto: true) is { } preferred)
        {
            var fitting = Math.Floor((availableWidth + gap) / (Math.Max(1, preferred) + gap));
            count = Math.Min(count, fitting);
        }

        var usedCount = (int)Math.Clamp(count, 1, int.MaxValue);
        var width = Math.Max(0, (availableWidth + gap) / usedCount - gap);
        return new ColumnLayout(width, gap, usedCount);
    }

    public (double Height, int Occupied) Place(Box.Box parent, double naturalHeight, double availableWidth, double? height, bool inlineReversed,
        int first, int end, bool followedBySpanner, List<Box.Box> children, BlockLayout? block,
        Func<Box.Box, bool>? canSliceSubtree, bool vertical = false, bool blockReversed = false)
    {
        var pieces = new List<Piece>();
        var precedingBreak = Break.Allowed;
        end = Math.Min(end, children.Count);
        for (var childIndex = first; childIndex < end; childIndex++)
        {
            var child = children[childIndex];
            if (BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            child.BlockFragments = null;
            var frame = child.Frame;
            var atBoundary = child is AnonymousBlockBox ? Break.Allowed : BreakValue(child, PropertyId.BreakBefore);
            if (precedingBreak > atBoundary)
            {
                atBoundary = precedingBreak;
            }

            if (pieces.Count == 0)
            {
                atBoundary = Break.Allowed;
            }

            var projectsChildren = block is not null && child.Children.Count > 0 && CanProjectChildren(child, frame.Height);
            var plain = block is not null && child.Children.Count > 0 && IsPlainProjectable(child);
            var slicing = SliceMode.None;
            if (child is BlockBox && child.Style is { } style && CanSliceBlock(child, style)
                && (child.Children.Count == 0 || projectsChildren || canSliceSubtree?.Invoke(child) == true || plain))
            {
                slicing = style.Get(PropertyId.BreakInside) is CssKeyword { Name: "avoid" or "avoid-column" }
                    ? SliceMode.ColumnStart : SliceMode.Anywhere;
            }

            var project = projectsChildren || (plain && slicing != SliceMode.None);

            if (child is AnonymousBlockBox { ColumnLineStarts: { Count: > 0 } starts })
            {
                var orphans = child.Style?.Get(PropertyId.Orphans) is CssNumber orphanCount ? orphanCount.Value : 2;
                var widows = child.Style?.Get(PropertyId.Widows) is CssNumber widowCount ? widowCount.Value : 2;
                if (childIndex > 0 && children[childIndex - 1].IsBlockInInline)
                {
                    // A split inline's continuation after a block child starts
                    // at the remaining line in the block's column.
                    orphans = 1;
                }
                for (var i = 0; i < starts.Count; i++)
                {
                    var bottom = i + 1 < starts.Count ? frame.Y + starts[i + 1] : frame.Bottom;
                    var before = i == 0 ? atBoundary : Break.Allowed;
                    pieces.Add(new Piece(child, frame.Y + starts[i], bottom, before)
                    {
                        Line = i,
                        LineCount = starts.Count,
                        Orphans = orphans,
                        Widows = widows,
                    });
                }
            }
            else if (child.ColumnRows is { Starts: { Count: > 1 } rows } tracks && RowsFit(child, rows))
            {
                for (var i = 0; i < rows.Count; i++)
                {
                    var inset = child.Border.Top + child.Padding.Top;
                    var top = i == 0 ? frame.Y : frame.Y + inset + rows[i];
                    var bottom = i + 1 < rows.Count ? frame.Y + inset + rows[i + 1] : frame.Bottom;
                    var before = i == 0 ? atBoundary : tracks.Boundaries.Count > 0 ? tracks.Boundaries[i] : Break.Allowed;
                    pieces.Add(new Piece(child, top, bottom, before)
                    {
                        Slicing = projectsChildren ? slicing : SliceMode.None,
                        ProjectChildren = projectsChildren,
                    });
                }
            }
            else
            {
                var bottom = block?.ColumnBlockEnd(child) ?? frame.Bottom;
                var pieceSlice = bottom == frame.Bottom ? slicing : SliceMode.None;
                var probeSlice = plain && pieceSlice != SliceMode.None;
                pieces.Add(new Piece(child, frame.Y, bottom, atBoundary)
                {
                    Slicing = pieceSlice,
                    ProjectChildren = project,
                    Limits = probeSlice ? SliceLimits.Of(child, frame) : null,
                });
                if (bottom > frame.Bottom)
                {
                    naturalHeight = Math.Max(naturalHeight, bottom);
                }
            }
            precedingBreak = child is AnonymousBlockBox ? Break.Allowed : BreakValue(child, PropertyId.BreakAfter);
        }

        var columnHeight = height ?? naturalHeight;
        if (Count > 1 && (followedBySpanner || parent.Style?.Get(PropertyId.ColumnFill) is not CssKeyword { Name: "auto" }))
        {
            columnHeight = Math.Min(columnHeight, BalancedHeight(pieces, naturalHeight));
        }

        var placed = new List<Piece>(pieces.Count);
        var columns = PlanBreaks(pieces, columnHeight, placed, int.MaxValue) ?? 0;
        pieces = placed;
        HashSet<Box.Box>? verticalAnonymous = null;
        if (vertical)
        {
            foreach (var piece in pieces)
            {
                if (piece.Box is AnonymousBlockBox { ColumnLineStarts: not null } anonymous
                    && (verticalAnonymous ??= []).Add(anonymous))
                {
                    TransformVerticalInlineContent(anonymous, anonymous.Frame.Height, toLogical: true, blockReversed);
                }
            }
        }

        var originY = 0d;
        var usedHeight = 0d;
        var firstLine = 0;
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var column = piece.Column;
            if (i > 0 && column != pieces[i - 1].Column)
            {
                originY = piece.Top;
            }

            var offsetX = column * (Width + Gap);
            var x = inlineReversed ? availableWidth - Width - offsetX : offsetX;
            usedHeight = Math.Max(usedHeight, piece.Bottom - originY);
            var box = piece.Box;
            var anonymous = box as AnonymousBlockBox;
            pieces[i] = piece with { X = x, Y = box.Frame.Y - originY };
            if (i + 1 < pieces.Count && pieces[i + 1].Box == box)
            {
                continue;
            }

            if (anonymous?.ColumnLineStarts is { Count: > 0 })
            {
                var firstX = pieces[firstLine].X;
                var left = Math.Min(firstX, x);
                var right = Math.Max(firstX, x) + Width;
                var top = double.PositiveInfinity;
                var bottom = double.NegativeInfinity;
                for (var j = firstLine; j <= i; j++)
                {
                    var line = pieces[j];
                    var dy = line.Y - box.Frame.Y;
                    top = Math.Min(top, line.Top + dy);
                    bottom = Math.Max(bottom, line.Bottom + dy);
                }

                var bounds = new Rect(left, top, right - left, bottom - top);
                MoveInlineContent(anonymous, anonymous.ColumnLineStarts, pieces, firstLine, bounds);
                anonymous.ColumnLineStarts = null;
                box.Frame = bounds;
                box.LaidConstraint = null;
            }
            else if (pieces[firstLine].Column != column)
            {
                PlaceFragments(box, pieces, firstLine, i);
            }
            else
            {
                box.Frame = box.Frame.Translate(x, -originY);
                if (anonymous is not null)
                {
                    anonymous.ColumnLineStarts = null;
                }
            }

            box.ColumnRows = null;
            firstLine = i + 1;
        }

        if (verticalAnonymous is not null)
        {
            foreach (var anonymous in verticalAnonymous)
            {
                TransformVerticalInlineContent(anonymous, anonymous.Frame.Height, toLogical: false, blockReversed);
            }
        }

        return (Math.Max(usedHeight, naturalHeight - originY), columns);
    }

    private static void PlaceFragments(Box.Box box, List<Piece> pieces, int first, int last)
    {
        var frame = box.Frame;
        var fragments = new List<BlockFragment>();
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        for (var index = first; index <= last;)
        {
            var piece = pieces[index];
            var end = index;
            while (end < last && pieces[end + 1].Column == piece.Column)
            {
                end++;
            }

            var offset = piece.Top - frame.Y;
            var rect = new Rect(frame.X + piece.X, piece.Y + offset, frame.Width, pieces[end].Bottom - piece.Top);
            left = Math.Min(left, rect.X);
            top = Math.Min(top, rect.Y);
            right = Math.Max(right, rect.Right);
            bottom = Math.Max(bottom, rect.Bottom);
            fragments.Add(new BlockFragment(rect, index == first, end == last, offset, BlockFragmentAxis.TopToBottom));
            index = end + 1;
        }

        for (var index = 0; index < fragments.Count; index++)
        {
            var fragment = fragments[index];
            fragments[index] = fragment with { BorderBox = fragment.BorderBox.Translate(-left, -top) };
        }

        if (pieces[first].ProjectChildren)
        {
            BlockFragmentation.ProjectChildren(box, fragments);
        }
        else if (box.ColumnRows is { } rows)
        {
            foreach (var (item, group) in rows.Items)
            {
                var row = pieces[first + group];
                item.Frame = item.Frame.Translate(frame.X + row.X - left, row.Y - top);
            }
        }

        box.BlockFragments = fragments;
        box.Frame = new Rect(left, top, right - left, bottom - top);
        box.LaidConstraint = null;
    }

    private static bool RowsFit(Box.Box box, List<double> rows)
    {
        var end = box.Frame.Height - box.Border.Top - box.Padding.Top;
        for (var i = 1; i < rows.Count; i++)
        {
            if (rows[i] < rows[i - 1] || rows[i] < 0 || rows[i] > end)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool CanSliceBlock(Box.Box box, ComputedStyle style)
        => box.Element?.LocalName is not ("input" or "textarea" or "select" or "button" or "video" or "canvas")
            && !BlockLayout.IsFloat(style) && !BlockLayout.IsOutOfFlow(style)
            && style.Get(PropertyId.OverflowX) is CssKeyword { Name: "visible" or "clip" }
            && style.Get(PropertyId.OverflowY) is CssKeyword { Name: "visible" or "clip" }
            && !box.HasLayoutOrPaintContainment(style)
            && IntrinsicSizes.ContainedHeight(box) is null
            && !Position.PositionLayout.ContainsFixedDescendants(box, box.Style);

    private static bool CanProjectChildren(Box.Box box, double availableEnd)
    {
        if (box.Style is not { } boxStyle || boxStyle.Get(PropertyId.WritingMode) is not CssKeyword { Name: "horizontal-tb" }
            || boxStyle.Get(PropertyId.ColumnCount) is not CssKeyword { Name: "auto" }
            || boxStyle.Get(PropertyId.ColumnWidth) is not CssKeyword { Name: "auto" })
        {
            return false;
        }

        // Visible overflow can enter a later column while remaining inside the fragmented ancestor.
        if (boxStyle.Get(PropertyId.OverflowY) is CssKeyword { Name: "clip" })
        {
            availableEnd = Math.Min(availableEnd, box.Frame.Height);
        }

        var end = availableEnd - box.Border.Top - box.Padding.Top;
        foreach (var child in box.Children)
        {
            if (child is not BlockBox || child.Style is not { } style || !CanSliceBlock(child, style)
                || style.Get(PropertyId.BreakInside) is CssKeyword { Name: "avoid" or "avoid-column" }
                || child.BlockFragments is not null || child.Frame.Y < 0 || child.Frame.Bottom > end + 1d / 1024
                || !CanProjectChildren(child, end - child.Frame.Y))
            {
                return false;
            }
        }

        return true;
    }

    public void RecordRules(Box.Box parent, int occupied, double inlineSize, bool reversed, double start, double length, bool horizontal)
    {
        if (occupied < 2 || length <= 0)
        {
            return;
        }

        var first = Width + Gap / 2;
        var step = Width + Gap;
        (parent.ColumnRuleSets ??= []).Add(new ColumnRuleSet(
            reversed ? inlineSize - first : first, reversed ? -step : step, occupied - 1, start, length, horizontal));
    }

    internal enum Break : byte { Allowed, Avoid, Forced }

    internal static Break BreakValue(Box.Box box, PropertyId property)
    {
        var specified = box.Style?.Get(property) switch
        {
            CssKeyword { Name: "column" or "always" or "all" } => Break.Forced,
            CssKeyword { Name: "avoid" or "avoid-column" } => Break.Avoid,
            _ => Break.Allowed,
        };
        var propagated = property == PropertyId.BreakBefore ? box.FirstFlexLineBreak : box.LastFlexLineBreak;
        return propagated > specified && BlockLayout.IsFlexContainer(box.Style) ? propagated : specified;
    }

    private enum SliceMode : byte { None, ColumnStart, Anywhere }

    private readonly record struct SliceLimits(double ContentTop, double ContentBottom, (double Start, double End)[] Blocked)
    {
        public static SliceLimits Of(Box.Box box, Rect frame)
        {
            var contentTop = frame.Y + box.Border.Top + box.Padding.Top;
            var contentBottom = Math.Max(contentTop, frame.Bottom - box.Border.Bottom - box.Padding.Bottom);
            var blocked = new List<(double Start, double End)>();
            if (box.Children.Count > 0)
            {
                CollectBlocked(box, contentTop, blocked);
            }

            return new SliceLimits(contentTop, contentBottom, blocked.Count == 0 ? [] : [.. blocked]);
        }

        private static void CollectBlocked(Box.Box parent, double originY, List<(double Start, double End)> blocked)
        {
            foreach (var child in parent.Children)
            {
                if (BlockLayout.IsOutOfFlow(child.Style))
                {
                    continue;
                }

                var top = originY + child.Frame.Y;
                var bottom = top + child.Frame.Height;
                if (BlockLayout.IsFloat(child.Style) || child is not BlockBox box || child is AnonymousBlockBox
                    || !CanSliceBlock(box, box.Style!) || child.Style!.Get(PropertyId.BreakInside) is CssKeyword { Name: "avoid" or "avoid-column" })
                {
                    if (bottom > top)
                    {
                        blocked.Add((top, bottom));
                    }

                    continue;
                }

                // Decorations stay with the first and last fragment.
                var childContentTop = top + box.Border.Top + box.Padding.Top;
                var childContentBottom = Math.Max(childContentTop, bottom - box.Border.Bottom - box.Padding.Bottom);
                if (childContentTop > top)
                {
                    blocked.Add((top, childContentTop));
                }

                if (bottom > childContentBottom)
                {
                    blocked.Add((childContentBottom, bottom));
                }

                if (box.Children.Count > 0)
                {
                    CollectBlocked(box, childContentTop, blocked);
                }
            }
        }
    }

    private readonly record struct Piece(Box.Box Box, double Top, double Bottom, Break Before)
    {
        public int Line { get; init; }
        public int LineCount { get; init; }
        public double Orphans { get; init; }
        public double Widows { get; init; }
        public int Column { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public SliceMode Slicing { get; init; }
        public bool ProjectChildren { get; init; }
        public SliceLimits? Limits { get; init; }
    }

    private static bool IsPlainProjectable(Box.Box box)
    {
        if (box is TextBox)
        {
            return true;
        }

        if (box is not BlockBox)
        {
            return false;
        }

        if (box is not AnonymousBlockBox && !BlockLayout.IsBlockFlowWithoutFormattingContext(box))
        {
            return false;
        }

        foreach (var child in box.Children)
        {
            if (child.Frame.Bottom > box.Frame.Height - box.Border.Top - box.Padding.Top + 1d / 1024
                || BlockLayout.IsOutOfFlow(child.Style) || BlockLayout.IsFloat(child.Style) || !IsPlainProjectable(child))
            {
                return false;
            }
        }

        return true;
    }

    private static void TransformVerticalInlineContent(Box.Box box, double blockExtent, bool toLogical, bool blockReversed)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                TransformFragments(text.Fragments);
                continue;
            }

            if (child is InlineBox inline)
            {
                if (inline.EmptyAnchor is { } anchor)
                {
                    TransformFragments(anchor.Fragments);
                }

                if (inline.Frame.Width == 0 && inline.Frame.Height == 0)
                {
                    TransformVerticalInlineContent(inline, blockExtent, toLogical, blockReversed);
                }
                else
                {
                    inline.Frame = TransformRect(inline.Frame);
                }

                continue;
            }

            if (!BlockLayout.IsOutOfFlow(child.Style) && !BlockLayout.IsFloat(child.Style)
                && (child.Frame.Width != 0 || child.Frame.Height != 0))
            {
                child.Frame = TransformRect(child.Frame);
            }
        }

        void TransformFragments(List<TextFragment> fragments)
        {
            for (var i = 0; i < fragments.Count; i++)
            {
                var fragment = fragments[i];
                if (toLogical)
                {
                    var block = blockReversed ? blockExtent - fragment.X - fragment.Width : fragment.X;
                    fragments[i] = fragment with
                    {
                        X = fragment.Y,
                        Y = block,
                        Width = fragment.Height,
                        Height = fragment.Width,
                    };
                }
                else
                {
                    var x = blockReversed ? blockExtent - fragment.Y - fragment.Height : fragment.Y;
                    fragments[i] = fragment with
                    {
                        X = x,
                        Y = fragment.X,
                        Width = fragment.Height,
                        Height = fragment.Width,
                    };
                }
            }
        }

        Rect TransformRect(Rect rect)
        {
            if (toLogical)
            {
                var block = blockReversed ? blockExtent - rect.X - rect.Width : rect.X;
                return new Rect(rect.Y, block, rect.Height, rect.Width);
            }

            var x = blockReversed ? blockExtent - rect.Y - rect.Height : rect.Y;
            return new Rect(x, rect.X, rect.Height, rect.Width);
        }
    }

    private static void MoveInlineContent(Box.Box box, List<double> starts, List<Piece> pieces, int firstLine, Rect bounds)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                MoveText(text);
            }
            else if (BlockLayout.IsOutOfFlow(child.Style))
            {
                var placement = Line(child.StaticY);
                child.StaticX += placement.X - bounds.X;
                child.StaticY += placement.Y - bounds.Y;
            }
            else if (child is InlineBox { Metrics: not null } inline)
            {
                MoveInlineContent(inline, starts, pieces, firstLine, bounds);
                if (inline.EmptyAnchor is { } anchor)
                {
                    MoveText(anchor);
                }
            }
            else
            {
                var placement = Line(child.Frame.Y);
                child.Frame = child.Frame.Translate(placement.X - bounds.X, placement.Y - bounds.Y);
            }
        }

        void MoveText(TextBox text)
        {
            for (var i = 0; i < text.Fragments.Count; i++)
            {
                var fragment = text.Fragments[i];
                var placement = Line(fragment.Y);
                text.Fragments[i] = fragment with
                {
                    X = fragment.X + placement.X - bounds.X,
                    Y = fragment.Y + placement.Y - bounds.Y,
                    ColumnIndex = placement.Column,
                };
            }
        }

        Piece Line(double y)
        {
            var index = starts.BinarySearch(y);
            return pieces[firstLine + (index >= 0 ? index : Math.Max(0, ~index - 1))];
        }
    }

    private double BalancedHeight(List<Piece> pieces, double naturalHeight)
    {
        var count = Count;
        var lower = naturalHeight / count;
        var upper = naturalHeight;
        if (PlanBreaks(pieces, lower, placed: null, maxColumns: count) is int minimum && minimum <= count)
        {
            return lower;
        }

        // Find the shortest column that admits these block breaks. Subpixel
        // precision suffices: placement returns the actual block extents.
        for (var i = 0; i < 50 && upper - lower > 1d / 1024; i++)
        {
            var middle = lower + (upper - lower) / 2;
            if (PlanBreaks(pieces, middle, placed: null, maxColumns: count) is int needed && needed <= count)
            {
                upper = middle;
            }
            else
            {
                lower = middle;
            }
        }

        return upper;
    }

    // Find the last permissible break that fits each fragment. If a fixed
    // height leaves no such break, CSS Break 3 §4.4 relaxes the line limits
    // before it relaxes author break avoidance.
    private static int? PlanBreaks(List<Piece> pieces, double limit, List<Piece>? placed, int maxColumns)
    {
        // CSS sizes can describe far more empty continuations than are practical to lay out.
        const int maxSlices = 4096;
        var slices = 0;
        var column = 0;
        var start = 0;
        double? remainderTop = null;
        while (start < pieces.Count)
        {
            if (column == maxColumns)
            {
                return null;
            }

            var origin = remainderTop ?? (start == 0 ? 0 : pieces[start].Top);
            var bottom = origin;
            var hasContent = false;
            var allowed = start;
            var withoutLineLimits = start;
            var cursor = start;
            double? sliceAt = null;
            for (; cursor < pieces.Count; cursor++)
            {
                var piece = ReadPiece(cursor);
                if (cursor > start)
                {
                    if (piece.Before == Break.Forced)
                    {
                        allowed = cursor;
                        break;
                    }

                    if (hasContent && piece.Before != Break.Avoid)
                    {
                        withoutLineLimits = cursor;
                        if (AllowsLineBreak(pieces[start], piece))
                        {
                            allowed = cursor;
                        }
                    }
                }

                bottom = Math.Max(bottom, piece.Bottom);
                if (bottom - origin > limit)
                {
                    var edge = origin + limit;
                    var canSlice = piece.Slicing == SliceMode.Anywhere || piece.Slicing == SliceMode.ColumnStart && !hasContent;
                    if ((placed is not null || piece.Limits.HasValue
                        || piece.Box.Children.Count == 0 && piece.Box.Style?.Get(PropertyId.Height) is null or CssKeyword { Name: "auto" }) && canSlice && slices < maxSlices
                        && (!hasContent || piece.Bottom - piece.Top > limit)
                        && TrySlice(piece, origin, edge, out var sliceEdge))
                    {
                        sliceAt = sliceEdge;
                        slices++;
                    }

                    break;
                }

                hasContent |= piece.Bottom > piece.Top;
            }

            if (sliceAt is { } cut)
            {
                Append(start, cursor);
                placed?.Add(ReadPiece(cursor) with { Column = column, Bottom = cut });
                start = cursor;
                remainderTop = cut;
            }
            else
            {
                // A trailing margin cannot create a new column after the last box.
                var end = cursor == pieces.Count ? cursor : allowed;
                if (end == start)
                {
                    if (placed is null)
                    {
                        return null;
                    }

                    end = withoutLineLimits > start ? withoutLineLimits : cursor;
                    if (!hasContent)
                    {
                        end = cursor + 1;
                    }
                }

                Append(start, end);
                start = end;
                remainderTop = null;
            }

            column++;
        }

        return column;

        Piece ReadPiece(int index) => index == start && remainderTop is { } top ? pieces[index] with { Top = top } : pieces[index];

        void Append(int from, int to)
        {
            if (placed is not null)
            {
                for (var i = from; i < to; i++)
                {
                    placed.Add(ReadPiece(i) with { Column = column });
                }
            }
        }
    }

    private static bool TrySlice(Piece piece, double origin, double edge, out double cut)
    {
        cut = 0;
        if (piece.Limits is not { } limits)
        {
            if (edge > piece.Top && edge < piece.Bottom)
            {
                cut = edge;
                return true;
            }

            return false;
        }

        var candidate = Math.Min(edge, limits.ContentBottom - 1d / 1024);
        if (candidate <= limits.ContentTop)
        {
            return false;
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (start, end) in limits.Blocked)
            {
                if (candidate > start && candidate < end)
                {
                    candidate = start;
                    changed = true;
                }
            }
        }

        if (candidate <= limits.ContentTop || candidate <= piece.Top || candidate <= origin || candidate >= piece.Bottom)
        {
            return false;
        }

        cut = candidate;
        return true;
    }

    private static bool AllowsLineBreak(Piece first, Piece next)
    {
        if (next.Line == 0)
        {
            return true;
        }

        var continues = first.Box == next.Box && first.Line > 0;
        var before = continues ? next.Line - first.Line : next.Line;
        return before >= (continues ? Math.Max(next.Orphans, next.Widows) : next.Orphans)
            && next.LineCount - next.Line >= next.Widows;
    }
}
