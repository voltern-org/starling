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
    private const int MaxBalanceTrials = 16;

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
        var blockStyle = container.Kind == BoxKind.AnonymousBlock ? container.Parent?.Style : container.Style;
        var clamp = blockStyle is null ? 0 : ResolveLineClamp(blockStyle);
        var baseline = new BalanceProbe(width, clamp);
        var height = LayoutLines(container, width, measure: false, floats, verticalLines, baseline);
        if (baseline.LineCount < 2 || baseline.LineCount > MaxBalanceProbeLines
            || !baseline.Variances.Any(variance => variance > 0.0001))
        {
            return height;
        }

        var widths = new double[baseline.GroupCount];
        Array.Fill(widths, width);
        var probe = new BalanceProbe(width, clamp, widths, baseline.Clamped);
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
                for (var i = 0; i < MaxBalanceTrials && upper - lower > WrapTolerance; i++)
                {
                    // A clamp keeps the final visible line at full width.
                    // An earlier break can leave more or less room for the
                    // ellipsis, so the best width can lie between trials
                    // with the same amount of visible text.
                    widths[group] = baseline.Clamped
                        ? width * (MaxBalanceTrials - i) / (MaxBalanceTrials + 1)
                        : (lower + upper) / 2;
                    floats?.Context.Rollback(floatCount);
                    LayoutLines(container, width, measure: true, floats, verticalLines, probe);
                    if (probe.LineCount > baseline.LineCount || probe.Breaks != baseline.Breaks
                        || (!baseline.Clamped && probe.Clamped)
                        || (baseline.Clamped && probe.KeptCharacters < baseline.KeptCharacters))
                    {
                        if (!baseline.Clamped)
                        {
                            lower = widths[group];
                        }

                        continue;
                    }

                    if (!baseline.Clamped)
                    {
                        upper = widths[group];
                    }

                    if (probe.LineCount == baseline.LineCount && probe.Clamped == baseline.Clamped
                        && (!baseline.Clamped || probe.KeptCharacters == baseline.KeptCharacters)
                        && probe.Variances[group] < bestVariance - 0.0001)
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

    private sealed class BalanceProbe(double width, int clamp, double[]? widths = null, bool balanceClamped = false)
    {
        public bool Trial { get; set; } = widths is not null;

        public bool IncludesClamp => clamp > 0;

        public bool Clamped { get; private set; }

        public int KeptCharacters { get; private set; }

        public double WidthAt(int group, int line) => widths is not null && group < widths.Length && (!balanceClamped || line != clamp - 1)
            ? widths[group] : width;

        public int LineCount { get; private set; }

        public uint Breaks { get; private set; }

        public int GroupCount { get; private set; }

        public double[] Variances { get; } = new double[MaxBalanceProbeLines];

        public void Read(List<LineSpan> lines, List<(TextBox Owner, int Index)> fragments, List<ImageBox> images,
            List<InlineBox> atomics, ComputedStyle? style, FloatShapeAxes axes, double height, bool clamped = false)
        {
            Breaks = 0;
            KeptCharacters = 0;
            Clamped = clamped;
            GroupCount = 0;
            Array.Clear(Variances);
            LineCount = Clamped ? clamp : lines.Count;
            if (!Clamped && LineCount > 0 && lines[^1].Top >= height)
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
                    if (Clamped && fragment.Text != EllipsisText)
                    {
                        foreach (var character in fragment.Text)
                        {
                            if (!char.IsWhiteSpace(character))
                            {
                                KeptCharacters++;
                            }
                        }
                    }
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
