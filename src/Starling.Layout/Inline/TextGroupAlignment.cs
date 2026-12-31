// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    // CSS Text 4 §7.6. A group needs the unused width of each line after
    // wrapping and before text-align. Keep the line data only when the
    // group can extend beyond one anonymous paragraph.
    private TextGroup? _textGroup;

    internal bool HasTextGroup => _textGroup is not null;

    internal IDisposable? OpenTextGroup(Box.Box parent)
    {
        if (parent.Children is [] or [AnonymousBlockBox] || GroupMode(parent.Style) is not (> 0 and var mode))
        {
            return null;
        }
        return _textGroup = new TextGroup(this, _textGroup, parent, mode);
    }

    internal bool DeferVerticalProjection(Box.Box box, double width, double height, FloatShapeAxes axes, bool fromBottom)
    {
        if (_textGroup is null || !_textGroup.Paragraphs.TryGetValue(box, out var pending))
        {
            return false;
        }
        pending.Projection = new Projection(width, height, axes, fromBottom);
        return true;
    }

    private static int GroupMode(ComputedStyle? style)
    {
        var mode = (style?.Get(PropertyId.TextGroupAlign) as CssKeyword)?.Name switch
        {
            "left" => 1,
            "right" => 2,
            "center" => 3,
            "start" => 4,
            "end" => 5,
            _ => 0,
        };
        return mode > 0 && style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" } ? mode + 8 : mode;
    }

    private readonly record struct GroupPadding(double Total, double Left)
    {
        internal static GroupPadding Resolve(int mode, Span<double> values)
        {
            values[0] = mode;
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.TryWritingMetrics(values, 2))
            {
                return new GroupPadding(values[0], values[1]);
            }
#endif
            var minimum = double.PositiveInfinity;
            foreach (var gap in values[1..])
            {
                minimum = Math.Min(minimum, gap);
            }
            var padding = double.IsFinite(minimum) ? Math.Max(0, minimum) : 0;
            var left = mode switch
            {
                2 or 10 or 12 or 5 => padding,
                3 or 11 => padding / 2,
                _ => 0,
            };
            return new GroupPadding(padding, left);
        }
    }

    private readonly record struct ParagraphAlignment(Dictionary<int, LineContents> Lines, List<LineSpan> Spans,
        bool?[]? Directions, bool Rtl, string Align, string LastAlign, bool Reorder, Dictionary<(TextBox, int), RubyColumn>? Ruby)
    {
        internal GroupPadding Padding(int mode)
        {
            var gaps = new double[Lines.Count + 1];
            WriteGaps(gaps, 1);
            return GroupPadding.Resolve(mode, gaps);
        }

        internal int WriteGaps(double[] gaps, int start)
        {
            foreach (var (index, line) in Lines)
            {
                gaps[start++] = Spans[index].Right - line.RightEdge;
            }
            return start;
        }
    }

    private readonly record struct Projection(double Width, double Height, FloatShapeAxes Axes, bool FromBottom);

    private sealed class PendingParagraph(ParagraphAlignment lines, ComputedStyle? firstLine,
        List<(TextBox Owner, int Index)>? fragments, List<AlignedItem> items)
    {
        internal ParagraphAlignment Lines { get; } = lines;
        internal Projection? Projection { get; set; }

        internal void Align(InlineLayout layout, Box.Box box, GroupPadding padding)
        {
            layout.AlignParagraph(Lines, padding);
            if (firstLine is not null)
            {
                box.FirstLine = layout.FirstLineGeometry(firstLine, fragments!, items);
            }
            if (Lines.Ruby is { } ruby)
            {
                PositionRuby(ruby);
            }
            if (Projection is { } vertical)
            {
                BlockLayout.ProjectVerticalLine(box, vertical.Width, vertical.Height, vertical.Axes, vertical.FromBottom);
            }
        }
    }

    private sealed class TextGroup(InlineLayout layout, TextGroup? previous, Box.Box root, int mode) : IDisposable
    {
        internal int Mode { get; } = mode;
        internal Dictionary<Box.Box, PendingParagraph> Paragraphs { get; } = new(ReferenceEqualityComparer.Instance);

        internal bool Contains(Box.Box container)
        {
            var block = container is AnonymousBlockBox ? container.Parent : container;
            while (block is not null && block != root)
            {
                if (!BlockLayout.IsBlockFlowWithoutFormattingContext(block))
                {
                    return false;
                }
                block = block.Parent;
            }
            return block == root;
        }

        internal void Add(Box.Box box, ParagraphAlignment paragraph, ComputedStyle? firstLine,
            List<(TextBox Owner, int Index)> fragments, List<AlignedItem> items)
        {
            // The fragment list returns to the layout pool before other blocks run.
            Paragraphs[box] = new PendingParagraph(paragraph, firstLine, firstLine is null ? null : [.. fragments], items);
        }

        public void Dispose()
        {
            layout._textGroup = previous;
            if (Paragraphs.Count == 0)
            {
                return;
            }
            var count = 1;
            foreach (var pending in Paragraphs.Values)
            {
                count += pending.Lines.Lines.Count;
            }
            var gaps = new double[count];
            var cursor = 1;
            foreach (var pending in Paragraphs.Values)
            {
                cursor = pending.Lines.WriteGaps(gaps, cursor);
            }
            var padding = GroupPadding.Resolve(Mode, gaps);
            foreach (var (box, pending) in Paragraphs)
            {
                pending.Align(layout, box, padding);
            }
        }
    }
}
