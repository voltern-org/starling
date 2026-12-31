// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    [Flags]
    private enum Hanging
    {
        None = 0,
        First = 1,
        Last = 2,
        AllowEnd = 4,
        ForceEnd = 8,
        BlockedEnd = 16,
    }

    private static Hanging HangingPolicy(CssValue? value)
    {
        if (value is CssValueList list)
        {
            var flags = Hanging.None;
            foreach (var item in list.Values)
            {
                flags |= HangingPolicy(item);
            }
            return flags;
        }
        return value switch
        {
            CssKeyword { Name: "first" } => Hanging.First,
            CssKeyword { Name: "last" } => Hanging.Last,
            CssKeyword { Name: "allow-end" } => Hanging.AllowEnd,
            CssKeyword { Name: "force-end" } => Hanging.ForceEnd,
            _ => Hanging.None,
        };
    }

    private Hanging HangingForRun(TextRun text, Box.Box container, List<InlineRun> runs, int index,
        LineState line, bool firstParagraph)
    {
        var style = text.Style ?? container.Style;
        var flags = HangingPolicy(style?.Get(PropertyId.HangingPunctuation));
        if (flags == Hanging.None)
        {
            return flags;
        }

        if ((flags & Hanging.First) != 0 && (!firstParagraph || line.Lines.Count != 0 || !IsFirstFormattedLine(container)))
        {
            flags &= ~Hanging.First;
        }
        if ((flags & Hanging.Last) != 0 && container is AnonymousBlockBox { Parent: { } parent }
            && !IsBlockEdge(parent, container, reverse: true))
        {
            flags &= ~Hanging.Last;
        }

        // Punctuation cannot hang through a border, margin or padding.
        // Use the logical edges even before bidi reorders the fragments.
        var rtl = container.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        if ((flags & Hanging.First) != 0)
        {
            for (var i = index - 1; i >= 0; i--)
            {
                if (runs[i] is InlineBoxEdgeRun edge)
                {
                    if (HasExtent(edge))
                    {
                        flags &= ~Hanging.First;
                        break;
                    }
                }
                else if (runs[i] is not (OutOfFlowRun or FloatRun))
                {
                    break;
                }
            }
        }
        if ((flags & (Hanging.Last | Hanging.ForceEnd | Hanging.AllowEnd)) != 0)
        {
            for (var i = index + 1; i < runs.Count; i++)
            {
                if (runs[i] is InlineBoxEdgeRun edge)
                {
                    if (HasExtent(edge))
                    {
                        flags |= Hanging.BlockedEnd;
                        break;
                    }
                }
                else if (runs[i] is not (OutOfFlowRun or FloatRun)
                    && !(runs[i] is TextRun following && !HasLineContent(following, container.Style)))
                {
                    flags &= ~Hanging.Last;
                    break;
                }
            }
        }
        return flags;

        bool HasExtent(InlineBoxEdgeRun edge)
        {
            var metrics = edge.Box.Metrics ?? ResolveInlineBoxMetrics(edge.Box, line.Width, null);
            InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, edge.Begin != rtl, out var decorated);
            return decorated;
        }
    }

    private static Hanging TokenHanging(TextRun run, Token[][] segments, int segment, int token, WhiteSpaceMode spaces)
    {
        var flags = run.Hanging;
        if (flags == Hanging.None)
        {
            return flags;
        }
        var tokens = segments[segment];
        var end = segment == segments.Length - 1 &&
            (token == tokens.Length - 1 || (spaces.CollapseSpaces && token == tokens.Length - 2 && tokens[^1].Text == " "));
        if (!end)
        {
            flags &= ~Hanging.Last;
        }
        else if ((flags & Hanging.BlockedEnd) != 0)
        {
            flags &= Hanging.First;
        }
        return flags & ~Hanging.BlockedEnd;
    }

    private static int Hangable(int first, int last, Hanging flags)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HangingEdges(first, last, (int)flags, SpacingData.Changes) is { } result)
        {
            return result;
        }
#endif
        var edges = (flags & Hanging.First) != 0 && (PunctuationPair(-1, first, 0) & Punctuation.HangFirst) != 0 ? 3 : 1;
        var end = PunctuationPair(-1, last, 0);
        if ((flags & Hanging.Last) != 0 && (end & Punctuation.HangLast) != 0
            || (flags & Hanging.ForceEnd) != 0 && (end & Punctuation.Stop) != 0)
        {
            return edges | 4;
        }
        return (flags & Hanging.AllowEnd) != 0 && (end & Punctuation.Stop) != 0 ? edges | 8 : edges;
    }

    private double HangPunctuation(Token token, Hanging flags, double size, FontSpec font, double tracking,
        LineState line, bool atStart, bool adjacent, ref double cursor)
    {
        if (flags == Hanging.None || token.Form == VerticalForm.Combined)
        {
            return 0;
        }
        if (!atStart || !adjacent || line.Lines.Count > 0 || line.HasFragments)
        {
            flags &= ~Hanging.First;
        }
        if (flags == Hanging.None || !adjacent && token.Text.Length == 1)
        {
            return 0;
        }
        Rune.DecodeFromUtf16(token.Text, out var first, out _);
        Rune.DecodeLastFromUtf16(token.Text, out var last, out _);
        var edges = Hangable(first.Value, last.Value, flags);
        if ((edges & 2) != 0)
        {
            var leading = EdgeAdvance(token, first, true, size, font, tracking);
            line.HangAtStart(leading, ref cursor);
            if (token.Text.Length == first.Utf16SequenceLength)
            {
                return 0;
            }
        }
        return (edges & 4) != 0 || (edges & 8) != 0 && cursor + token.Advance > LineRight + WrapTolerance
            ? EdgeAdvance(token, last, false, size, font, tracking) : 0;
    }

    private double EdgeAdvance(Token token, Rune rune, bool first, double size, FontSpec font, double tracking)
    {
        if (token.Text.Length == rune.Utf16SequenceLength)
        {
            return token.Advance;
        }
        var shape = token.Shaped;
        if (shape.GlyphsInSourceOrder && shape.Glyphs.Length == token.Text.Length && rune.IsBmp)
        {
            return first ? shape.Glyphs[1].X : shape.Advance - shape.Glyphs[^1].X;
        }
        return _measurer.MeasureWidth(rune.ToString(), size, font) + tracking;
    }
}
