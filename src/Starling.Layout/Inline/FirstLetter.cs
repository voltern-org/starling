// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

internal sealed class FirstTextRules(StyleEngine styles, Element origin, bool line, bool letter)
{
    private ComputedStyle? _inherited;
    private ComputedStyle? _resolved;

    public bool HasLine { get; } = line;
    public bool HasLetter { get; } = letter;

    public ComputedStyle ResolveLine(ComputedStyle inherited)
        => Resolve(PseudoElement.FirstLine, inherited);

    private ComputedStyle Resolve(PseudoElement pseudo, ComputedStyle inherited)
        => styles.ComputePseudoElement(origin, pseudo, inherited) is { } style
            ? styles.Compositor.SamplePseudoElement(origin, pseudo, style) : inherited;

    public ComputedStyle ResolveInline(InlineBox box, ComputedStyle inherited)
    {
        if (box.Generated is { } generated)
        {
            return styles.ComputePseudoElement(generated.Origin, generated.Kind, inherited) is { } style
                ? styles.Compositor.SamplePseudoElement(generated.Origin, generated.Kind, style) : inherited;
        }
        return box.Element is { } element ? styles.ComputeFirstLineChild(element, inherited) : inherited;
    }

    public ComputedStyle ResolveLetter(ComputedStyle inherited)
    {
        if (!ReferenceEquals(inherited, _inherited))
        {
            _resolved = Resolve(PseudoElement.FirstLetter, inherited);
            _inherited = inherited;
        }

        return _resolved!;
    }
}

internal sealed partial class InlineLayout
{
    private static ComputedStyle? ApplyFirstTextRules(Box.Box container, List<InlineRun> runs)
    {
        List<FirstTextRules>? rules = null;
        var hasLetter = false;
        for (Box.Box? box = container; box is not null; box = FirstLineParent(box))
        {
            if (box.FirstTextRules is { } rule)
            {
                (rules ??= []).Add(rule);
                hasLetter |= rule.HasLetter;
            }
        }

        if (rules is null)
        {
            return null;
        }
        ComputedStyle? line = null;
        if (container.Style is { } style)
        {
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                if (rules[i].HasLine)
                {
                    line = rules[i].ResolveLine(line ?? style);
                }
            }
            if (line is not null)
            {
                ApplyFirstLine(runs, rules[0], line);
            }
        }
        if (hasLetter)
        {
            ApplyFirstLetter(runs, rules);
        }
        return line;
    }

    // CSS Pseudo 4 §2.1.3. Inline descendants inherit through the first
    // line. Their ordinary computed style remains available after wrapping.
    private static void ApplyFirstLine(List<InlineRun> runs, FirstTextRules rule, ComputedStyle line)
    {
        Stack<ComputedStyle>? parents = null;
        for (var i = 0; i < runs.Count; i++)
        {
            switch (runs[i])
            {
                case LineBreakRun:
                    return;
                case InlineBoxEdgeRun { Begin: true } edge:
                    (parents ??= new()).Push(line);
                    line = rule.ResolveInline(edge.Box, line);
                    runs[i] = edge with { FirstLine = line };
                    break;
                case InlineBoxEdgeRun { Begin: false }:
                    line = parents!.Pop();
                    break;
                case TextRun { Owner.IsControlValue: false, Owner.IsPlaceholder: false } text:
                    text.Owner.FirstLineStyle = line;
                    break;
            }
        }
    }

    private static void ApplyFirstLetter(List<InlineRun> runs, List<FirstTextRules> rules)
    {
        var range = FindFirstLetter(runs);
        if (range is not { } letter)
        {
            return;
        }

        // Work back so outer punctuation can cross inline or generated text
        // boundaries without changing the indices still to be visited.
        var outsideFlow = 0;
        for (var i = letter.End.Run; i >= letter.Start.Run; i--)
        {
            if (runs[i] is OutOfFlowRun positioned)
            {
                outsideFlow += positioned.Begin ? -1 : 1;
                continue;
            }

            if (outsideFlow != 0 || runs[i] is not TextRun { Style: { } style } text || text.Text.Length == 0)
            {
                continue;
            }

            // CSS Pseudo 4 §2.2.3: nested pseudo-elements inherit from the
            // enclosing inline, then from the outermost first letter inward.
            style = text.Owner.FirstLineStyle ?? style;
            for (var r = rules.Count - 1; r >= 0; r--)
            {
                if (rules[r].HasLetter)
                {
                    style = rules[r].ResolveLetter(style);
                }
            }

            var start = i == letter.Start.Run ? letter.Start.Offset : 0;
            var end = i == letter.End.Run ? letter.End.Offset : text.Text.Length;
            text.Owner.FirstLetterSource = (text.SourceOffset + start)..(text.SourceOffset + end);
            runs[i] = text with { Text = text.Text[start..end], Style = style, IsFirstLetter = true };
            if (end < text.Text.Length)
            {
                runs.Insert(i + 1, text with { Text = text.Text[end..] });
            }

            if (start > 0)
            {
                runs.Insert(i, text with { Text = text.Text[..start] });
            }
        }
    }

    internal static string? PseudoTransformedText(TextBox box, StyleEngine styles)
    {
        var normal = box.Style;
        if (normal is null)
        {
            return null;
        }

        var line = box.FirstLineFragments > 0 && styles.HasFirstLineRules ? box.FirstLineStyle ?? normal : normal;
        var letter = box.FirstLetter?.Style ?? line;
        var transform = normal.Get(PropertyId.TextTransform);
        var lineChanges = !Equals(line.Get(PropertyId.TextTransform), transform);
        if (!lineChanges && Equals(letter.Get(PropertyId.TextTransform), transform))
        {
            return null;
        }

        // Preserve the source whitespace, including spaces removed by a soft wrap.
        // A full case mapping can change the number of characters in a fragment.
        var source = box.Text;
        var range = box.FirstLetter is null ? 0..0 : box.FirstLetterSource;
        var end = range.End.Value;
        var lineEnd = end;
        if (lineChanges)
        {
            var indices = new List<int>();
            var rendered = TextTransforms.ApplyToRun(source[end..], line, box, false, indices, end);
            var cursor = 0;
            for (var i = box.FirstLetter?.End ?? 0; i < box.FirstLineFragments; i++)
            {
                var fragment = box.Fragments[i].Text;
                if (string.IsNullOrWhiteSpace(fragment))
                {
                    continue;
                }

                var at = rendered.IndexOf(fragment, cursor, StringComparison.Ordinal);
                if (at >= 0)
                {
                    cursor = at + fragment.Length;
                    lineEnd = end + (cursor < indices.Count ? indices[cursor] : source.Length - end);
                }
            }
        }

        return string.Concat(source[..range.Start],
            TextTransforms.ApplyToRun(source[range], letter, box, keepLength: false, sourceOffset: range.Start.Value),
            TextTransforms.ApplyToRun(source[end..lineEnd], line, box, keepLength: false, sourceOffset: end),
            TextTransforms.ApplyToRun(source[lineEnd..], normal, box, keepLength: false, sourceOffset: lineEnd));
    }

    private static Box.Box? FirstLineParent(Box.Box box)
    {
        if (box.Parent is not { } parent || box is InlineBox || BlockLayout.IsOutOfFlow(box.Style)
            || BlockLayout.IsFloat(box.Style) || BlockLayout.IsFlexContainer(parent.Style) || BlockLayout.IsGridContainer(parent.Style)
            || parent.Style?.Get(PropertyId.Display) is CssKeyword { Name: "table" or "inline-table" or "table-row" or "table-row-group" })
        {
            return null;
        }

        return IsBlockEdge(parent, box, reverse: false) ? parent : null;
    }

    private readonly record struct TextRunPosition(int Run, int Offset);

    private static (TextRunPosition Start, TextRunPosition End)? FindFirstLetter(List<InlineRun> runs)
    {
        TextRunPosition? start = null;
        TextRunPosition? end = null;
        var outsideFlow = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            switch (runs[i])
            {
                case OutOfFlowRun positioned:
                    outsideFlow += positioned.Begin ? 1 : -1;
                    continue;
                case InlineBoxEdgeRun or FloatRun:
                    continue;
            }

            if (outsideFlow != 0)
            {
                continue;
            }

            if (runs[i] is not TextRun run || run.Owner.IsControlValue || run.Owner.IsPlaceholder)
            {
                break;
            }

            var preserveBreaks = WhiteSpaceMode.Resolve(run.Style).PreserveNewlines;
            for (var index = 0; index < run.Text.Length;)
            {
                if (!Rune.TryGetRuneAt(run.Text, index, out var unit))
                {
                    return Result();
                }

                var next = index + StringInfo.GetNextTextElementLength(run.Text.AsSpan(index));
                if (end is null)
                {
                    if (Rune.IsLetter(unit) || Rune.IsNumber(unit) || Rune.IsSymbol(unit))
                    {
                        start ??= new(i, index);
                        end = new(i, next);
                    }
                    else if (Rune.IsPunctuation(unit))
                    {
                        start ??= new(i, index);
                    }
                    else if (!(start is null && Rune.IsWhiteSpace(unit)
                        && !(preserveBreaks && unit.Value is '\n' or '\r' or '\f')) && !IsTypographicSpace(unit))
                    {
                        return null;
                    }
                }
                else if (Rune.IsPunctuation(unit)
                    && Rune.GetUnicodeCategory(unit) is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.DashPunctuation))
                {
                    end = new(i, next);
                }
                else if (!IsTypographicSpace(unit) || unit.Value is ' ' or 0xA0)
                {
                    return Result();
                }

                index = next;
            }
        }

        return Result();

        (TextRunPosition Start, TextRunPosition End)? Result() =>
            start is { } first && end is { } last ? (first, last) : null;
    }

    private static bool IsTypographicSpace(Rune rune)
        => Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator && rune.Value != 0x3000;
}
