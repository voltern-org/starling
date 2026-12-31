// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private sealed record RubyRun(LayoutBox Container) : InlineRun;

    private sealed class RubySegment(ComputedStyle? style)
    {
        internal RubyLevel Bases { get; } = new(style, false);
        internal List<RubyLevel> Levels { get; } = [];
    }

    private sealed class RubyLevel(ComputedStyle? style, bool container)
    {
        internal ComputedStyle? Style { get; } = style;
        internal bool Container { get; } = container;
        internal List<RubyCell> Cells { get; } = [];
        internal bool Spanning => Container && Cells is [{ Anonymous: true }];

        internal RubyCell Cell(ComputedStyle? cellStyle, bool anonymous)
        {
            if (anonymous && Cells.Count > 0 && Cells[^1].Anonymous)
            {
                return Cells[^1];
            }
            var cell = new RubyCell(cellStyle, anonymous);
            Cells.Add(cell);
            return cell;
        }
    }

    private readonly record struct RubyPart(TextBox Owner, string Text, ShapedRun Shaped, double Left, double Width, bool Space, bool Ideograph);

    private sealed class RubyCell(ComputedStyle? style, bool anonymous)
    {
        internal ComputedStyle? Style { get; } = style;
        internal bool Anonymous { get; } = anonymous;
        internal List<RubyPart> Parts { get; } = [];
        internal RubyMetrics Band { get; set; }
        internal double Width { get; set; }
        internal int Opportunities { get; private set; }
        private string _text = "";
        private StringBuilder? _joined;

        internal string Source => _joined?.ToString() ?? _text;

        internal void AppendSource(string source)
        {
            if (_text.Length == 0)
            {
                _text = source;
            }
            else
            {
                (_joined ??= new StringBuilder(_text)).Append(source);
            }
        }

        internal static bool Distribute(RubyPart previous, RubyPart next)
            => !next.Space && (previous.Space || previous.Ideograph || next.Ideograph);

        internal void Append(RubyPart part)
        {
            if (Parts.Count > 0 && Distribute(Parts[^1], part))
            {
                Opportunities++;
            }
            Width += part.Width;
            Parts.Add(part);
        }

        internal bool HiddenBy(RubyCell? basis) => Style?.Get(PropertyId.Visibility) is CssKeyword { Name: "collapse" }
            || Source.Length > 0 && Source == basis?.Source;
    }

    private static string? RubyRole(LayoutBox child) => child is TextBox ? null : (child.Style?.Get(PropertyId.Display) as CssKeyword)?.Name;

    private static bool HasRubyAnnotations(LayoutBox box)
        => RubyRole(box) is "ruby" or "block ruby"
            && box.Children.Exists(static child => RubyRole(child) is "ruby-text" or "ruby-text-container");

    private static bool IsIntraRubySpace(LayoutBox parent, int index, string text)
        => index > 0 && index + 1 < parent.Children.Count
            && text.AsSpan().Trim(" \t\r\n\f").IsEmpty
            && RubyRole(parent.Children[index - 1]) is "ruby-base" or "ruby-text"
            && RubyRole(parent.Children[index + 1]) is "ruby-base" or "ruby-text";

    // CSS Ruby 1 §§2–3. Keep the anonymous containers local to layout.
    // The box tree and CSSOM retain the element's actual display role.
    private List<RubySegment> PairRuby(LayoutBox owner, double containerWidth, double origin)
    {
        var segments = new List<RubySegment>();
        var segment = new RubySegment(owner.Style);
        foreach (var child in owner.Children)
        {
            if (InterLevelSpace(child))
            {
                continue;
            }
            var role = RubyRole(child);
            if (role == "ruby-text-container")
            {
                var level = new RubyLevel(child.Style, true);
                segment.Levels.Add(level);
                AppendContainer(child, level, "ruby-text");
            }
            else if (role == "ruby-text")
            {
                if (segment.Levels.Count == 0 || segment.Levels[^1].Container)
                {
                    segment.Levels.Add(new RubyLevel(owner.Style, false));
                }
                Append(child, segment.Levels[^1], true);
            }
            else
            {
                if (segment.Levels.Count != 0 || role == "ruby-base-container" && segment.Bases.Cells.Count != 0)
                {
                    segments.Add(segment);
                    segment = new RubySegment(owner.Style);
                }
                if (role == "ruby-base-container")
                {
                    AppendContainer(child, segment.Bases, "ruby-base");
                }
                else
                {
                    Append(child, segment.Bases, role == "ruby-base");
                }
            }
        }

        if (segment.Bases.Cells.Count != 0 || segment.Levels.Count != 0)
        {
            segments.Add(segment);
        }
        return segments;

        void AppendContainer(LayoutBox box, RubyLevel level, string role)
        {
            if (box is InlineBox inline)
            {
                _ = ResolveInlineBoxMetrics(inline, containerWidth, null);
            }
            foreach (var item in box.Children)
            {
                if (!InterLevelSpace(item))
                {
                    Append(item, level, RubyRole(item) == role);
                }
            }
        }

        void Append(LayoutBox box, RubyLevel level, bool explicitCell)
        {
            var cell = level.Cell(explicitCell ? box.Style : level.Style, !explicitCell);
            CollectRubyText(box, cell, containerWidth, origin);
        }

        static bool InterLevelSpace(LayoutBox box)
        {
            if (box is not TextBox text || !text.Text.AsSpan().Trim(" \t\r\n\f").IsEmpty)
            {
                return false;
            }
            text.Fragments.Clear();
            return true;
        }
    }

    private void CollectRubyText(LayoutBox box, RubyCell cell, double containerWidth, double origin)
    {
        if (box is not TextBox text)
        {
            var trailing = 0d;
            if (box is InlineBox inline)
            {
                var metrics = ResolveInlineBoxMetrics(inline, containerWidth, null);
                cell.Width += metrics.Border.Left + metrics.Padding.Left + inline.Margin.Left;
                trailing = metrics.Border.Right + metrics.Padding.Right + inline.Margin.Right;
            }
            if (box.Children.Count == 0 && box is BlockBox or InlineBox && RubyRole(box) is "block" or "inline-block")
            {
                cell.Width += ResolveLength(box.Style, PropertyId.Width, containerWidth) ?? 0;
            }
            foreach (var child in box.Children)
            {
                CollectRubyText(child, cell, containerWidth, origin);
            }
            cell.Width += trailing;
            return;
        }

        text.Fragments.Clear();
        text.FirstLetter = null;
        text.FirstLineFragments = 0;
        text.FirstLineStyle = null;
        var style = text.Style;
        var ws = WhiteSpaceMode.Resolve(style);
        var source = ws.DiscardSpaces ? DiscardWhitespace(text.Text) : text.Text;
        var content = TextTransforms.ApplyToRun(source, style, text, keepLength: false);
        content = ws.CollapseSpaces ? NormalizeWhitespace(content).Trim(' ') : content.Replace('\n', ' ');
        if (content.Length == 0)
        {
            return;
        }
        cell.AppendSource(source);
        var size = ResolveFontSize(style);
        var font = ResolveFontSpec(style);
        cell.Band = cell.Band.Include(FontBand(size, font));
        text.ContentAreaAscent = _measurer.Baseline(size, font);
        text.ContentAreaHeight = _measurer.NormalLineHeight(size, font);
        var letter = ResolveSpacing(style, PropertyId.LetterSpacing, size);
        var word = ResolveSpacing(style, PropertyId.WordSpacing, size);

        // The default ruby justification opportunities are between CJK
        // characters and at spaces. Keep Latin and joining words shaped.
        var start = 0;
        for (var i = 0; i < content.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(content.AsSpan(i));
            Rune.DecodeFromUtf16(content.AsSpan(i), out var rune, out _);
            var space = rune.Value == '\t' || Rune.IsSeparator(rune);
            if (space || LineBreakRules.IsIdeographic(rune.Value))
            {
                Add(start, i, false, false);
                Add(i, i + length, space, !space);
                start = i + length;
            }
            i += length;
        }
        Add(start, content.Length, false, false);

        void Add(int from, int to, bool space, bool ideograph)
        {
            if (to <= from)
            {
                return;
            }
            var value = content[from..to];
            var shaped = _measurer.Shape(value, size, font).WithLetterSpacing(value, letter);
            var advance = value == "\t"
                ? TabAdvance(origin + cell.Width, ResolveTabSize(style, size, _lineStates.Peek().ContainerStyle), size, font)
                : shaped.Advance + (space ? word : 0);
            cell.Append(new RubyPart(text, value, shaped, cell.Width, advance, space, ideograph));
        }
    }
}
