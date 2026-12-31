// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Grid;

internal sealed partial class GridLayout
{
    private enum Constraint { Definite, MinContent, MaxContent }

    private sealed partial class TrackContributions
    {
        public double? Resolve(TrackDef[] defs, double[] sizes, double[] limits, double gap, Constraint constraint)
        {
            if (_items.Count > 1 && _mixedSpans)
            {
                _items.Sort(static (a, b) => a.Span.CompareTo(b.Span));
            }

#if STARLING_BLOOD_ENGINE
            if (_items.Count > 0 && TryResolveNative(defs, sizes, limits, gap, constraint, out var fraction))
            {
                return fraction;
            }
#endif
            new IntrinsicSizing(defs, sizes, limits, gap, constraint).Resolve(_items);
            return null;
        }

#if STARLING_BLOOD_ENGINE
        private bool TryResolveNative(TrackDef[] defs, double[] sizes, double[] limits, double gap,
            Constraint constraint, out double? fraction)
        {
            fraction = null;
            // Keep the input sizes untouched until Blood confirms all
            // phases completed. A trapped call falls back to managed code.
            const int trackStride = 9;
            const int itemStride = 7;
            Span<double> tracks = defs.Length <= 16 ? stackalloc double[defs.Length * trackStride] : new double[defs.Length * trackStride];
            Span<double> items = _items.Count <= 16 ? stackalloc double[_items.Count * itemStride] : new double[_items.Count * itemStride];
            for (var i = 0; i < defs.Length; i++)
            {
                ref readonly var track = ref defs[i];
                var t = i * trackStride;
                tracks[t] = track.Collapsed ? 6 : (int)track.MinKind;
                tracks[t + 1] = track.Collapsed ? 6 : (int)track.MaxKind;
                tracks[t + 2] = track.Min;
                tracks[t + 3] = track.Max;
            }

            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                var p = i * itemStride;
                items[p] = item.First;
                items[p + 1] = item.Last;
                items[p + 2] = item.Span;
                items[p + 3] = item.Minimum;
                items[p + 4] = item.MinContent;
                items[p + 5] = item.Maximum;
                items[p + 6] = item.WithoutAuto;
            }
            if (!Starling.Codecs.BloodNative.TryGridIntrinsic(tracks, items, gap, (int)constraint))
            {
                return false;
            }

            for (var i = 0; i < defs.Length; i++)
            {
                sizes[i] = tracks[i * trackStride + 4];
                limits[i] = tracks[i * trackStride + 5];
            }
            if (constraint == Constraint.MaxContent && tracks[6] >= 0)
            {
                fraction = tracks[6];
            }
            return true;
        }
#endif

        public static double FlexFraction(TrackDef[] defs, double[] sizes, double[] limits, double gap,
            TrackContributions? contributions)
        {
            var fraction = 0d;
            for (var t = 0; t < defs.Length; t++)
            {
                if (defs[t].MaxKind == SizeKind.Fr && !defs[t].Collapsed)
                {
                    fraction = Math.Max(fraction, sizes[t] / Math.Max(1, defs[t].Max));
                }
            }
            if (contributions is null)
            {
                return fraction;
            }

            foreach (var item in contributions._items)
            {
                var space = item.Maximum - gap * (item.Span - 1);
                for (var start = item.First; start <= item.Last; start++)
                {
                    fraction = ItemFraction(start, item.Span, defs, sizes, limits, space, fraction);
                }
            }
            return fraction;
        }

        // CSS Grid 2 §12.7.1. Each pass lowers the hypothetical fraction.
        // Tracks whose minima required more than the previous fraction stay frozen.
        private static double ItemFraction(int start, int span, TrackDef[] defs, double[] sizes, double[] limits,
            double space, double floor)
        {
            var upper = double.PositiveInfinity;
            for (var pass = 0; pass < span; pass++)
            {
                var leftover = space;
                var factors = 0d;
                var required = 0d;
                for (var t = start; t < start + span; t++)
                {
                    ref readonly var track = ref defs[t];
                    if (track.Collapsed)
                    {
                        return floor;
                    }
                    if (track.MaxKind != SizeKind.Fr)
                    {
                        leftover -= limits[t];
                    }
                    else if (track.Max == 0 || sizes[t] / track.Max > upper)
                    {
                        leftover -= sizes[t];
                    }
                    else
                    {
                        factors += track.Max;
                        required = Math.Max(required, sizes[t] / track.Max);
                    }
                }
                if (factors == 0)
                {
                    return floor;
                }
                upper = leftover / Math.Max(1, factors);
                if (upper <= floor)
                {
                    return floor;
                }
                if (upper >= required)
                {
                    return upper;
                }
            }
            return floor;
        }
    }

    // CSS Grid 2 §12.4–5. The managed path also handles hosts without
    // the native engine. All same-span items see the same starting sizes.
    private sealed class IntrinsicSizing(TrackDef[] defs, double[] sizes, double[] limits, double gap, Constraint constraint)
    {
        private enum Phase { Minimum, ContentMinimum, LimitedMaximum, MaximumMinimum, IntrinsicLimit, MaximumLimit }
        private enum Round { Affected, Other, Preferred, All }

        private struct Growth
        {
            public double Planned;
            public double Incurred;
            public bool Unbounded;
        }

        private readonly Growth[] _growth = new Growth[defs.Length];

        public void Resolve(List<TrackInput> items)
        {
            var flexible = false;
            for (var t = 0; t < defs.Length; t++)
            {
                ref readonly var d = ref defs[t];
                _growth[t].Planned = -1;
                if (d.Collapsed)
                {
                    continue;
                }
                flexible |= d.MaxKind == SizeKind.Fr;
                sizes[t] = d.MinKind == SizeKind.Px ? d.Min : 0;
                limits[t] = d.MaxKind == SizeKind.Px ? Math.Max(sizes[t], d.Max) : double.PositiveInfinity;
            }

            var i = 0;
            while (i < items.Count && items[i].Span == 1)
            {
                var item = items[i++];
                for (var t = item.First; t <= item.Last; t++)
                {
                    Single(item, t);
                }
            }
            while (i < items.Count)
            {
                var first = i;
                var span = items[i].Span;
                while (i < items.Count && items[i].Span == span)
                {
                    i++;
                }
                Group(items, first, i, flexible: false);
            }

            if (flexible)
            {
                Group(items, 0, items.Count, flexible: true);
            }
            for (var t = 0; t < defs.Length; t++)
            {
                limits[t] = double.IsPositiveInfinity(limits[t]) ? sizes[t] : Math.Max(sizes[t], limits[t]);
            }
        }

        private void Single(TrackInput item, int t)
        {
            ref readonly var d = ref defs[t];
            if (d.Collapsed || d.MaxKind == SizeKind.Fr)
            {
                return;
            }

            var minimum = item.Minimum;
            if (constraint != Constraint.Definite)
            {
                var limited = d.MaxKind is SizeKind.Px or SizeKind.FitContent
                    ? Math.Min(item.MinContent, d.Max) : item.MinContent;
                minimum = Math.Max(minimum, limited);
            }

            sizes[t] = Math.Max(sizes[t], d.MinKind switch
            {
                SizeKind.Auto => minimum,
                SizeKind.MinContent => item.MinContent,
                SizeKind.MaxContent => item.Maximum,
                _ => d.Min,
            });
            var limit = double.IsPositiveInfinity(limits[t]) ? 0 : limits[t];
            var target = d.MaxKind switch
            {
                SizeKind.Px => d.Max,
                SizeKind.MinContent => item.MinContent,
                SizeKind.FitContent => Math.Min(item.Maximum, d.Max),
                _ => item.Maximum,
            };
            limits[t] = Math.Max(sizes[t], Math.Max(limit, target));
        }

        private void Group(List<TrackInput> items, int first, int end, bool flexible)
        {
            for (var phase = Phase.Minimum; phase <= Phase.MaximumLimit; phase++)
            {
                if (phase == Phase.LimitedMaximum && constraint != Constraint.MaxContent)
                {
                    continue;
                }
                if (flexible && phase >= Phase.IntrinsicLimit)
                {
                    break;
                }
                for (var i = first; i < end; i++)
                {
                    var item = items[i];
                    for (var start = item.First; start <= item.Last; start++)
                    {
                        Accommodate(item, start, phase, flexible);
                    }
                }

                for (var t = 0; t < defs.Length; t++)
                {
                    ref var growth = ref _growth[t];
                    if (growth.Planned >= 0)
                    {
                        if (phase < Phase.IntrinsicLimit)
                        {
                            sizes[t] += growth.Planned;
                        }
                        else
                        {
                            growth.Unbounded = phase == Phase.IntrinsicLimit && double.IsPositiveInfinity(limits[t]);
                            limits[t] = Size(t, phase) + growth.Planned;
                        }
                        growth.Planned = -1;
                    }
                    if (phase == Phase.MaximumMinimum)
                    {
                        limits[t] = Math.Max(sizes[t], limits[t]);
                    }
                    if (phase == Phase.MaximumLimit)
                    {
                        growth.Unbounded = false;
                    }
                }
            }
        }

        private double Size(int t, Phase phase)
            => phase >= Phase.IntrinsicLimit && !double.IsPositiveInfinity(limits[t]) ? limits[t] : sizes[t];

        private bool Affected(int t, Phase phase, bool flexible)
        {
            ref readonly var d = ref defs[t];
            if (d.Collapsed || (d.MaxKind == SizeKind.Fr) != flexible)
            {
                return false;
            }
            return phase switch
            {
                Phase.Minimum => d.MinKind != SizeKind.Px,
                Phase.ContentMinimum => d.MinKind is SizeKind.MinContent or SizeKind.MaxContent,
                Phase.LimitedMaximum => d.MinKind is SizeKind.Auto or SizeKind.MaxContent,
                Phase.MaximumMinimum => d.MinKind == SizeKind.MaxContent,
                Phase.IntrinsicLimit => d.MaxKind is not (SizeKind.Px or SizeKind.Fr),
                _ => d.MaxKind is SizeKind.Auto or SizeKind.MaxContent or SizeKind.FitContent,
            };
        }

        private void Accommodate(TrackInput item, int start, Phase phase, bool flexible)
        {
            var end = start + item.Span;
            var occupied = gap * (item.Span - 1);
            var limit = occupied;
            var hasFlexible = false;
            var hasAuto = false;
            var affected = false;
            for (var t = start; t < end; t++)
            {
                ref readonly var d = ref defs[t];
                if (d.Collapsed)
                {
                    return;
                }
                hasFlexible |= d.MaxKind == SizeKind.Fr;
                hasAuto |= d.MinKind == SizeKind.Auto;
                limit += d.MaxKind is SizeKind.Px or SizeKind.FitContent ? d.Max : double.PositiveInfinity;
                occupied += Size(t, phase);
                affected |= Affected(t, phase, flexible);
                _growth[t].Incurred = 0;
            }
            if (!affected || hasFlexible != flexible)
            {
                return;
            }

            var minimum = hasAuto && (!hasFlexible || item.Span == 1) ? item.Minimum : item.WithoutAuto;
            var contribution = phase switch
            {
                Phase.Minimum when constraint == Constraint.Definite => minimum,
                Phase.Minimum => Math.Max(minimum, Math.Min(item.MinContent, limit)),
                Phase.ContentMinimum or Phase.IntrinsicLimit => item.MinContent,
                Phase.LimitedMaximum => Math.Max(minimum, Math.Min(item.Maximum, limit)),
                _ => item.Maximum,
            };
            var remaining = contribution - occupied;
            for (var round = Round.Affected; round <= Round.All && remaining > 0; round++)
            {
                if ((round == Round.Other && flexible) || (round == Round.All && phase >= Phase.IntrinsicLimit))
                {
                    continue;
                }
                remaining = Fill(start, end, phase, flexible, round, remaining);
            }

            for (var t = start; t < end; t++)
            {
                ref var growth = ref _growth[t];
                if (growth.Incurred > 0 || Affected(t, phase, flexible))
                {
                    growth.Planned = Math.Max(growth.Planned, growth.Incurred);
                }
            }
        }

        private double Room(int t, Phase phase, bool flexible, Round round, double space)
        {
            var affected = Affected(t, phase, flexible);
            if ((round == Round.Other) == affected)
            {
                return 0;
            }
            ref readonly var d = ref defs[t];
            var used = Size(t, phase) + _growth[t].Incurred;
            if (round is Round.Affected or Round.Other)
            {
                var room = phase >= Phase.IntrinsicLimit && _growth[t].Unbounded ? space : Math.Min(space, limits[t] - used);
                return d.MaxKind == SizeKind.FitContent ? Math.Min(room, d.Max - used) : room;
            }
            if (round == Round.Preferred)
            {
                if (d.MaxKind is SizeKind.Px or SizeKind.Fr
                    || ((phase is Phase.LimitedMaximum or Phase.MaximumMinimum) && d.MaxKind == SizeKind.MinContent))
                {
                    return 0;
                }
                if (d.MaxKind == SizeKind.FitContent)
                {
                    return d.Max - used;
                }
            }
            return space;
        }

        private double Fill(int start, int end, Phase phase, bool flexible, Round round, double space)
        {
            for (var pass = start; pass < end && space > 0; pass++)
            {
                var count = 0;
                var factors = 0d;
                for (var t = start; t < end; t++)
                {
                    if (Room(t, phase, flexible, round, space) > 0)
                    {
                        count++;
                        if (flexible)
                        {
                            factors += defs[t].Max;
                        }
                    }
                }
                if (count == 0)
                {
                    break;
                }

                var residual = Math.Max(0, 1 - factors) / count;
                var assigned = 0d;
                var froze = false;
                for (var t = start; t < end; t++)
                {
                    var room = Room(t, phase, flexible, round, space);
                    if (room <= 0)
                    {
                        continue;
                    }
                    var share = residual + (flexible ? defs[t].Max / Math.Max(1, factors) : 0);
                    var requested = space * share;
                    var amount = Math.Min(room, requested);
                    _growth[t].Incurred += amount;
                    assigned += amount;
                    froze |= amount < requested;
                }
                if (!froze)
                {
                    return 0;
                }
                if (assigned <= 0)
                {
                    break;
                }
                space -= assigned;
            }
            return space;
        }
    }
}
