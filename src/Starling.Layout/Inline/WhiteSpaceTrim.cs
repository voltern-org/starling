// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private enum EdgeMode { Spaces, All, Block }

    // CSS Text 4 §3.3 applies before collapsing, line breaking and shaping.
    // Only edit the flattened runs. A later layout may have different edges.
    private static void TrimWhiteSpace(Box.Box container, List<InlineRun> runs)
    {
        if (runs.Exists(static run => EdgeStyle(run)?.Get(PropertyId.WhiteSpaceTrim) is CssValueList or CssKeyword { Name: not "none" }))
        {
            TrimInlineEdges(runs, reverse: false);
            TrimInlineEdges(runs, reverse: true);
        }

        // Anonymous blocks inherit wrapping, but trimming belongs to the
        // block container and stops at any intervening in-flow block.
        var block = container is AnonymousBlockBox { Parent: { } parent } ? parent : container;
        if (!Trims(block.Style, "discard-inner") || Block.BlockLayout.IsFlexContainer(block.Style)
            || Block.BlockLayout.IsGridContainer(block.Style))
        {
            return;
        }
        if (block == container || IsBlockEdge(block, container, reverse: false))
        {
            TrimBlockEdge(runs, reverse: false);
        }
        if (block == container || IsBlockEdge(block, container, reverse: true))
        {
            TrimBlockEdge(runs, reverse: true);
        }
    }

    private static ComputedStyle? EdgeStyle(InlineRun run) => run switch
    {
        InlineBoxEdgeRun edge => edge.Box.Style,
        // Among atomic inlines only an inline-block is a block container.
        AtomicRun atomic when atomic.Box.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline-block" } => atomic.Box.Style,
        _ => null,
    };

    private static bool Trims(ComputedStyle? style, string edge)
    {
        var trim = style?.Get(PropertyId.WhiteSpaceTrim);
        if (trim is CssValueList list)
        {
            foreach (var value in list.Values)
            {
                if (value is CssKeyword keyword && keyword.Name == edge)
                {
                    return true;
                }
            }
            return false;
        }
        return trim is CssKeyword single && single.Name == edge;
    }

    private static void TrimInlineEdges(List<InlineRun> runs, bool reverse)
    {
        var outside = reverse ? "discard-before" : "discard-after";
        var adjacent = false;
        var innerDepth = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            var at = reverse ? runs.Count - 1 - i : i;
            var run = runs[at];
            if (run is InlineBoxEdgeRun edge)
            {
                var entering = edge.Begin != reverse;
                if (Trims(edge.Box.Style, "discard-inner"))
                {
                    // Nested empty boxes must not end the outer trim.
                    innerDepth = entering ? innerDepth + 1 : Math.Max(0, innerDepth - 1);
                }
                adjacent |= !entering && Trims(edge.Box.Style, outside);
                continue;
            }
            if (run is OutOfFlowRun or FloatRun)
            {
                continue;
            }
            if (run is TextRun text)
            {
                if (text.Text.Length == 0 || (!adjacent && innerDepth == 0))
                {
                    continue;
                }
                var ws = WhiteSpaceMode.Resolve(text.Style);
                if (innerDepth != 0 || ws.CollapseSpaces)
                {
                    var mode = innerDepth == 0 && ws.PreserveNewlines ? EdgeMode.Spaces : EdgeMode.All;
                    var (count, continues) = ScanEdge(text.Text, reverse, mode);
                    TrimRun(runs, at, text, reverse, count);
                    if (continues)
                    {
                        continue;
                    }
                }
            }
            innerDepth = 0;
            adjacent = Trims(EdgeStyle(run), outside);
        }
    }

    private static void TrimBlockEdge(List<InlineRun> runs, bool reverse)
    {
        var boundary = -1;
        var discard = 0;
        var i = 0;
        for (; i < runs.Count; i++)
        {
            var run = runs[reverse ? runs.Count - 1 - i : i];
            if (run is InlineBoxEdgeRun or FloatRun or OutOfFlowRun)
            {
                continue;
            }
            if (run is not TextRun text)
            {
                break;
            }
            var (count, continues) = ScanEdge(text.Text, reverse, EdgeMode.Block);
            if (count > 0)
            {
                boundary = i;
                discard = count;
            }
            if (!continues)
            {
                break;
            }
        }

        // If there is no content between the two edges, their trims overlap.
        if (i == runs.Count && boundary >= 0)
        {
            boundary = runs.Count;
        }
        for (var j = 0; j < runs.Count && j <= boundary; j++)
        {
            var at = reverse ? runs.Count - 1 - j : j;
            if (runs[at] is TextRun text)
            {
                TrimRun(runs, at, text, reverse, j == boundary ? discard : text.Text.Length);
            }
        }
    }

    private static void TrimRun(List<InlineRun> runs, int at, TextRun run, bool reverse, int count)
    {
        if (count != 0)
        {
            runs[at] = reverse ? run with { Text = run.Text[..^count] }
                : run with { Text = run.Text[count..], SourceOffset = run.SourceOffset + count };
        }
    }

    private static (int Count, bool Continues) ScanEdge(ReadOnlySpan<char> text, bool reverse, EdgeMode mode)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TrimEdge(text, reverse, (int)mode) is { } result)
        {
            return result;
        }
#endif
        var spaces = mode == EdgeMode.Spaces ? CollapsibleSpaces : CollapsibleWhiteSpace;
        var content = reverse ? text.LastIndexOfAnyExcept(spaces) : text.IndexOfAnyExcept(spaces);
        var count = content < 0 ? text.Length : reverse ? text.Length - 1 - content : content;
        if (mode == EdgeMode.Block)
        {
            var edge = reverse ? text[^count..] : text[..count];
            var line = reverse ? edge.IndexOfAny('\n', '\r') : edge.LastIndexOfAny('\n', '\r');
            count = line < 0 ? 0 : reverse ? count - line : line + 1;
        }
        return (count, content < 0);
    }
}
