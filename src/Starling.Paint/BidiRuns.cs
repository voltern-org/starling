// SPDX-License-Identifier: Apache-2.0

using Unicode.Bidi;

namespace Starling.Paint;

internal static class BidiRuns
{
    internal readonly record struct Run(int Start, int Length, bool Rtl);

    internal static IEnumerable<Run> Visual(string text, bool? rtl)
    {
        if (text.Length == 0)
        {
            yield break;
        }

        // Printable Latin-1 has no right-to-left characters or direction controls.
        if (rtl != true && IsLatinLine(text))
        {
            yield return new Run(0, text.Length, false);
            yield break;
        }

        Level? direction = rtl switch
        {
            true => Level.Rtl(),
            false => Level.Ltr(),
            null => null,
        };
        var info = BidiInfo.Create(text, direction);
        foreach (var paragraph in info.Paragraphs)
        {
            // UAX #9 L1 and L2 reorder runs. The shaper needs logical UTF-16 within each run.
            var (levels, ranges) = info.VisualRuns(paragraph, paragraph.Range);
            foreach (var range in ranges)
            {
                yield return new Run(range.Start, range.Length, levels[range.Start].IsRtl());
            }
        }
    }

    private static bool IsLatinLine(ReadOnlySpan<char> text)
    {
        var first = text.IndexOfAnyExceptInRange(' ', '~');
        if (first < 0)
        {
            return true;
        }

        foreach (var c in text[first..])
        {
            if (c is < ' ' or (>= '\u007f' and < '\u00a0') or '\u00ad' or > '\u00ff')
            {
                return false;
            }
        }

        return true;
    }

    internal static int[] FragmentOrder(string[] fragments)
    {
        var text = string.Concat(fragments);
        var owners = new int[text.Length];
        var order = new int[fragments.Length];
        var seen = new bool[fragments.Length];
        var start = 0;
        for (var i = 0; i < fragments.Length; i++)
        {
            owners.AsSpan(start, fragments[i].Length).Fill(i);
            start += fragments[i].Length;
        }

        var count = 0;
        for (var i = fragments.Length - 1; i >= 0 && fragments[i].Length == 0; i--)
        {
            order[count++] = i;
            seen[i] = true;
        }

        // Layout can place each fragment only once, at its first visual position.
        foreach (var run in Visual(text, true))
        {
            for (var offset = 0; offset < run.Length; offset++)
            {
                var owner = owners[run.Start + (run.Rtl ? run.Length - 1 - offset : offset)];
                if (!seen[owner])
                {
                    order[count++] = owner;
                    seen[owner] = true;
                }
            }
        }

        for (var i = 0; i < fragments.Length; i++)
        {
            if (!seen[i])
            {
                order[count++] = i;
            }
        }

        return order;
    }
}
