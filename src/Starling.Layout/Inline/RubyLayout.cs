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
        internal List<RubyPlacement>? Placements { get; set; }
        internal int BaseCount => Basis?.Bases?.Count ?? 1;
        internal (double Start, double Gap)? TextAlignment { get; init; }
    }

    private readonly record struct RubyPlacement(TextBox Text, TextFragment Fragment, bool Annotation);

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
                var (before, after, tab) = RubyOverhang(column, runs, runIndex, segment == segments[0] && column.First,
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
                slots.Add((anchor, index), column);
                var extent = PrepareRubyColumn(column);
                line.Texts.Add(new InlineText(anchor, index, index + 1, -extent.Above, extent.Above + extent.Below, 0));
                line.PlaceContent();
                cursorX += advance;
                line.RubyClearance = (line.Lines.Count, cursorX + after, tab > 0 ? cursorX + tab : 0);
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
            // Inter-level spaces pair with other spaces or with an
            // empty space slot. They never consume an annotation.
            if (!span && (index > 0 || segment.Bases.Spaces is not null))
            {
                var space = segment.Bases.Spaces?.GetValueOrDefault(index);
                foreach (var level in segment.Levels)
                {
                    if (level.Spaces?.GetValueOrDefault(index) is { } other && (space is null || other.Width > space.Width))
                    {
                        space = other;
                    }
                }
                if (space is not null)
                {
                    yield return new RubyColumn(space, strut, false, false);
                }
            }
            var basis = GetCell(segment.Bases, index, span, bases: true);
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
                if (note.Parts is [{ Shaped.FallbackBounds: { } bounds }, ..])
                {
                    note.Band = note.Band.WithFallback(bounds.Ascent, bounds.Descent);
                }
                column.Extent = column.Extent.WithAnnotation(note.Band, under, out var shift);
                column.Annotations.Add((note, shift));
            }
            yield return column;
        }

        static RubyCell? GetCell(RubyLevel level, int index, bool merge, bool bases = false)
        {
            if (!merge || level.Cells.Count <= 1)
            {
                return index < level.Cells.Count ? level.Cells[index] : null;
            }
            var merged = new RubyCell(level.Style, true) { Bases = bases ? level.Cells : null };
            foreach (var cell in level.Cells)
            {
                merged.Band = merged.Band.Include(cell.Band);
                merged.AppendSource(cell.Source);
                var before = merged.Width;
                foreach (var part in cell.Parts)
                {
                    merged.Append(part with { Left = before + part.Left });
                }
                if (cell.Nested is not null)
                {
                    foreach (var (nested, left) in cell.Nested)
                    {
                        (merged.Nested ??= []).Add((nested, before + left));
                    }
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

    private RubyMetrics PrepareRubyColumn(RubyColumn column)
    {
        var slots = column.Placements ??= [];
        slots.Clear();
        var extent = column.Extent;
        if (column.Basis is { } basis)
        {
            extent = extent.Include(PrepareRubyCell(basis, column, 0, slots));
        }
        foreach (var (annotation, shift) in column.Annotations)
        {
            PrepareRubyCell(annotation, column, shift, slots);
        }
        return extent;
    }

    private RubyMetrics PrepareRubyCell(RubyCell cell, RubyColumn column, double shift,
        List<RubyPlacement> slots, double offset = 0)
    {
        var annotation = shift != 0 || !ReferenceEquals(cell, column.Basis);
        var (start, gap) = column.TextAlignment
            ?? RubyMetrics.Align(column.Width, cell.Width, cell.Opportunities + 1, cell.Style?.Get(PropertyId.RubyAlign));
        var rightToLeft = cell.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var extent = column.Extent;
        var height = cell.Band.Above + cell.Band.Below;
        offset -= column.Before;
        if (cell.Bases is { Count: > 1 } bases)
        {
            // CSS Ruby 1 §3.1.1. A spanning annotation contributes an
            // equal amount of extra space to each base column.
            var extra = RubyMetrics.Align(column.Width, cell.Width, bases.Count, null).Gap;
            var cursor = rightToLeft ? column.Width : 0d;
            foreach (var basis in bases)
            {
                var unit = new RubyColumn(basis, column.Extent, false, false) { Width = basis.Width + extra };
                var left = rightToLeft ? cursor - unit.Width : cursor;
                extent = extent.Include(PrepareRubyCell(basis, unit, shift, slots, offset + left));
                cursor += rightToLeft ? -unit.Width : unit.Width;
            }
            return extent;
        }
        if (cell.Nested is not null)
        {
            foreach (var (nested, left) in cell.Nested)
            {
                var origin = offset + (rightToLeft ? column.Width - start - left - nested.Width : start + left);
                if (nested.Basis is { } basis)
                {
                    extent = extent.Include(PrepareRubyCell(basis, nested, shift, slots, origin));
                }
                foreach (var (note, delta) in nested.Annotations)
                {
                    PrepareRubyCell(note, nested, shift + delta, slots, origin);
                }
            }
        }
        for (var i = 0; i < cell.Parts.Count; i++)
        {
            var part = cell.Parts[i];
            if (!annotation && part.Shaped.FallbackBounds is { } fallback
                && part.Owner.Style?.Get(PropertyId.LineHeight) is null or CssKeyword { Name: "normal" })
            {
                extent = extent.Include(new RubyMetrics(fallback.Ascent, fallback.Descent));
            }
            if (i > 0 && RubyCell.Distribute(cell.Parts[i - 1], part))
            {
                start += gap;
            }
            var left = rightToLeft ? column.Width - start - part.Left - part.Width : start + part.Left;
            // A preserved tab advances to the next stop without painting
            // a glyph, even when the face has a visible missing-glyph box.
            var fragment = new TextFragment(part.Text, left + offset, shift - cell.Band.Above, part.Width, height, cell.Band.Above,
                part.Text == "\t" ? null : part.Shaped) { Form = part.Form };
            if (!annotation && ResolveEmphasis(part.Owner, part.Owner.Style, column.Extent) is { } mark && mark.AppliesTo(part.Text))
            {
                fragment = fragment with { Emphasis = mark };
                extent = extent.Include(mark.Extent);
            }
            slots.Add(new RubyPlacement(part.Owner, fragment, annotation));
        }
        return extent;
    }

    private bool JustifyRubyLine(LineContents line, Dictionary<(TextBox, int), RubyColumn> ruby, double extra)
    {
        if (line.Images.Count != 0 || line.Atomics.Count != 0)
        {
            return false;
        }
        var count = 0;
        foreach (var pair in line.Texts)
        {
            if (ruby.TryGetValue(pair, out var column))
            {
                count += column.BaseCount;
            }
            else if (pair.Owner.Fragments[pair.Index].Width > 0)
            {
                return false;
            }
        }
        if (count < 2)
        {
            return false;
        }
        var step = RubyMetrics.Align(extra, 0, count, null).Gap;
        var offset = 0d;
        line.Texts.Sort(static (a, b) => a.Owner.Fragments[a.Index].X.CompareTo(b.Owner.Fragments[b.Index].X));
        foreach (var pair in line.Texts)
        {
            if (ruby.TryGetValue(pair, out var column))
            {
                var increment = step * column.BaseCount;
                var fragment = pair.Owner.Fragments[pair.Index];
                pair.Owner.Fragments[pair.Index] = fragment with { X = fragment.X + offset, Width = fragment.Width + increment };
                column.Width += increment;
                PrepareRubyColumn(column);
                offset += increment;
            }
        }
        return true;
    }

    private static void PositionRuby(Dictionary<(TextBox, int), RubyColumn> columns)
    {
        foreach (var ((owner, index), column) in columns)
        {
            if (index >= owner.Fragments.Count || column.Placements is null)
            {
                continue;
            }
            foreach (var slot in column.Placements)
            {
                Place(owner, owner.Fragments[index], slot);
            }
        }

        static void Place(TextBox owner, TextFragment anchor, RubyPlacement slot)
        {
            var fragment = slot.Fragment;
            if (slot.Annotation)
            {
                // The annotation already occupies its own font band.
                slot.Text.UprightAscent = 0;
            }
            var top = anchor.Y + (slot.Annotation ? anchor.Baseline + fragment.Y : 0);
            if (slot.Annotation && owner.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-lr" })
            {
                // Ruby over remains on the physical right when block
                // progression is reversed. Mirror the annotation band.
                top = anchor.Y + anchor.Height - (anchor.Baseline + fragment.Y + fragment.Height);
            }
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
