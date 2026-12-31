// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    // Treat one ruby column as one inline object while breaking and
    // reordering the line. The annotations do not participate in either
    // process independently of their base.
    private sealed class RubyColumn(RubyCell? basis, RubyMetrics baseBand, bool first, bool last)
    {
        internal RubyCell? Basis { get; } = basis;
        internal RubyMetrics Extent { get; set; } = baseBand;
        internal double Width { get; set; } = basis?.Width ?? 0;
        internal bool First { get; } = first;
        internal bool Last { get; } = last;
        internal double Before { get; set; }
        internal List<(RubyCell Cell, double Shift)> Annotations { get; } = [];
    }

    private readonly record struct RubyPlacement(TextBox Anchor, int Index, TextBox Text, TextFragment Fragment, bool Annotation);

    private void LayoutRuby(LayoutBox owner, double containerWidth, List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges, List<InlineRun> runs, int runIndex, LineState line,
        ref double cursorX, ref double cursorY, ref double lineHeight,
        ref double pendingStartEdge, ref UnbreakableWords? openWords)
    {
        var size = ResolveFontSize(owner.Style);
        var font = ResolveFontSpec(owner.Style);
        var strut = FontBand(size, font);
        var wrap = WhiteSpaceMode.Resolve(owner.Style).Wrap;
        var wrapping = LineBreakRules.CharacterWrappingFor(owner.Style);
        var anchor = new TextBox("\ufffc", owner.Style)
        {
            ContentAreaAscent = _measurer.Baseline(size, font),
            ContentAreaHeight = _measurer.NormalLineHeight(size, font),
        };
        if (owner is InlineBox inline)
        {
            inline.EmptyAnchor = anchor;
        }

        var slots = line.RubySlots ??= [];
        var segments = PairRuby(owner, containerWidth, cursorX);
        foreach (var segment in segments)
        {
            foreach (var column in RubyColumns(segment, strut))
            {
                // CSS Ruby 1 §3.2. Break opportunities across a ruby boundary
                // depend on the base characters, irrespective of annotations.
                var first = column.Basis?.Parts is { Count: > 0 } parts ? parts[0].Text : null;
                var joined = openWords is { } open
                    && (!wrap || first is null || !open.AfterSpace && !LineBreakRules.IsBreakBetweenWords(open.LastWord, first, wrapping));
                var (before, after) = RubyOverhang(column, runs, runIndex, segment == segments[0] && column.First,
                    segment == segments[^1] && column.Last, cursorX);
                column.Before = before;
                var advance = column.Width - before - after;
                var oldY = cursorY;
                var bandHeight = Math.Max(lineHeight, column.Extent.Above + column.Extent.Below);
                var fitted = line.TryExpandBand(cursorY, bandHeight, advance, ref cursorX);
                if (wrap && cursorX - pendingStartEdge > LineLeft + WrapTolerance
                    && (!fitted || cursorX + advance > LineRight + WrapTolerance))
                {
                    if (joined && openWords is { } together)
                    {
                        TryMoveWordsToNextLine(together, advance, line.NormalHeight, LineLeft,
                            fragments, endEdges, ref cursorX, ref cursorY, ref lineHeight);
                    }
                    else
                    {
                        BreakLine(ref cursorY, ref lineHeight, line.NormalHeight);
                        cursorX = LineLeft + pendingStartEdge;
                    }
                    if (oldY != cursorY && cursorX - pendingStartEdge <= LineLeft + WrapTolerance)
                    {
                        advance += before;
                        column.Before = 0;
                    }
                    line.TryExpandBand(cursorY, bandHeight, advance, ref cursorX, allowOverflow: true);
                }

                var index = anchor.Fragments.Count;
                AddFragment(anchor, fragments, new TextFragment(anchor.Text, cursorX, cursorY, advance,
                    lineHeight, _measurer.Baseline(size, font, lineHeight)));
                var extent = column.Extent;
                if (column.Basis is { } basis)
                {
                    extent = extent.Include(PrepareRubyCell(basis, column, 0, anchor, index, slots));
                }
                foreach (var (annotation, shift) in column.Annotations)
                {
                    PrepareRubyCell(annotation, column, shift, anchor, index, slots);
                }
                line.Texts.Add(new InlineText(anchor, index, index + 1, -extent.Above, extent.Above + extent.Below, 0));
                line.PlaceContent();
                cursorX += advance;
                if (column.Basis?.Parts is { Count: > 0 } baseParts)
                {
                    var last = baseParts[^1].Text;
                    openWords = joined && openWords is { } group
                        ? group with { LastWord = last, AfterSpace = false }
                        : new UnbreakableWords(fragments.Count - 1, pendingStartEdge, last, false, lineHeight);
                    pendingStartEdge = 0;
                }
                else
                {
                    pendingStartEdge += advance;
                }
            }
        }
    }

    private static IEnumerable<RubyColumn> RubyColumns(RubySegment segment, RubyMetrics strut)
    {
        var span = segment.Levels.Exists(static level => level.Spanning
            || level.Style?.Get(PropertyId.RubyMerge) is CssKeyword { Name: "merge" });
        var count = segment.Bases.Cells.Count;
        foreach (var level in segment.Levels)
        {
            count = Math.Max(count, level.Cells.Count);
        }
        if (span)
        {
            count = 1;
        }

        for (var index = 0; index < count; index++)
        {
            var basis = GetCell(segment.Bases, index, span);
            var column = new RubyColumn(basis, basis?.Band is { } band && band.Above + band.Below > 0 ? band : strut,
                index == 0, index == count - 1);
            bool? previousSide = null;
            foreach (var level in segment.Levels)
            {
                var under = RubyUnder(level.Style?.Get(PropertyId.RubyPosition), previousSide);
                previousSide = under;
                var note = GetCell(level, index, span);
                if (note is null || note.HiddenBy(basis))
                {
                    continue;
                }
                column.Width = Math.Max(column.Width, note.Width);
                column.Extent = column.Extent.WithAnnotation(note.Band, under, out var shift);
                column.Annotations.Add((note, shift));
            }
            yield return column;
        }

        static RubyCell? GetCell(RubyLevel level, int index, bool merge)
        {
            if (!merge || level.Cells.Count <= 1)
            {
                return index < level.Cells.Count ? level.Cells[index] : null;
            }
            var merged = new RubyCell(level.Style, true);
            foreach (var cell in level.Cells)
            {
                merged.Band = merged.Band.Include(cell.Band);
                merged.AppendSource(cell.Source);
                var before = merged.Width;
                foreach (var part in cell.Parts)
                {
                    merged.Append(part with { Left = before + part.Left });
                }
                merged.Width = before + cell.Width;
            }
            return merged;
        }

        static bool RubyUnder(CssValue? value, bool? previous)
        {
            if (value is CssKeyword { Name: "over" or "under" } fixedSide)
            {
                return fixedSide.Name == "under";
            }
            return previous.HasValue ? !previous.Value
                : value is CssValueList { Values: [_, CssKeyword { Name: "under" }] };
        }
    }

    private RubyMetrics PrepareRubyCell(RubyCell cell, RubyColumn column, double shift, TextBox anchor,
        int index, List<RubyPlacement> slots)
    {
        var annotation = !ReferenceEquals(cell, column.Basis);
        var (start, gap) = RubyMetrics.Align(column.Width, cell.Width, cell.Opportunities + 1, cell.Style?.Get(PropertyId.RubyAlign));
        var rightToLeft = cell.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var extent = column.Extent;
        var height = cell.Band.Above + cell.Band.Below;
        for (var i = 0; i < cell.Parts.Count; i++)
        {
            var part = cell.Parts[i];
            if (i > 0 && RubyCell.Distribute(cell.Parts[i - 1], part))
            {
                start += gap;
            }
            var left = rightToLeft ? column.Width - start - part.Left - part.Width : start + part.Left;
            // A preserved tab advances to the next stop without painting
            // a glyph, even when the face has a visible missing-glyph box.
            var fragment = new TextFragment(part.Text, left - column.Before, shift - cell.Band.Above, part.Width, height, cell.Band.Above,
                part.Text == "\t" ? null : part.Shaped);
            if (!annotation && ResolveEmphasis(part.Owner, part.Owner.Style, column.Extent) is { } mark && mark.AppliesTo(part.Text))
            {
                fragment = fragment with { Emphasis = mark };
                extent = extent.Include(mark.Extent);
            }
            slots.Add(new RubyPlacement(anchor, index, part.Owner, fragment, annotation));
        }
        return extent;
    }

    private static void PositionRuby(List<RubyPlacement> placements)
    {
        foreach (var slot in placements)
        {
            if (slot.Index >= slot.Anchor.Fragments.Count)
            {
                continue;
            }
            var anchor = slot.Anchor.Fragments[slot.Index];
            var fragment = slot.Fragment;
            var top = anchor.Y + (slot.Annotation ? anchor.Baseline + fragment.Y : 0);
            slot.Text.Fragments.Add(fragment with
            {
                X = anchor.X + fragment.X,
                Y = top,
                Height = slot.Annotation ? fragment.Height : anchor.Height,
                Baseline = slot.Annotation ? fragment.Baseline : anchor.Baseline,
                ColumnIndex = anchor.ColumnIndex,
                VisualOrder = anchor.VisualOrder,
            });
        }
    }
}
