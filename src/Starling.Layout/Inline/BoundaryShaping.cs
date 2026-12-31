// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    // CSS Text 3 §7.3. Shape one word across compatible inline boundaries,
    // then give each text box its own slice for paint and hit testing.
    private void ShapeAcrossBoundaries(List<InlineRun> runs, ComputedStyle? container, double width)
    {
        TextRun? previous = null;
        List<WordPart>? word = null;
        var rtl = container?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        foreach (var run in runs)
        {
            if (run is InlineBoxEdgeRun edge && previous is not null && !BreaksShaping(edge, width))
            {
                continue;
            }
            if (run is not TextRun text || text.Owner.IsControlValue || text.Owner.IsPlaceholder || text.Text.Length == 0)
            {
                previous = null;
                continue;
            }

            if (previous is not null && !SeparatesShapes(previous.Text[^1]) && !SeparatesShapes(text.Text[0])
                && WordEdge(previous, container, leading: false) is { } left
                && WordEdge(text, container, leading: true) is { } right
                && CanShapeTogether(left, right))
            {
                word ??= [];
                if (word.Count == 0 || !word[^1].SameToken(left))
                {
                    ShapeWord(word, rtl);
                    word.Clear();
                    word.Add(left);
                }
                // The actual neighboring letters supply joining context.
                // Keep the explicit controls in the original fragment text.
                if (left.Token.Text[^1] == '\u200d')
                {
                    word[^1] = word[^1] with { SkipEnd = 1 };
                }
                word.Add(right.Token.Text[0] == '\u200d' ? right with { SkipStart = 1 } : right);
            }
            else if (word is { Count: > 0 })
            {
                ShapeWord(word, rtl, followingSpace: previous is not null && text.Text[0] == ' ' && text.Text.Length > 1);
                word.Clear();
            }
            previous = text;
        }

        if (word is not null)
        {
            ShapeWord(word, rtl);
        }
    }

    private static bool SeparatesShapes(char value) => char.IsWhiteSpace(value) || value == '\u200c';

    private static bool CanShapeTogether(WordPart left, WordPart right)
    {
        var before = left.Token.Text.AsSpan();
        var after = right.Token.Text.AsSpan();
        if (before[^1] != '\u200d' && after[0] != '\u200d' && left.SameFont(right))
        {
            return true;
        }
        var start = CursiveJoining.Of(before.TrimEnd('\u200d'));
        return start.IsCursive && start.ConnectsTo(CursiveJoining.Of(after.TrimStart('\u200d')));
    }

    private bool BreaksShaping(InlineBoxEdgeRun edge, double width)
    {
        var style = edge.FirstLine ?? edge.Box.Style;
        if (style is null)
        {
            return false;
        }
        if (style.Get(PropertyId.VerticalAlign) is not CssKeyword { Name: "baseline" }
            || style.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "isolate" or "isolate-override" or "plaintext" })
        {
            return true;
        }
        var basis = Block.IntrinsicSizes.PercentageBasis(width);
        return ResolveLength(style, edge.Begin ? PropertyId.MarginLeft : PropertyId.MarginRight, basis) is not (null or 0)
            || ResolveLength(style, edge.Begin ? PropertyId.PaddingLeft : PropertyId.PaddingRight, basis) is not (null or 0)
            || (edge.Begin ? ResolveBorderWidth(style, PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle)
                : ResolveBorderWidth(style, PropertyId.BorderRightWidth, PropertyId.BorderRightStyle)) != 0;
    }

    private readonly record struct WordPart(TextRun Run, ComputedStyle? Style, Token[][] Segments, int Segment, int Index,
        FontSpec Font, double FontSize, double Spacing, int SkipStart = 0, int SkipEnd = 0)
    {
        public Token Token => Segments[Segment][Index];
        public ReadOnlySpan<char> Content => Token.Text.AsSpan()[SkipStart..^SkipEnd];

        public bool SameFont(WordPart other) => FontSize == other.FontSize && Spacing == other.Spacing && Font == other.Font;

        public bool SameToken(WordPart other)
            => ReferenceEquals(Run, other.Run) && Segment == other.Segment && Index == other.Index;

        public void SetShape(ShapedRun shape)
        {
            // Cached tokens are independent of neighboring boxes. Keep the
            // joined word local to this pass through the inline subtree.
            var joined = Run.Joined ??= new RunTokens(Run.Text, Style, [.. Segments]);
            if (ReferenceEquals(joined.Segments[Segment], Segments[Segment]))
            {
                joined.Segments[Segment] = [.. Segments[Segment]];
            }
            joined.Segments[Segment][Index] = Token with { Shaped = shape, Advance = shape.Advance };
        }
    }

    private WordPart? WordEdge(TextRun run, ComputedStyle? container, bool leading)
    {
        var style = (!run.IsFirstLetter ? run.Owner.FirstLineStyle : null) ?? run.Style ?? container;
        var font = ResolveFontSpec(style);
        var size = ResolveFontSize(style);
        var spacing = ResolveSpacing(style, PropertyId.LetterSpacing, size);
        var segments = SegmentTokens(run, style, WhiteSpaceMode.Resolve(style), spacing, size, font,
            LineBreakRules.CharacterWrappingFor(style), container);
        var segment = leading ? 0 : segments.Length - 1;
        if (segments.Length == 0 || segments[segment].Length == 0)
        {
            return null;
        }
        var index = leading ? 0 : segments[segment].Length - 1;
        return segments[segment][index].IsSpace ? null : new WordPart(run, style, segments, segment, index, font, size, spacing);
    }

    private void ShapeWord(List<WordPart> parts, bool rtl, bool followingSpace = false)
    {
        if (parts.Count < 2)
        {
            return;
        }
        // Preserve kerning against the next space as in Tokenize. The
        // space itself still uses its independent, collapsible advance.
        var last = parts[^1];
        var tokens = last.Segments[last.Segment];
        var next = last.Index + 1;
        var space = !rtl && (next < tokens.Length ? next + 1 < tokens.Length && tokens[next].Text == " " : followingSpace);
        for (var start = 0; start < parts.Count;)
        {
            var end = start + 1;
            while (end < parts.Count && parts[start].SameFont(parts[end]))
            {
                end++;
            }
            ShapeRange(parts, start, end, rtl, space && end == parts.Count);
            start = end;
        }
    }

    // A cursive word can cross a font change. Shape each font's pieces
    // with one neighboring piece on either side, then discard the context.
    private void ShapeRange(List<WordPart> parts, int start, int end, bool rtl, bool space)
    {
        var first = parts[start];
        var from = Math.Max(0, start - 1);
        var to = Math.Min(parts.Count, end + 1);
        Span<int> offsets = to - from <= 16 ? stackalloc int[to - from + 1] : new int[to - from + 1];
        offsets[0] = 0;
        for (var i = from; i < to; i++)
        {
            offsets[i - from + 1] = offsets[i - from] + parts[i].Content.Length;
        }
        var word = string.Create(offsets[^1] + (space ? 1 : 0), (parts, from, to), static (target, range) =>
        {
            for (var i = range.from; i < range.to; i++)
            {
                var text = range.parts[i].Content;
                text.CopyTo(target);
                target = target[text.Length..];
            }
            if (!target.IsEmpty)
            {
                target[0] = ' ';
            }
        });
        var shaped = _measurer.Shape(word, first.FontSize, first.Font).WithLetterSpacing(word, first.Spacing);
        // Tokenize shapes a complex word in isolation when it cannot
        // safely slice the entire segment at spaces.
        if (space && !shaped.GlyphsInSourceOrder)
        {
            word = word[..^1];
            shaped = _measurer.Shape(word, first.FontSize, first.Font).WithLetterSpacing(word, first.Spacing);
        }
        if (shaped.SourceIndices is { } sources)
        {
            if (!MapClusters(sources, offsets, rtl && sources.Length > 1 && sources[0] > sources[^1]))
            {
                return;
            }
        }
        else if (!shaped.GlyphsInSourceOrder || shaped.Glyphs.Length != offsets[^1])
        {
            return;
        }

        for (var i = start; i < end; i++)
        {
            var a = offsets[i - from];
            var b = offsets[i - from + 1];
            parts[i].SetShape(shaped.SliceWithinWord(Math.Min(a, b), Math.Max(a, b), parts[i].Token.Text));
        }
    }

    private static bool MapClusters(ReadOnlySpan<int> sources, Span<int> offsets, bool reverse)
    {
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.MapShapeBreaks(sources, offsets, reverse) is { } result)
        {
            return result;
        }
#endif
        var glyph = 0;
        var previous = 0;
        for (var i = 0; i < offsets.Length; i++)
        {
            var end = offsets[i];
            while (glyph < sources.Length)
            {
                var source = sources[reverse ? sources.Length - 1 - glyph : glyph];
                if (source >= end)
                {
                    break;
                }
                if (source < previous)
                {
                    return false;
                }
                glyph++;
            }
            offsets[i] = reverse ? sources.Length - glyph : glyph;
            previous = end;
        }
        return glyph == sources.Length;
    }
}
