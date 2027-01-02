// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Grid;

internal sealed partial class GridLayout
{
    // CSS Grid 2 §9. The parent sizes its tracks from the items inside a
    // subgrid. Their placement is known before those tracks have geometry.
    private TrackContributions MeasureSubgrid(Box.Box item, AxisSpec placement, bool horizontal, bool needMinima,
        GridLineNames? names, int origin, double gap, double width, ParentTrackSpan? columns = null, bool? horizontalStack = null)
    {
        var span = new ParentTrackSpan([], [], placement.Start ?? 0, placement.Span)
        {
            LineNames = placement.Start.HasValue ? names : null,
            ExplicitStart = origin,
            NominalGap = gap,
        };
        var inherited = horizontal ? new SubgridTracks { Columns = span } : new SubgridTracks { Columns = columns, Rows = span };
        var result = new TrackContributions(horizontal, placement.Span, needMinima);
        Layout(item, width, horizontal ? _block.ClampedHeight(item, null) : null,
            inherited with { HorizontalStack = horizontalStack }, result);
        var rows = horizontal == IsVertical(Keyword(item.Style, PropertyId.WritingMode));
        var gapId = rows ? PropertyId.RowGap : PropertyId.ColumnGap;
        var halfDifference = item.Style!.Get(gapId) is CssKeyword { Name: "normal" }
            ? 0 : (ResolveGap(item.Style, gapId, 0) - gap) / 2;
        var leading = horizontal
            ? item.Margin.Left + item.Border.Left + item.Padding.Left
            : item.Margin.Top + item.Border.Top + item.Padding.Top;
        var trailing = horizontal
            ? item.Margin.Right + item.Border.Right + item.Padding.Right
            : item.Margin.Bottom + item.Border.Bottom + item.Padding.Bottom;
        result.Inflate(leading, trailing, halfDifference);
        return result;
    }

    private static bool HasIntrinsicTrack(TrackDef[] tracks, int start, int span)
    {
        for (var i = start; i < start + span && i < tracks.Length; i++)
        {
            if (tracks[i] is not { MinKind: SizeKind.Px, MaxKind: SizeKind.Px } and not { Collapsed: true })
            {
                return true;
            }
        }
        return false;
    }

    private static bool NeedIntrinsicMinima(TrackDef[] tracks, double? available)
        => available.HasValue || Array.Exists(tracks, static t => t.MaxKind is SizeKind.FitContent or SizeKind.MinContent
            || t.MinKind is SizeKind.MinContent or SizeKind.Auto);

    private readonly record struct TrackInput(int First, int Last, int Span, double Minimum, double MinContent,
        double Maximum, double WithoutAuto, bool WholeSubgrid = false)
    {
        public (int Start, int Span) EdgeCoverage(int tracks)
        {
            if (First == 0 && Last + Span == tracks && First != Last)
            {
                // An item covering an entire auto-placed subgrid inherits
                // both accumulated insets. Its placement span stays local.
                return WholeSubgrid ? (0, tracks) : (-1, Span);
            }
            return (Last + Span == tracks ? Last : First, Span);
        }
    }

    private sealed partial class TrackContributions(bool horizontal, int count, bool needMinima)
    {
        private readonly List<TrackInput> _items = [];
        private bool _mixedSpans;
        private Dictionary<(int First, int Last, int Span, bool Whole), int>? _automatic;
        private int TrackCount => count;
        public bool Horizontal => horizontal;
        public bool NeedMinima => needMinima;
        public TrackDef[]? Tracks { get; init; }
        public double Gap { get; set; }

        // css-grid-2 §6.6: the stretch fit into a grid area whose tracks all
        // have a fixed max sizing function, minus the item's outer edges.
        public double AutomaticMinimumLimit(AxisSpec spec, double outside)
        {
            if (Tracks is not { } tracks || spec.Start is null && spec.Span != tracks.Length)
            {
                return double.PositiveInfinity;
            }

            var start = spec.Start ?? 0;
            if (start < 0 || start > tracks.Length - spec.Span || !SpansAutoMin(tracks, start, spec.Span))
            {
                return double.PositiveInfinity;
            }

            var total = 0d;
            for (var t = start; t < start + spec.Span; t++)
            {
                var track = tracks[t];
                if (track.Collapsed || track.MaxKind != SizeKind.Px)
                {
                    return double.PositiveInfinity;
                }

                total += track.Max;
            }

            total += Gap * Math.Max(0, spec.Span - 1);
            return Math.Max(0, total - outside);
        }

        public void Add(AxisSpec spec, double minimum, double maximum, double? minContent = null, double? withoutAuto = null)
        {
            if (spec.Span > count)
            {
                return;
            }
            Store(new TrackInput(spec.Start ?? 0, spec.Start ?? count - spec.Span, spec.Span,
                minimum, minContent ?? minimum, maximum, withoutAuto ?? minimum));
        }

        public void Project(TrackContributions child, int? start)
        {
            foreach (var item in child._items)
            {
                // Grid 3 §3.4.1. Automatic placement of the subgrid removes
                // the child's parent-axis restriction after edge adjustment.
                Store(item with
                {
                    First = start + item.First ?? 0,
                    Last = start + item.Last ?? count - item.Span,
                    WholeSubgrid = start.HasValue
                        ? item.WholeSubgrid && child.TrackCount == count
                        : item.Span == child.TrackCount,
                });
            }
        }

        private void Store(TrackInput item)
        {
            _mixedSpans |= _items.Count != 0 && _items[0].Span != item.Span;
            // Only the largest of identically placed automatic items can
            // affect any candidate track. Avoid item × track scans.
            if (item.First != item.Last)
            {
                _automatic ??= [];
                var key = (item.First, item.Last, item.Span, item.WholeSubgrid);
                if (_automatic.TryGetValue(key, out var index))
                {
                    var previous = _items[index];
                    _items[index] = item with
                    {
                        Minimum = Math.Max(previous.Minimum, item.Minimum),
                        MinContent = Math.Max(previous.MinContent, item.MinContent),
                        Maximum = Math.Max(previous.Maximum, item.Maximum),
                        WithoutAuto = Math.Max(previous.WithoutAuto, item.WithoutAuto),
                    };
                    return;
                }

                _automatic.Add(key, _items.Count);
            }
            _items.Add(item);
        }

        public void Inflate(double leading, double trailing, double halfDifference)
        {
            if (_items.Count == 0)
            {
                // An empty subgrid still contributes its own box edges.
                Add(new AxisSpec(0, count), 0, 0);
            }
            if (leading == 0 && trailing == 0 && halfDifference == 0)
            {
                return;
            }

            AddEdgeSpans(leading, trailing);
            // CSSWG #13983. A subgrid reserves its insets and the extra
            // space on both sides of each gutter, even on vacant tracks.
            if (count > 1)
            {
                // A gutter increases intrinsic size. It can overhang an
                // empty track under a definite constraint, unlike padding.
                var gutter = Math.Max(0, halfDifference);
                if (leading + halfDifference > 0)
                {
                    Add(new AxisSpec(0, 1), -gutter, 0, minContent: 0);
                }
                if (trailing + halfDifference > 0)
                {
                    Add(new AxisSpec(count - 1, 1), -gutter, 0, minContent: 0);
                }
                if (count > 2 && halfDifference > 0)
                {
                    Store(new TrackInput(1, count - 2, 1, -2 * gutter, 0, 0, -2 * gutter));
                }
            }
#if STARLING_BLOOD_ENGINE
            const int stride = 5;
            Span<double> packed = _items.Count <= 32 ? stackalloc double[_items.Count * stride] : new double[_items.Count * stride];
            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                var index = i * stride;
                var (start, span) = item.EdgeCoverage(count);
                packed[index] = start;
                packed[index + 1] = span;
                packed[index + 2] = item.Minimum;
                packed[index + 3] = item.MinContent;
                packed[index + 4] = item.Maximum;
            }
            if (Starling.Codecs.BloodNative.TryGridInflate(packed, count, leading, trailing, halfDifference))
            {
                for (var i = 0; i < _items.Count; i++)
                {
                    var index = i * stride;
                    _items[i] = _items[i] with
                    {
                        Minimum = packed[index + 2],
                        MinContent = packed[index + 3],
                        Maximum = packed[index + 4],
                        WithoutAuto = _items[i].WithoutAuto + (packed[index + 2] - _items[i].Minimum),
                    };
                }
                return;
            }
#endif
            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                var (start, span) = item.EdgeCoverage(count);
                var extra = start == -1 ? Math.Max(leading, trailing) + halfDifference
                    : (start == 0 ? leading : halfDifference) + (start + span == count ? trailing : halfDifference);
                _items[i] = item with
                {
                    Minimum = item.Minimum + extra,
                    MinContent = item.MinContent + extra,
                    Maximum = item.Maximum + extra,
                    WithoutAuto = item.WithoutAuto + extra,
                };
            }
        }

        // Empty edge tracks can absorb part of the inset. Add the §9
        // hypothetical spans from the nearest occupied track to each edge.
        private void AddEdgeSpans(double leading, double trailing)
        {
            var first = count;
            var end = 0;
            foreach (var item in _items)
            {
                first = Math.Min(first, item.First);
                end = Math.Max(end, item.Last + item.Span);
            }

            if ((first == 0 || leading == 0) && (end == count || trailing == 0))
            {
                return;
            }

            var size = _items.Count;
            for (var i = 0; i < size; i++)
            {
                var item = _items[i];
                if (first > 0 && leading != 0 && item.First == first)
                {
                    Store(item with { First = 0, Last = 0, Span = first + item.Span });
                }
                if (end < count && trailing != 0 && item.Last + item.Span == end)
                {
                    Store(item with { First = item.Last, Span = count - item.Last });
                }
            }
        }

    }
}
