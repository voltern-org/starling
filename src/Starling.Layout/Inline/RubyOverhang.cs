// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private (double Before, double After) RubyOverhang(RubyColumn column, List<InlineRun> runs,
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

        var leading = atStart && cursor > LineLeft ? RubySpace(runs, index, -1, cursor, auto) : 0;
        var trailing = atEnd ? RubySpace(runs, index, 1, cursor + column.Width, auto) : 0;
        return RubyMetrics.Overhang(column.Width, basis.Width, leading, trailing,
            basis.Style?.Get(PropertyId.RubyAlign) is CssKeyword { Name: "start" });
    }

    private double RubySpace(List<InlineRun> runs, int index, int step, double cursor, double automatic)
    {
        double available = 0;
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
            var preserve = WhiteSpaceMode.Resolve(style).PreserveSpaces;
            var content = run.Text.AsSpan();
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
                if (next.Value is '\r' or '\n' or '\t' or ' ' && !preserve)
                {
                    return available;
                }
                if (next.Value == '\t')
                {
                    var interval = ResolveTabSize(style, size, _lineStates.Peek().ContainerStyle);
                    available += step < 0 ? interval : TabAdvance(cursor + available, interval, size, font);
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
                    return available + _measurer.MeasureWidth(next.ToString(), size, font) * fraction;
                }
                if (automatic > 0 && Rune.IsLetterOrDigit(next))
                {
                    available += Math.Min(automatic, _measurer.MeasureWidth(next.ToString(), size, font) / 2);
                }
                return available;
            }
        }
        return available;
    }
}
