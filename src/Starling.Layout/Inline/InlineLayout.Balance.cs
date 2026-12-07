// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private const int MaxBalancedGroupLines = 6;
    private const int MaxBalanceProbeLines = 32;

    private bool _probingBalance;

    private bool ShouldBalance(Box.Box container, double width)
        => !_probingBalance && width > 0 && !IntrinsicSizes.IsProbe(width)
            && container.Style is { } style && style.Get(PropertyId.TextWrapStyle) is CssKeyword { Name: "balance" }
            && WhiteSpaceMode.Resolve(style).Wrap;

    private double LayoutBalancedLines(Box.Box container, double width, FloatSpace? floats, bool verticalLines)
    {
        var floatCount = floats?.Context.Count ?? 0;
        var columnStarts = (container as AnonymousBlockBox)?.ColumnLineStarts;
        var columnStartCount = columnStarts?.Count ?? 0;
        var baseline = new BalanceProbe(width);
        var height = LayoutLines(container, width, measure: false, floats, verticalLines, baseline);
        var blockStyle = container.Kind == BoxKind.AnonymousBlock ? container.Parent?.Style : container.Style;
        var clamp = blockStyle is null ? 0 : ResolveLineClamp(blockStyle);
        if (baseline.LineCount < 2 || baseline.LineCount > MaxBalanceProbeLines
            || (clamp > 0 && baseline.LineCount > clamp)
            || !baseline.Variances.Any(variance => variance > 0.0001))
        {
            return height;
        }

        var widths = new double[baseline.GroupCount];
        Array.Fill(widths, width);
        var probe = new BalanceProbe(width, widths);
        columnStarts?.RemoveRange(columnStartCount, columnStarts.Count - columnStartCount);
        _probingBalance = true;
        try
        {
            // Forced breaks divide the content into independent groups. Use
            // the normal breaker with smaller wrap widths and preserve the
            // physical edges for alignment and float placement.
            for (var group = 0; group < baseline.GroupCount; group++)
            {
                var bestVariance = baseline.Variances[group];
                if (bestVariance <= 0.0001)
                {
                    continue;
                }

                var bestWidth = width;
                var lower = 0d;
                var upper = width;
                for (var i = 0; i < 16 && upper - lower > WrapTolerance; i++)
                {
                    widths[group] = (lower + upper) / 2;
                    floats?.Context.Rollback(floatCount);
                    LayoutLines(container, width, measure: true, floats, verticalLines, probe);
                    if (probe.LineCount > baseline.LineCount || probe.Breaks != baseline.Breaks)
                    {
                        lower = widths[group];
                        continue;
                    }

                    upper = widths[group];
                    if (probe.LineCount == baseline.LineCount && probe.Variances[group] < bestVariance - 0.0001)
                    {
                        bestWidth = widths[group];
                        bestVariance = probe.Variances[group];
                    }
                }

                widths[group] = bestWidth;
            }
        }
        finally
        {
            _probingBalance = false;
            floats?.Context.Rollback(floatCount);
        }

        probe.Trial = false;
        return LayoutLines(container, width, measure: false, floats, verticalLines, probe);
    }

    private sealed class BalanceProbe(double width, double[]? widths = null)
    {
        public bool Trial { get; set; } = widths is not null;

        public double WidthAt(int group) => widths is not null && group < widths.Length ? widths[group] : width;

        public int LineCount { get; private set; }

        public uint Breaks { get; private set; }

        public int GroupCount { get; private set; }

        public double[] Variances { get; } = new double[MaxBalanceProbeLines];

        public void Read(List<LineSpan> lines, List<(TextBox Owner, int Index)> fragments, List<ImageBox> images,
            List<InlineBox> atomics, ComputedStyle? style, FloatShapeAxes axes, double height)
        {
            Breaks = 0;
            GroupCount = 0;
            Array.Clear(Variances);
            LineCount = lines.Count;
            if (LineCount > 0 && lines[^1].Top >= height)
            {
                LineCount--;
            }

            if (LineCount < 2 || LineCount > MaxBalanceProbeLines)
            {
                return;
            }

            Span<double> ends = stackalloc double[LineCount];
            for (var i = 0; i < LineCount; i++)
            {
                ends[i] = lines[i].Left;
                if (lines[i].ForcedBreak)
                {
                    Breaks |= 1u << i;
                }
            }

            foreach (var (owner, index) in fragments)
            {
                var fragment = owner.Fragments[index];
                var line = LineAt(lines, fragment.Y);
                if (line < LineCount && ContributesToAlignment(fragment, owner.Style ?? style, lines[line]))
                {
                    ends[line] = Math.Max(ends[line], fragment.X + fragment.Width);
                }
            }

            foreach (var image in images)
            {
                var line = LineAt(lines, image.Frame.Y - BlockStartMargin(image.Margin, axes));
                if (line < LineCount)
                {
                    ends[line] = Math.Max(ends[line], image.Frame.Right);
                }
            }

            foreach (var atomic in atomics)
            {
                var line = LineAt(lines, atomic.Frame.Y - BlockStartMargin(atomic.Margin, axes));
                if (line < LineCount)
                {
                    ends[line] = Math.Max(ends[line], atomic.Frame.Right);
                }
            }

            double sum = 0, squares = 0;
            int group = 0, count = 0;
            for (var i = 0; i < LineCount; i++)
            {
                var remaining = lines[i].Right - ends[i];
                sum += remaining;
                squares += remaining * remaining;
                count++;
                if (lines[i].ForcedBreak || i == LineCount - 1)
                {
                    var mean = sum / count;
                    if (count <= MaxBalancedGroupLines)
                    {
                        Variances[group] = squares / count - mean * mean;
                    }

                    group++;
                    sum = squares = 0;
                    count = 0;
                }
            }

            GroupCount = group;
        }
    }
}
