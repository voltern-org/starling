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
        internal bool Container { get; set; } = container;
        internal List<RubyCell> Cells { get; } = [];
        internal Dictionary<int, RubyCell>? Spaces { get; set; }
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

    private readonly record struct RubyPart(TextBox Owner, string Text, ShapedRun Shaped, double Left, double Width,
        bool Space, bool Ideograph, VerticalForm Form = VerticalForm.Sideways);

    private sealed class RubyCell(ComputedStyle? style, bool anonymous)
    {
        internal ComputedStyle? Style { get; } = style;
        internal bool Anonymous { get; } = anonymous;
        internal List<RubyPart> Parts { get; } = [];
        internal RubyMetrics Band { get; set; }
        internal double Width { get; set; }
        internal int Opportunities { get; private set; }
        internal List<RubyCell>? Bases { get; init; }
        internal List<(RubyColumn Column, double Left)>? Nested { get; set; }
        internal RubyPart? PendingSpace { get; set; }
        internal RubyPart? InitialSpace { get; set; }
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
            => previous.Space || next.Space || previous.Ideograph || next.Ideograph;

        internal void Append(RubyPart part)
        {
            if (Parts.Count > 0 && Distribute(Parts[^1], part))
            {
                Opportunities++;
            }
            Width += part.Width;
            Parts.Add(part);
        }

        internal void FlushSpace()
        {
            if (PendingSpace is { } space)
            {
                Append(space with { Left = Width });
                PendingSpace = null;
            }
        }

        internal bool HiddenBy(RubyCell? basis) => Style?.Get(PropertyId.Visibility) is CssKeyword { Name: "collapse" }
            || Source.Length > 0 && Source == basis?.Source;
    }

    private static string? RubyRole(LayoutBox child) => child is TextBox ? null : (child.Style?.Get(PropertyId.Display) as CssKeyword)?.Name;

    private static bool HasRubyAnnotations(LayoutBox box)
        => RubyRole(box) is "ruby" or "block ruby"
            && (box.Children.Exists(static child => RubyRole(child) is "ruby-text" or "ruby-text-container")
                || (box.Style?.Get(PropertyId.TextAlignLast) is CssKeyword { Name: "justify" }
                    || box.Style?.Get(PropertyId.TextAlignAll) is CssKeyword { Name: "justify" })
                && box.Children.Exists(static child => RubyRole(child) is "ruby-base" or "ruby-base-container"));

    private static bool IsRubyInternal(LayoutBox box)
        => RubyRole(box) is "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container";

    private static RubyRun AnonymousRuby(LayoutBox parent, ref int index)
    {
        // CSS Ruby 1 §2. Anonymous containers group consecutive internal
        // boxes and their intervening spaces, leaving real parents intact.
        var owner = new InlineBox(parent.Style, null) { Parent = parent };
        var end = index;
        for (var i = index + 1; i < parent.Children.Count; i++)
        {
            var next = parent.Children[i];
            if (IsRubyInternal(next))
            {
                end = i;
            }
            else if (next is not TextBox text || !text.Text.AsSpan().Trim(" \t\r\n\f").IsEmpty)
            {
                break;
            }
        }
        for (var i = index; i <= end; i++)
        {
            owner.Children.Add(parent.Children[i]);
        }
        index = end;
        return new RubyRun(owner);
    }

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
        for (var index = 0; index < owner.Children.Count; index++)
        {
            var child = owner.Children[index];
            if (InterLevelSpace(child))
            {
                if (index == 0 || index + 1 == owner.Children.Count)
                {
                    continue;
                }
                var previous = RubyRole(owner.Children[index - 1]);
                var next = RubyRole(owner.Children[index + 1]);
                switch (RubyMetrics.ClassifySpace(previous, next))
                {
                    case RubyMetrics.SpaceKind.InterBase:
                        AddSpace(child, segment.Bases);
                        break;
                    case RubyMetrics.SpaceKind.InterAnnotation:
                        AddSpace(child, segment.Levels[^1]);
                        break;
                    case RubyMetrics.SpaceKind.InterSegment:
                        // An inter-segment space forms its own anonymous
                        // base container. It cannot consume an annotation.
                        segments.Add(segment);
                        var space = new RubySegment(owner.Style);
                        Append(child, space.Bases, true);
                        segments.Add(space);
                        segment = new RubySegment(owner.Style);
                        break;
                    case RubyMetrics.SpaceKind.Inline when segment.Bases.Cells is [.., { Anonymous: true } prior]:
                        CollectRubyText(child, prior, containerWidth, origin);
                        break;
                }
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
                if (segment.Levels.Count != 0 || segment.Bases.Container
                    || role == "ruby-base-container" && segment.Bases.Cells.Count != 0)
                {
                    segments.Add(segment);
                    segment = new RubySegment(owner.Style);
                }
                if (role == "ruby-base-container")
                {
                    segment.Bases.Container = true;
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
        CollapseBaseSpaces(segments);
        foreach (var item in segments)
        {
            foreach (var cell in item.Bases.Cells)
            {
                TrimCellSpacing(cell);
            }
            foreach (var level in item.Levels)
            {
                foreach (var cell in level.Cells)
                {
                    TrimCellSpacing(cell);
                }
            }
        }
        return segments;

        void AppendContainer(LayoutBox box, RubyLevel level, string role)
        {
            if (box is InlineBox inline)
            {
                _ = ResolveInlineBoxMetrics(inline, containerWidth, null);
            }
            for (var index = 0; index < box.Children.Count; index++)
            {
                var item = box.Children[index];
                if (!InterLevelSpace(item))
                {
                    Append(item, level, RubyRole(item) == role);
                }
                else if (index > 0 && index + 1 < box.Children.Count
                    && RubyRole(box.Children[index - 1]) == role && RubyRole(box.Children[index + 1]) == role)
                {
                    AddSpace(item, level);
                }
                else if (index > 0 && index + 1 < box.Children.Count
                    && level.Cells is [.., { Anonymous: true } prior] && RubyRole(box.Children[index + 1]) != role)
                {
                    CollectRubyText(item, prior, containerWidth, origin);
                }
            }
        }

        void Append(LayoutBox box, RubyLevel level, bool explicitCell)
        {
            var cell = level.Cell(explicitCell ? box.Style : level.Style, !explicitCell);
            CollectRubyText(box, cell, containerWidth, origin);
            if (explicitCell)
            {
                RetainBlank(cell);
            }
        }

        void AddSpace(LayoutBox box, RubyLevel level)
        {
            var space = new RubyCell(box.Style, true);
            CollectRubyText(box, space, containerWidth, origin);
            RetainBlank(space);
            (level.Spaces ??= [])[level.Cells.Count] = space;
        }

        static void RetainBlank(RubyCell cell)
        {
            if (cell.Parts.Count == 0 && cell.Nested is null && cell.InitialSpace is { } blank)
            {
                cell.Append(blank);
                cell.Band = default;
            }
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

    private static void CollapseBaseSpaces(List<RubySegment> segments)
    {
        // Bases form one inline run. A trailing or leading collapsible
        // space between adjacent bases survives once, outside both cells,
        // so it does not displace either annotation.
        RubyCell? prior = null;
        foreach (var segment in segments)
        {
            var level = segment.Bases;
            for (var index = 0; index < level.Cells.Count; index++)
            {
                var cell = level.Cells[index];
                if (prior is not null && (prior.PendingSpace ?? cell.InitialSpace) is { } blank
                    && prior.Parts is not [.., { Space: true }] && cell.Parts is not [{ Space: true }, ..]
                    && level.Spaces?.ContainsKey(index) != true)
                {
                    var gap = new RubyCell(blank.Owner.Style, true);
                    gap.Append(blank);
                    (level.Spaces ??= []).Add(index, gap);
                }
                prior = cell;
            }
        }
    }

    private void CollectRubyText(LayoutBox box, RubyCell cell, double containerWidth, double origin)
    {
        if (box is not TextBox text)
        {
            var trailing = 0d;
            var decoration = 0d;
            if (box is InlineBox inline)
            {
                var metrics = ResolveInlineBoxMetrics(inline, containerWidth, null);
                cell.Width += metrics.Border.Left + metrics.Padding.Left + inline.Margin.Left;
                trailing = metrics.Border.Right + metrics.Padding.Right + inline.Margin.Right;
                decoration = metrics.Padding.Left + metrics.Padding.Right + metrics.Border.Left + metrics.Border.Right;
            }
            if (box is BlockBox or InlineBox && RubyRole(box) is "block" or "inline-block"
                && ResolveLength(box.Style, PropertyId.Width, containerWidth) is { } width)
            {
                if (box.Style?.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" })
                {
                    width = Math.Max(0, width - decoration);
                }
                cell.FlushSpace();
                if (box.Children.Count != 0)
                {
                    var contents = new RubyCell(box.Style, true);
                    foreach (var child in box.Children)
                    {
                        CollectRubyText(child, contents, width, origin + cell.Width);
                    }
                    var unit = new RubyColumn(contents, contents.Band, false, false)
                    {
                        Width = width,
                        TextAlignment = AtomicAlignment(contents, width),
                    };
                    (cell.Nested ??= []).Add((unit, cell.Width));
                    cell.Band = cell.Band.Include(contents.Band);
                    cell.AppendSource(contents.Source);
                }
                cell.Width += width + trailing;
                return;
            }
            if (HasRubyAnnotations(box))
            {
                cell.FlushSpace();
                var strut = FontBand(ResolveFontSize(box.Style), ResolveFontSpec(box.Style));
                foreach (var segment in PairRuby(box, containerWidth, origin + cell.Width))
                {
                    foreach (var column in RubyColumns(segment, strut))
                    {
                        (cell.Nested ??= []).Add((column, cell.Width));
                        cell.Width += column.Width;
                        cell.Band = cell.Band.Include(column.Extent);
                        cell.AppendSource(column.Basis?.Source ?? "");
                    }
                }
                cell.Width += trailing;
                return;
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
        content = ws.CollapseSpaces ? NormalizeWhitespace(content) : content.Replace('\n', ' ');
        if (content.Length == 0)
        {
            return;
        }
        cell.AppendSource(source);
        var size = ResolveFontSize(style);
        var font = ResolveFontSpec(style);
        var band = FontBand(size, font);
        cell.Band = cell.Band.Include(band);
        text.UprightAscent = _lineStates.Peek().VerticalLines ? band.Above : 0;
        text.ContentAreaAscent = _measurer.Baseline(size, font);
        text.ContentAreaHeight = _measurer.NormalLineHeight(size, font);
        var letter = ResolveSpacing(style, PropertyId.LetterSpacing, size);
        var word = ResolveSpacing(style, PropertyId.WordSpacing, size);
        if (_lineStates.Peek().VerticalLines && style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" })
        {
            // An orthogonal inline inside a ruby cell keeps the whole
            // horizontal run together, without text-combine compression.
            var shaped = _measurer.Shape(content, size, font).WithLetterSpacing(content, letter);
            cell.FlushSpace();
            cell.Append(new RubyPart(text, content, shaped, cell.Width, size, false, true, VerticalForm.Upright));
            if (shaped.Advance > size)
            {
                var extra = (shaped.Advance - size) / 2;
                cell.Band = cell.Band.Include(new RubyMetrics(band.Above + extra, band.Below + extra));
            }
            return;
        }
        var forms = _lineStates.Peek().VerticalLines
            ? VerticalForms(content, VerticalMode(style, new TextRun(content, style, text, false))) : null;

        // The default ruby justification opportunities are between CJK
        // characters and at spaces. Keep Latin and joining words shaped.
        var start = 0;
        for (var i = 0; i < content.Length;)
        {
            var form = forms?[i] ?? 0;
            if (form >= 2 || form == 1 && content[i] is not (' ' or '\t' or '\u00ad') && !ShapedRun.IsBidiControl(content[i]))
            {
                Add(start, i, false, false);
                cell.FlushSpace();
                Token item;
                if (form == 1)
                {
                    item = UprightUnit(content, ref i, size, font, letter);
                }
                else
                {
                    var combined = form == 2 ? content.Length : form - 2;
                    item = Compose(content.Substring(i, combined), size, font);
                    i += combined;
                }
                cell.Append(new RubyPart(text, item.Text, item.Shaped, cell.Width, item.Advance,
                    false, true, item.Form));
                start = i;
                continue;
            }
            var length = StringInfo.GetNextTextElementLength(content.AsSpan(i));
            Rune.DecodeFromUtf16(content.AsSpan(i), out var rune, out _);
            var space = rune.Value == '\t' || Rune.IsSeparator(rune);
            var ideograph = LineBreakRules.IsIdeographic(rune.Value);
            if (space || ideograph || rune.IsBmp && FullWidthPunctuation((char)rune.Value))
            {
                Add(start, i, false, false);
                Add(i, i + length, space, !space && ideograph);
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
            if (ws.CollapseSpaces && value == " ")
            {
                // Collapsing and trimming span the complete base or note,
                // including a text node split by an inline element.
                if (cell.Parts.Count != 0 || cell.Nested is not null)
                {
                    cell.PendingSpace ??= new RubyPart(text, value, shaped, 0, shaped.Advance + word, true, false);
                }
                else
                {
                    cell.InitialSpace ??= new RubyPart(text, value, shaped, 0, shaped.Advance + word, true, false);
                }
                return;
            }
            cell.FlushSpace();
            var advance = value == "\t"
                ? TabAdvance(origin + cell.Width, ResolveTabSize(style, size, _lineStates.Peek().ContainerStyle), size, font, UsesUprightGlyphs(style))
                : shaped.Advance + (space ? word : 0);
            cell.Append(new RubyPart(text, value, shaped, cell.Width, advance, space, ideograph));
        }
    }

    // CSS Text 4 §8.6: fullwidth punctuation inside a ruby cell collapses
    // against its neighbors just as it does at the base level of the line.
    private void TrimCellSpacing(RubyCell cell)
    {
        if (cell.Parts.Count == 0)
        {
            return;
        }
        var trim = new bool[cell.Parts.Count];
        for (var i = 0; i + 1 < cell.Parts.Count; i++)
        {
            if (!TryCodePoint(cell.Parts[i], last: true, out var left)
                || !TryCodePoint(cell.Parts[i + 1], last: false, out var right))
            {
                continue;
            }
            var flags = PunctuationPair(left, right, DotConvention(cell.Parts[i].Owner));
            if ((flags & Punctuation.TrimPrevious) != 0 && CanTrimPunctuation(cell.Parts[i]))
            {
                trim[i] = true;
            }
            if ((flags & Punctuation.TrimCurrent) != 0 && CanTrimPunctuation(cell.Parts[i + 1]))
            {
                trim[i + 1] = true;
            }
        }
        var shrunk = 0d;
        List<(double Left, double Delta)>? removed = null;
        for (var i = 0; i < cell.Parts.Count; i++)
        {
            var part = cell.Parts[i];
            var original = part.Left;
            if (shrunk != 0)
            {
                part = part with { Left = part.Left - shrunk };
            }
            if ((trim[i] || part.Owner.Style?.Get(PropertyId.TextSpacingTrim) is CssKeyword { Name: "trim-all" })
                && CanTrimPunctuation(part))
            {
                var size = ResolveFontSize(part.Owner.Style);
                var shaped = HalfWidthShape(part.Text, part.Width, size, ResolveFontSpec(part.Owner.Style),
                    ResolveSpacing(part.Owner.Style, PropertyId.LetterSpacing, size));
                if (shaped is not null && shaped.Advance < part.Width)
                {
                    var delta = part.Width - shaped.Advance;
                    part = part with { Shaped = shaped, Width = shaped.Advance };
                    (removed ??= []).Add((original, delta));
                    shrunk += delta;
                }
            }
            cell.Parts[i] = part;
        }
        if (shrunk == 0)
        {
            return;
        }
        cell.Width = Math.Max(0, cell.Width - shrunk);
        if (cell.Nested is not null)
        {
            for (var i = 0; i < cell.Nested.Count; i++)
            {
                var (column, left) = cell.Nested[i];
                var shift = 0d;
                foreach (var (trimmedLeft, delta) in removed!)
                {
                    if (trimmedLeft < left)
                    {
                        shift += delta;
                    }
                }
                if (shift != 0)
                {
                    cell.Nested[i] = (column, left - shift);
                }
            }
        }
    }

    private static bool TryCodePoint(RubyPart part, bool last, out int code)
    {
        if (part.Text.Length == 0)
        {
            code = 0;
            return false;
        }
        Rune rune;
        if (last)
        {
            Rune.DecodeLastFromUtf16(part.Text.AsSpan(), out rune, out _);
        }
        else
        {
            Rune.DecodeFromUtf16(part.Text.AsSpan(), out rune, out _);
        }
        code = rune.Value;
        return true;
    }

    private static bool CanTrimPunctuation(RubyPart part)
        => part.Text.Length == 1 && part.Text[0] != '\u3000' && FullWidthPunctuation(part.Text[0])
            && part.Owner.Style?.Get(PropertyId.TextSpacingTrim) is not CssKeyword { Name: "space-all" };

    // The fixed-width child participates in ruby alignment as one unit.
    // Its own content is aligned within its content box first.
    private static (double Start, double Gap) AtomicAlignment(RubyCell cell, double width)
    {
        var last = cell.Style?.Get(PropertyId.TextAlignLast) as CssKeyword;
        var align = last is null or { Name: "auto" }
            ? cell.Style?.Get(PropertyId.TextAlignAll) as CssKeyword : last;
        var rtl = cell.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        return align?.Name switch
        {
            "center" => RubyMetrics.Align(width, cell.Width, 1, align),
            "justify" when last?.Name == "justify" && cell.Opportunities > 0
                => RubyMetrics.Align(width, cell.Width, cell.Opportunities + 1, align),
            "end" => (width - cell.Width, 0),
            "right" when !rtl => (width - cell.Width, 0),
            "left" when rtl => (width - cell.Width, 0),
            _ => default,
        };
    }
}
