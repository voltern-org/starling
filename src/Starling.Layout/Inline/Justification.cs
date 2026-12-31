// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private readonly record struct JustificationPart(Box.Box Owner, int Index, double X, int Start = 0, ShapedRun? Replacement = null);

    private static bool JustifyLine(List<(TextBox Owner, int Index)> texts, List<ImageBox> images,
        List<InlineBox> atomics, double left, double end, double extra)
    {
        // A tab stop is fixed. Only adjust content after the final tab.
        var lineStart = left;
        var parts = new List<JustificationPart>(texts.Count + images.Count + atomics.Count);
        var length = images.Count + atomics.Count;
        foreach (var (owner, index) in texts)
        {
            var fragment = owner.Fragments[index];
            if (fragment.Text == "\t")
            {
                left = Math.Max(left, fragment.X + fragment.Width);
                continue;
            }
            length += fragment.Text.Length;
            parts.Add(new(owner, index, fragment.X));
        }
        foreach (var image in images)
        {
            parts.Add(new(image, -1, image.Frame.X));
        }
        foreach (var box in atomics)
        {
            parts.Add(new(box, -1, box.Frame.X));
        }
        if (length < 2)
        {
            return false;
        }

        parts.Sort(static (a, b) => a.X.CompareTo(b.X));
        var units = new int[2 * length];
        var size = 0;
        Box.Box? previous = null;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            parts[i] = part with { Start = size };
            // Hanging spaces participate in paint but not in justification.
            if (part.X < left - WrapTolerance || part.X >= end - WrapTolerance)
            {
                continue;
            }

            var owner = part.Owner;
            var text = owner as TextBox;
            var style = text is not null && part.Index < text.FirstLineFragments ? text.FirstLineStyle ?? text.Style : owner.Style;
            var method = JustificationMethod(style);
            var between = previous is null || ReferenceEquals(previous, owner)
                ? method : JustificationMethod(CommonStyle(previous, owner));
            if (text is null)
            {
                units[size++] = -1;
                units[size++] = method | (between << 2);
            }
            else
            {
                var fragment = text.Fragments[part.Index].Text;
                // A collapsed space or the continuation of a cluster shaped
                // into the preceding run has no separate typographic unit.
                if (fragment.Length == 0 || text.Fragments[part.Index] is { Width: 0, Shaped: null or { Glyphs.Length: 0 } })
                {
                    continue;
                }
                var remaining = fragment.AsSpan();
                while (!remaining.IsEmpty)
                {
                    var code = remaining.Length > 1 && char.IsSurrogatePair(remaining[0], remaining[1]) ? char.ConvertToUtf32(remaining[0], remaining[1]) : remaining[0];
                    units[size++] = code;
                    units[size++] = method | (between << 2) | (LineBreakRules.IsIdeographic(code) ? 16 : 0);
                    between = method;
                    remaining = remaining[StringInfo.GetNextTextElementLength(remaining)..];
                }
            }
            previous = owner;
        }

        if (size < 4)
        {
            return false;
        }
        var steps = new int[size];
        var count = JustificationSteps(units.AsSpan(0, size), steps);
        if (count == 0)
        {
            return false;
        }

        // CSS Text 3 §7.2. Break optional ligatures only when a character
        // gap actually expands. Their individual advances can differ.
        var widthChange = 0d;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var stop = i + 1 < parts.Count ? parts[i + 1].Start : size;
            if (stop - part.Start < 4 || (units[part.Start + 1] & 3) != 3
                || steps[stop - 1] == steps[part.Start] || part.Owner is not TextBox text
                || text.Fragments[part.Index].Shaped is not { } run || run.Glyphs.Length >= (stop - part.Start) / 2)
            {
                continue;
            }
            var replacement = run.WithoutOptionalLigatures();
            if (replacement.Glyphs.Length > run.Glyphs.Length)
            {
                widthChange += replacement.Advance - run.Advance;
                parts[i] = part with { Replacement = replacement };
            }
        }
        if (widthChange > extra)
        {
            return false;
        }
        var step = (extra - widthChange) / count;
        var preceding = 0d;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var stop = i + 1 < parts.Count ? parts[i + 1].Start : size;
            var at = part.Start == size ? count : steps[part.Start];
            var offset = at * step + preceding;
            if (part.Owner is TextBox text)
            {
                var fragment = text.Fragments[part.Index];
                // CSS Text 3 §4.1.2 permits visually collapsing a preserved
                // space when hanging it would overflow the justified line.
                if (part.Start == stop && !text.IsControlValue && fragment.Width > 0 && IsWhitespaceText(fragment.Text)
                    && WhiteSpaceMode.Resolve(text.Style) is { PreserveSpaces: true, Wrap: true, BreakSpaces: false })
                {
                    var edge = Math.Clamp(part.X + offset, lineStart, end + extra);
                    var right = Math.Clamp(part.X + offset + fragment.Width, edge, end + extra);
                    text.Fragments[part.Index] = fragment with { X = edge, Width = right - edge, Shaped = null };
                    continue;
                }
                var advance = part.Start < stop ? (steps[stop - 1] - at) * step : 0;
                var shape = fragment.Shaped;
                if (part.Replacement is { } replacement && shape is not null)
                {
                    var delta = replacement.Advance - shape.Advance;
                    fragment = fragment with { Width = fragment.Width + delta };
                    preceding += delta;
                    shape = replacement;
                }
                if (advance > 0 && shape is { Glyphs.Length: > 0 })
                {
                    shape = JustifiedShape(shape, fragment.Text, steps.AsSpan(part.Start, stop - part.Start), step, advance);
                }
                text.Fragments[part.Index] = fragment with { X = part.X + offset, Width = fragment.Width + advance, Shaped = shape };
            }
            else
            {
                part.Owner.Frame = part.Owner.Frame with { X = part.X + offset };
            }
        }
        return true;
    }

    private static ShapedRun JustifiedShape(ShapedRun run, string text, ReadOnlySpan<int> steps, double step, double extra)
    {
        var offsets = new float[run.Glyphs.Length];
        if (run.SourceIndices is null && steps.Length == text.Length * 2 && offsets.Length <= text.Length)
        {
            for (var i = 0; i < offsets.Length; i++)
            {
                offsets[i] = (float)((steps[2 * i] - steps[0]) * step);
            }
        }
        else
        {
            // Map every UTF-16 code unit of a grapheme to the same position.
            var bySource = new float[text.Length];
            for (int i = 0, at = 0; i < text.Length; at += 2)
            {
                var n = StringInfo.GetNextTextElementLength(text.AsSpan(i));
                bySource.AsSpan(i, n).Fill((float)((steps[at] - steps[0]) * step));
                i += n;
            }
            for (var i = 0; i < offsets.Length; i++)
            {
                var source = run.SourceIndices?[i] ?? i;
                offsets[i] = bySource[Math.Clamp(source, 0, text.Length - 1)];
            }
            if (!run.GlyphsInSourceOrder)
            {
                offsets.AsSpan().Sort();
            }
        }
        return run.WithJustification(offsets, extra);
    }

    private static int JustificationMethod(ComputedStyle? style)
        => style?.Get(PropertyId.TextJustify) switch
        {
            CssKeyword { Name: "none" } => 1,
            CssKeyword { Name: "inter-word" } => 2,
            CssKeyword { Name: "inter-character" } => 3,
            _ => 0,
        };

    private static ComputedStyle? CommonStyle(Box.Box a, Box.Box b)
    {
        if (ReferenceEquals(a.Parent, b.Parent))
        {
            return a.Parent?.Style;
        }
        // Walking both parent chains in opposite order equalizes their lengths.
        Box.Box? left = a.Parent;
        Box.Box? right = b.Parent;
        while (!ReferenceEquals(left, right))
        {
            left = left is null ? b.Parent : left.Parent;
            right = right is null ? a.Parent : right.Parent;
        }
        return left?.Style;
    }

    // One pair per grapheme or atomic box. The output counts opportunities
    // before and after that unit so resizing never depends on rounded positions.
    private static int JustificationSteps(ReadOnlySpan<int> units, Span<int> steps)
    {
        var changes = JoiningData.Changes;
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.JustifySteps(units, steps, changes) is { } result)
        {
            return result;
        }
#endif
        var count = 0;
        var wasCursive = false;
        var previous = -2;
        var wasWide = false;
        for (var i = 0; i < units.Length; i += 2)
        {
            var code = units[i];
            if (code is 0x061c or 0x200e or 0x200f or >= 0x202a and <= 0x202e or >= 0x2066 and <= 0x2069)
            {
                steps[i] = steps[i + 1] = count;
                continue;
            }
            var flags = units[i + 1];
            var method = flags & 3;
            var between = (flags >> 2) & 3;
            var cursive = code >= 0x300 && (changes[~changes.BinarySearch((code << 3) | 7) - 1] & 3) != 0;
            var wide = (flags & 16) != 0;
            if (previous != -2)
            {
                if (between == 3 && !(previous == -1 && code == -1) && !(wasCursive && cursive))
                {
                    count++;
                }
                else if (between == 0 && (wide || wasWide) && !Separator(previous) && !Separator(code))
                {
                    count++;
                }
            }
            steps[i] = count;
            if (previous != -2 && i + 2 < units.Length && method is 0 or 2 && Separator(code))
            {
                count++;
            }
            steps[i + 1] = count;
            wasCursive = cursive;
            wasWide = wide;
            previous = code;
        }
        return count;

        static bool Separator(int code) => code is 0x20 or 0xa0 or 0x1361 or 0x10100 or 0x10101 or 0x1039f or 0x1091f;
    }
}
