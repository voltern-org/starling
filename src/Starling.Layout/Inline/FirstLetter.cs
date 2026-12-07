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

            if (runs[i] is not TextRun { Style: { } style } text || text.Owner.IsControlValue || text.Owner.IsPlaceholder)
            {
                // An atomic inline or a forced break ends the search.
                return;
            }

            var start = 0;
            var keepBreaks = WhiteSpaceMode.Resolve(style).PreserveNewlines;
            while (start < text.Text.Length && char.IsWhiteSpace(text.Text[start])
                && !(keepBreaks && text.Text[start] is '\n' or '\r' or '\f'))
            {
                start++;
            }

            if (start == text.Text.Length)
            {
                continue;
            }

            var end = FirstLetterEnd(text.Text, start);
            if (end == start)
            {
                return;
            }

            // CSS Pseudo 4 §2.2.3: nested pseudo-elements inherit from the
            // enclosing inline, then from the outermost first letter inward.
            for (var r = rules.Count - 1; r >= 0; r--)
            {
                style = rules[r].Resolve(style);
            }

            runs[i] = text with { Text = text.Text[start..end], Style = style, IsFirstLetter = true };
            if (end < text.Text.Length)
            {
                runs.Insert(i + 1, text with { Text = text.Text[end..] });
            }

            if (start > 0)
            {
                runs.Insert(i, text with { Text = text.Text[..start] });
            }

            return;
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

    private static int FirstLetterEnd(string text, int start)
    {
        var index = start;
        while (index < text.Length && Rune.TryGetRuneAt(text, index, out var prefix)
            && (Rune.IsPunctuation(prefix) || (index > start && IsTypographicSpace(prefix))))
        {
            index += StringInfo.GetNextTextElementLength(text.AsSpan(index));
        }

        if (index == text.Length || !Rune.TryGetRuneAt(text, index, out var initial)
            || !(Rune.IsLetter(initial) || Rune.IsNumber(initial) || Rune.IsSymbol(initial)))
        {
            return start;
        }

        index += StringInfo.GetNextTextElementLength(text.AsSpan(index));
        var end = index;
        while (index < text.Length && Rune.TryGetRuneAt(text, index, out var suffix))
        {
            index += StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (Rune.IsPunctuation(suffix)
                && Rune.GetUnicodeCategory(suffix) is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.DashPunctuation))
            {
                end = index;
            }
            else if (!IsTypographicSpace(suffix) || suffix.Value is ' ' or 0xA0)
            {
                break;
            }
        }

        return end;
    }

    private static bool IsTypographicSpace(Rune rune)
        => Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator && rune.Value != 0x3000;
}
