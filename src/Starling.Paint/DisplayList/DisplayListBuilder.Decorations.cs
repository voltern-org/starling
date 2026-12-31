// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Inline;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    private Dictionary<(Box Owner, ComputedStyle Style), DecorationInsets>? _decorationInsets;

    private static UnderlinePosition PositionFor(Box owner, TextBox text, ComputedStyle style)
    {
        var position = style.Get(PropertyId.TextUnderlinePosition);
        var vertical = style.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-lr" or "vertical-rl" }
            && style.Get(PropertyId.TextOrientation) is not CssKeyword { Name: "sideways" };
        if (!vertical)
        {
            return position is CssValueList { Values: [CssKeyword first, _] } ? Horizontal(first) : Horizontal(position);
        }

        var side = position is CssValueList { Values: [_, CssKeyword keyword] } ? keyword : position;
        if (side is CssKeyword { Name: "left" or "right" } direction)
        {
            return direction.Name == "right" ? UnderlinePosition.Over : UnderlinePosition.Under;
        }

        var element = owner.Element ?? text.TextNode?.ParentElement;
        for (var box = owner.Parent; element is null && box is not null; box = box.Parent)
        {
            element = box.Element;
        }
        var language = TextTransforms.PrimaryLanguage(element);
        return language.Equals("ja", StringComparison.OrdinalIgnoreCase) || language.Equals("ko", StringComparison.OrdinalIgnoreCase)
            || language.Equals("mn", StringComparison.OrdinalIgnoreCase)
            ? UnderlinePosition.Over : UnderlinePosition.Under;

        static UnderlinePosition Horizontal(CssValue value) => value switch
        {
            CssKeyword { Name: "under" } => UnderlinePosition.Under,
            CssKeyword { Name: "from-font" } => UnderlinePosition.FromFont,
            _ => UnderlinePosition.Auto,
        };
    }

    private DecorationInsets? Insets(Box owner, ComputedStyle style, double fontSize)
    {
        var value = style.Get(PropertyId.TextDecorationInset);
        if (value is CssLength { Value: 0 } or CssNumber { Value: 0 } or CssPercentage { Value: 0 })
        {
            return null;
        }

        _decorationInsets ??= [];
        if (!_decorationInsets.TryGetValue((owner, style), out var insets))
        {
            insets = new DecorationInsets(owner, style, value, fontSize);
            _decorationInsets.Add((owner, style), insets);
        }
        return insets;
    }

    // CSS Text Decoration 4 §2.9.1. A bidi run or a descendant's text
    // fragment can split a line in paint without introducing a new inset.
    private sealed class DecorationInsets
    {
        private sealed class Line(double low, double high)
        {
            public double Low = low;
            public double High = high;
            public double From;
            public double To;
        }

        private readonly Dictionary<(bool Sideways, double Baseline), Line> _lines = [];
        public double Extension { get; }

        internal DecorationInsets(Box owner, ComputedStyle style, CssValue value, double fontSize)
        {
            var order = new List<Line>();
            Collect(owner, order);
            var (start, end) = value is CssValueList { Values: [var first, var last] } ? (first, last) : (value, value);
            var clone = style.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" };
            var reverse = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
            var edges = 0d;
            if (owner is InlineBox { Metrics: { } metrics })
            {
                edges = style.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" }
                    ? metrics.Padding.Vertical + metrics.Border.Vertical
                    : metrics.Padding.Horizontal + metrics.Border.Horizontal;
            }
            var total = 0d;
            foreach (var line in order)
            {
                total += line.High - line.Low;
            }

            var before = 0d;
            foreach (var line in order)
            {
                var width = line.High - line.Low;
                var basis = (clone ? width : total) + edges;
                var after = ReferenceEquals(line, order[^1]) ? 0 : Math.Max(0, total - before - width);
                Trim(line, clone ? 0 : before, clone ? 0 : after, Resolve(start, basis), Resolve(end, basis), reverse);
                Extension = Math.Max(Extension, Math.Max(line.Low - line.From, line.To - line.High));
                before += width;
            }

            double Resolve(CssValue inset, double basis)
                => inset is CssKeyword { Name: "auto" } ? Math.Max(1, fontSize / 8)
                    : BlockLayout.ResolveLength(inset, basis, null, allowAuto: false) ?? 0;
        }

        private void Collect(Box box, List<Line> order)
        {
            if (box is TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    if (Spacer(fragment))
                    {
                        continue;
                    }
                    var low = fragment.Sideways ? fragment.Y : fragment.X;
                    var high = low + (fragment.Sideways ? fragment.Height : fragment.Width);
                    var key = DecorationLineKey(fragment);
                    if (!_lines.TryGetValue(key, out var line))
                    {
                        line = new Line(low, high);
                        _lines.Add(key, line);
                        order.Add(line);
                    }
                    else
                    {
                        line.Low = Math.Min(line.Low, low);
                        line.High = Math.Max(line.High, high);
                    }
                }
                return;
            }

            foreach (var child in box.Children)
            {
                if (child is TextBox || child is InlineBox && child.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline" }
                    && !BlockLayout.IsOutOfFlow(child.Style))
                {
                    Collect(child, order);
                }
            }
        }

        private static void Trim(Line line, double before, double after, double start, double end, bool reverse)
        {
#if STARLING_BLOOD_ENGINE
            Span<double> values = [line.Low, line.High, before, after, start, end];
            if (Starling.Codecs.BloodNative.TryCssDecorationMetrics(values, reverse ? 1 : 0))
            {
                line.From = values[0];
                line.To = values[1];
                return;
            }
#endif
            var first = before == 0 ? start : Math.Max(0, start - before);
            var last = after == 0 ? end : Math.Max(0, end - after);
            line.From = line.Low + (reverse ? last : first);
            line.To = line.High - (reverse ? first : last);
        }

        internal (double Offset, double Width) Segment(TextFragment source)
        {
            var width = source.Sideways ? source.Height : source.Width;
            if (!_lines.TryGetValue(DecorationLineKey(source), out var line))
            {
                return (0, width);
            }
            var low = source.Sideways ? source.Y : source.X;
            var high = low + width;
            var from = low == line.Low ? line.From : Math.Max(low, line.From);
            var to = high == line.High ? line.To : Math.Min(high, line.To);
            return (from - low, to - from);
        }
    }

    private static TextDecorationLines SkippedLines(CssValue skip) => skip switch
    {
        CssKeyword { Name: "skip-underline" } => TextDecorationLines.Underline,
        CssKeyword { Name: "skip-overline" } => TextDecorationLines.Overline,
        CssKeyword { Name: "skip-line-through" } => TextDecorationLines.LineThrough,
        CssKeyword { Name: "skip-all" } => TextDecorationLines.Underline | TextDecorationLines.Overline | TextDecorationLines.LineThrough,
        CssValueList { Values: [var first, var second] } => SkippedLines(first) | SkippedLines(second),
        _ => TextDecorationLines.None,
    };
}
