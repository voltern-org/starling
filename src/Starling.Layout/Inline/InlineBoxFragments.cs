// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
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
    /// A line that holds only white space before a break contributes nothing.
    /// A box without text has one fragment where its content sits on its line.
    /// </summary>
    public static void Collect(InlineBox box, InlineBoxMetrics metrics, List<InlineBoxFragment> fragments)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(fragments);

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
            var first = clone || i == 0;
            var last = clone || i == lines.Count - 1;

            // CSS Text 3 §4.1.2: the collapsible space where a line breaks is
            // removed, so a fragment the box continues past ends at its last ink.
            var right = i == lines.Count - 1 || (lines[i + 1].Y == line.Y && lines[i + 1].ColumnIndex == line.ColumnIndex)
                ? line.Right : line.TrimmedRight;
            if (double.IsNegativeInfinity(right))
            {
                continue;
            }

            var left = line.Left - (first ? padding.Left + border.Left : 0);
            right += last ? padding.Right + border.Right : 0;
            var rect = new Rect(left, line.BaselineY - metrics.ContentAreaAscent - top, right - left, height);
            fragments.Add(new InlineBoxFragment(rect, first, last));
        }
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
    /// Appends the border box of each line fragment of <paramref name="box"/>
    /// as CSSOM View client rects count them, in the coordinates of
    /// <see cref="Collect"/>. Unlike the painted fragments, they also cover the
    /// atomic inline and replaced boxes inside: such a box widens the line
    /// fragment it sits on, or adds its own border box when no text shares its
    /// line.
    /// </summary>
    public static void CollectBorderBoxes(InlineBox box, InlineBoxMetrics metrics, List<Rect> rects)
    {
        ArgumentNullException.ThrowIfNull(rects);
        var lines = new List<InlineBoxFragment>();
        Collect(box, metrics, lines);
        var first = rects.Count;
        foreach (var line in lines)
        {
            rects.Add(line.BorderBox);
        }

        AddAtomicContent(box, rects, first);
    }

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

    /// <summary>One line's share of the box. <see cref="TrimmedRight"/> excludes
    /// collapsible white space at the end of the line.</summary>
    private record struct LineExtent(int ColumnIndex, double Y, double BaselineY, double Left, double Right, double TrimmedRight, int Order = 0);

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
        if (box is InlineBox { EmptyAnchor: { } anchor })
        {
            foreach (var fragment in anchor.Fragments)
            {
                AddToLine(lines, fragment, collapses: false);
            }
            if (box.Style?.Get(PropertyId.Display) is CssKeyword { Name: "ruby" })
            {
                // The anchor already accounts for the widest level.
                return;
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
                    CollectLineExtents(nested, lines);
                    break;
            }
        }
    }

    private static void AddToLine(List<LineExtent> lines, TextFragment fragment, bool collapses)
    {
        var right = fragment.X + fragment.Width;
        var trimmedRight = fragment.Text.Length == 0 || (collapses && WhiteSpaceMode.IsTrimmableSpace(fragment.Text)) ? double.NegativeInfinity : right;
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

        lines.Add(new LineExtent(fragment.ColumnIndex, fragment.Y, fragment.Y + fragment.Baseline, fragment.X, right, trimmedRight, fragment.VisualOrder));
    }

}
