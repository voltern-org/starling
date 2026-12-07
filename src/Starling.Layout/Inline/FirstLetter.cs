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

internal sealed class FirstLetterRule(StyleEngine styles, Element origin)
{
    private ComputedStyle? _inherited;
    private ComputedStyle? _resolved;

    public ComputedStyle Resolve(ComputedStyle inherited)
    {
        if (!ReferenceEquals(inherited, _inherited))
        {
            _resolved = styles.ComputePseudoElement(origin, PseudoElement.FirstLetter, inherited)!;
            _inherited = inherited;
        }

        return _resolved!;
    }
}

internal sealed partial class InlineLayout
{
    private static void ApplyFirstLetter(Box.Box container, List<InlineRun> runs)
    {
        List<FirstLetterRule>? rules = null;
        for (Box.Box? box = container; box is not null; box = FirstLineParent(box))
        {
            if (box.FirstLetterRule is { } rule)
            {
                (rules ??= []).Add(rule);
            }
        }

        if (rules is null)
        {
            return;
        }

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
            for (var r = rules.Count - 1; r >= 0; r--)
            {
                style = rules[r].Resolve(style);
            }

            var start = i == letter.Start.Run ? letter.Start.Offset : 0;
            var end = i == letter.End.Run ? letter.End.Offset : text.Text.Length;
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

    private static Box.Box? FirstLineParent(Box.Box box)
    {
        if (box.Parent is not { } parent || box is InlineBox || BlockLayout.IsOutOfFlow(box.Style)
            || BlockLayout.IsFloat(box.Style) || BlockLayout.IsFlexContainer(parent.Style) || BlockLayout.IsGridContainer(parent.Style)
            || parent.Style?.Get(PropertyId.Display) is CssKeyword { Name: "table" or "inline-table" or "table-row" or "table-row-group" })
        {
            return null;
        }

        foreach (var child in parent.Children)
        {
            if (child is not MarkerBox && !BlockLayout.IsFloat(child.Style) && !BlockLayout.IsOutOfFlow(child.Style))
            {
                return ReferenceEquals(child, box) ? parent : null;
            }
        }

        return null;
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
