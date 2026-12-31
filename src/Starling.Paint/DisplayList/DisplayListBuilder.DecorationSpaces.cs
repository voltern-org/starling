// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Inline;
using Starling.Layout.Text;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    private readonly record struct DecorationInterval(double Low, double High);
    private readonly Dictionary<Box, Dictionary<(bool Sideways, double Baseline), DecorationInterval>> _lineInk = new(ReferenceEqualityComparer.Instance);

    private static (bool, double) DecorationLineKey(TextFragment fragment)
        => (fragment.Sideways, Math.Round(fragment.Sideways
            ? fragment.X + fragment.Width - fragment.Baseline
            : fragment.Y + fragment.Baseline, 6));

    // CSS Text Decoration 4 §2.10.3. A spacer is a Zs character other
    // than narrow no-break space. Layout separates the other spacers into
    // fragments but can leave a regular no-break space inside a word.
    private static bool Spacer(TextFragment fragment)
        => string.IsNullOrWhiteSpace(fragment.Text) && !fragment.Text.Contains('\u202f');

    // null means that the entire fragment remains decorated. Intervals
    // are offsets in visual order, including in a right-to-left run.
    private DecorationInterval[]? DecorationIntervals(TextBox text, TextFragment source, ComputedStyle? style)
    {
        var skip = style?.Get(PropertyId.TextDecorationSkipSpaces);
        var all = skip is CssKeyword { Name: "all" };
        var spacer = Spacer(source);
        var mixed = !spacer && source.Text.Contains('\u00a0') && source.Shaped is { Glyphs.Length: > 0 };
        var spacing = all ? Math.Max(0, source.Shaped?.LetterSpacing ?? 0) : 0;
        if (all && spacer)
        {
            return [];
        }
        if (!spacer && !mixed && spacing == 0)
        {
            return null;
        }

        var reverse = style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var edges = skip switch
        {
            CssKeyword { Name: "start" } => reverse ? 2 : 1,
            CssKeyword { Name: "end" } => reverse ? 1 : 2,
            CssKeyword { Name: "none" } => 0,
            _ => 3,
        };
        if (spacer && WhiteSpaceMode.Resolve(style).CollapseSpaces && !source.Text.AsSpan().ContainsAnyExcept(' ', '\t'))
        {
            // Collapsed spaces at either edge do not survive line layout,
            // even if the author asks to decorate all preserved spaces.
            edges = 3;
        }
        if (edges == 0)
        {
            return null;
        }

        var low = source.Sideways ? source.Y : source.X;
        var width = source.Sideways ? source.Height : source.Width;
        var high = low + width;
        if (all && mixed)
        {
            return WordIntervals(source, width, spacing);
        }
        if (LineInk(text, source) is not { } content)
        {
            return [];
        }

        var result = Clip(low, high, content, edges, high >= content.High ? spacing : 0);
        if (result.Low >= result.High)
        {
            return [];
        }
        return result.Low == low && result.High == high ? null : [new DecorationInterval(result.Low - low, result.High - low)];
    }

    private static DecorationInterval[] WordIntervals(TextFragment fragment, double width, double spacing)
    {
        var intervals = new List<DecorationInterval>();
        var run = fragment.Shaped!;
        double from = 0;
        for (int i = 0; i < run.Glyphs.Length; i++)
        {
            if (NonBreakingSpace(fragment.Text, run, i))
            {
                var to = run.Glyphs[i].X - spacing;
                if (to > from)
                {
                    intervals.Add(new DecorationInterval(from, to));
                }
                from = i + 1 < run.Glyphs.Length ? run.Glyphs[i + 1].X : width;
            }
        }
        if (width - spacing > from)
        {
            intervals.Add(new DecorationInterval(from, width - spacing));
        }
        return [.. intervals];
    }

    private static bool NonBreakingSpace(string text, ShapedRun run, int index)
    {
        var source = run.SourceIndices?[index] ?? index;
        return (uint)source < text.Length && text[source] == '\u00a0';
    }

    private static DecorationInterval Clip(double low, double high, DecorationInterval ink, int edges, double spacing)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = [low, high, ink.Low, ink.High, spacing];
        if (Starling.Codecs.BloodNative.TryCssDecorationMetrics(values, 4 + edges))
        {
            return new DecorationInterval(values[0], values[1]);
        }
#endif
        var left = (edges & 1) != 0 ? Math.Max(low, ink.Low) : low;
        var right = (edges & 2) != 0 ? Math.Min(high, ink.High) : high;
        return new DecorationInterval(left, right - Math.Max(0, spacing));
    }

    private DecorationInterval? LineInk(TextBox text, TextFragment source)
    {
        Box context = text.Parent!;
        while (context is InlineBox && context.Parent is { } parent
            && context.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline" }
            && !BlockLayout.IsOutOfFlow(context.Style))
        {
            context = parent;
        }

        if (!_lineInk.TryGetValue(context, out var lines))
        {
            lines = [];
            Collect(context, lines);
            _lineInk.Add(context, lines);
        }
        return lines.TryGetValue(DecorationLineKey(source), out var bounds) ? bounds : null;

        static void Collect(Box box, Dictionary<(bool Sideways, double Baseline), DecorationInterval> lines)
        {
            foreach (var child in box.Children)
            {
                if (child is TextBox text)
                {
                    foreach (var fragment in text.Fragments)
                    {
                        if (Spacer(fragment))
                        {
                            continue;
                        }

                        var low = fragment.Sideways ? fragment.Y : fragment.X;
                        var high = low + (fragment.Sideways ? fragment.Height : fragment.Width);
                        if (fragment.Text.Contains('\u00a0') && fragment.Shaped is { Glyphs.Length: > 0 } run)
                        {
                            int n = run.Glyphs.Length, first = 0, last = n - 1;
                            while (first < n && NonBreakingSpace(fragment.Text, run, first))
                            {
                                first++;
                            }
                            while (last >= first && NonBreakingSpace(fragment.Text, run, last))
                            {
                                last--;
                            }
                            if (last < first)
                            {
                                continue;
                            }
                            if (last + 1 < n)
                            {
                                high = low + run.Glyphs[last + 1].X;
                            }
                            if (first > 0)
                            {
                                low += run.Glyphs[first].X;
                            }
                        }

                        var key = DecorationLineKey(fragment);
                        lines[key] = lines.TryGetValue(key, out var known)
                            ? new DecorationInterval(Math.Min(known.Low, low), Math.Max(known.High, high))
                            : new DecorationInterval(low, high);
                    }
                }
                else if (child is InlineBox && child.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline" }
                    && !BlockLayout.IsOutOfFlow(child.Style))
                {
                    Collect(child, lines);
                }
            }
        }
    }
}
