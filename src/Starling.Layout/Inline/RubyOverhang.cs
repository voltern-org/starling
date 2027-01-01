// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private (double Before, double After, double Tab) RubyOverhang(RubyColumn column, List<InlineRun> runs,
        int index, bool atStart, bool atEnd, double cursor)
    {
        if (column.Basis is not { } basis || column.Width <= basis.Width || !atStart && !atEnd)
        {
            return default;
        }
        var auto = 0d;
        foreach (var (note, _) in column.Annotations)
        {
            if (note.Width > basis.Width && note.Style?.Get(PropertyId.RubyOverhang) is not CssKeyword { Name: "spaces" })
            {
                // CSS Ruby 1 §5.4 permits up to half a full character
                // in the annotation's font to hang over adjacent text.
                auto = Math.Max(auto, (note.Band.Above + note.Band.Below) / 2);
            }
        }

        var leading = atStart && cursor > LineLeft ? RubySpace(runs, index, -1, cursor, auto, out _, out _) : 0;
        leading = Math.Clamp(leading, 0, Math.Max(0, cursor - LineLeft));
        var line = _lineStates.Peek();
        if (line.RubyClearance.Line == line.Lines.Count)
        {
            leading = Math.Min(leading, Math.Max(0, cursor - line.RubyClearance.End));
        }
        var tab = false;
        var glyph = 0d;
        var trailing = atEnd ? RubySpace(runs, index, 1, cursor + column.Width, auto, out tab, out glyph) : 0;
        var (before, after) = RubyMetrics.Overhang(column.Width, basis.Width, leading, trailing,
            basis.Style?.Get(PropertyId.RubyAlign) is CssKeyword { Name: "start" });
        return (before, after, tab ? Math.Max(0, after - glyph) : 0);
    }

    private double RubySpace(List<InlineRun> runs, int index, int step, double cursor, double automatic,
        out bool tab, out double glyph)
    {
        tab = false;
        glyph = 0;
        double available = 0;
        var collapsed = false;
        for (var i = index + step; (uint)i < runs.Count; i += step)
        {
            if (runs[i] is InlineBoxEdgeRun or OutOfFlowRun)
            {
                continue;
            }
            if (runs[i] is not TextRun run)
            {
                break;
            }
            var style = run.Style;
            var size = ResolveFontSize(style);
            var font = ResolveFontSpec(style);
            var whitespace = WhiteSpaceMode.Resolve(style);
            var previous = run.Owner.Fragments.Count;
            // Measure the text as laid out: collapsing modes can remove a
            // segment break next to East Asian text instead of keeping a space.
            var source = whitespace.DiscardSpaces ? DiscardWhitespace(run.Text) : run.Text;
            var text = TextTransforms.ApplyToRun(source, style, run.Owner, keepLength: false, sourceOffset: run.SourceOffset);
            if (whitespace.CollapseSpaces && !whitespace.PreserveNewlines)
            {
                text = NormalizeWhitespace(text);
            }
            var content = text.AsSpan();
            while (!content.IsEmpty)
            {
                Rune next;
                int used;
                if (step > 0)
                {
                    Rune.DecodeFromUtf16(content, out next, out used);
                    content = content[used..];
                }
                else
                {
                    Rune.DecodeLastFromUtf16(content, out next, out used);
                    content = content[..^used];
                }
                if (next.Value is 0x2028 or 0x2029 || next.Value is '\r' or '\n' && whitespace.PreserveNewlines)
                {
                    return available;
                }
                if (next.Value is '\r' or '\n' or '\t' or ' ' && !whitespace.PreserveSpaces)
                {
                    // Only one space survives a collapsed sequence, even
                    // when that sequence crosses several inline boundaries.
                    if (!collapsed && !whitespace.DiscardSpaces)
                    {
                        available += _measurer.MeasureWidth(" ", size, font)
                            + ResolveSpacing(style, PropertyId.WordSpacing, size)
                            + ResolveSpacing(style, PropertyId.LetterSpacing, size);
                    }
                    collapsed = true;
                    continue;
                }
                collapsed = false;
                if (next.Value == '\t')
                {
                    tab = true;
                    if (step < 0)
                    {
                        while (previous > 0 && run.Owner.Fragments[previous - 1].Text != "\t")
                        {
                            previous--;
                        }
                        if (previous > 0)
                        {
                            available += run.Owner.Fragments[--previous].Width;
                        }
                    }
                    else
                    {
                        var interval = ResolveTabSize(style, size, _lineStates.Peek().ContainerStyle);
                        available += TabAdvance(cursor + available, interval, size, font, UsesUprightGlyphs(style));
                    }
                    continue;
                }
                if (Rune.IsSeparator(next))
                {
                    available += _measurer.MeasureWidth(next.ToString(), size, font);
                    continue;
                }
                if (next.IsBmp && FullWidthPunctuation((char)next.Value))
                {
                    var flags = PunctuationPair(-1, next.Value, DotConvention(run.Owner));
                    var side = step < 0 ? Punctuation.Closing : Punctuation.Opening;
                    var fraction = (flags & side) != 0 ? .5 : (flags & Punctuation.Middle) != 0 ? .25 : 0;
                    var width = _measurer.MeasureWidth(next.ToString(), size, font);
                    // CSS Ruby 1 §5.1 measures the blank part against the
                    // full-width advance, even when the resolved face uses a
                    // proportional glyph for the character.
                    var fullwidth = Math.Max(width, size);
                    // A half-width alternate no longer has the blank
                    // half of the full-width glyph available for overlap.
                    glyph = fraction == .5 && width <= size * .55 ? 0 : fullwidth * fraction;
                    return available + glyph;
                }
                if (automatic > 0 && Rune.IsLetterOrDigit(next))
                {
                    glyph = Math.Min(automatic, _measurer.MeasureWidth(next.ToString(), size, font) / 2);
                }
                return available + glyph;
            }
        }
        return available;
    }
}
