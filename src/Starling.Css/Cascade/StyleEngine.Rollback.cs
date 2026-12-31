// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Cascade;

public sealed partial class StyleEngine
{
    // Keep a frame's search independent from every other frame's rollbacks.
    internal sealed record Rollback(CascadedValue Winner, CascadedValue[] Competing);

    // CSS Cascade 5 §7.3.4–6. A search is needed only when a winning value
    // rolls back, possibly after substitution. Order the candidates once,
    // including scope proximity and tree context, and keep discarded rules
    // out of the remainder of this property's search.
    private sealed class RollbackSearch<T> where T : class, ICascadeCandidate<T>
    {
        private const int Width = 6;
        private readonly T[] _ranked;
        private readonly int[] _rows;
        private int _current;

        public RollbackSearch(IReadOnlyList<T> candidates)
        {
            _ranked = [.. candidates];
            Array.Sort(_ranked, static (a, b) => a.IsStrongerThan(b) ? -1 : b.IsStrongerThan(a) ? 1 : 0);
            _rows = new int[checked(_ranked.Length * Width)];
            for (var i = 0; i < _ranked.Length; i++)
            {
                var candidate = _ranked[i];
                var at = i * Width;
                _rows[at] = (int)candidate.Origin;
                _rows[at + 1] = candidate.ContextRank;
                _rows[at + 2] = candidate.Inline ? 1 : 0;
                _rows[at + 3] = candidate.LayerIndex == LayerOrder.UnlayeredIndex ? int.MaxValue : candidate.LayerIndex;
                _rows[at + 4] = candidate.RuleOrder;
                // State 0 is available, 1 excluded and 2 a visited revert-rule.
            }
        }

        public T? Previous(string keyword)
        {
            var mode = keyword switch
            {
                "revert" => 1,
                "revert-layer" => 2,
                "revert-rule" => 3,
                _ => throw new ArgumentOutOfRangeException(nameof(keyword)),
            };
            var next =
#if STARLING_BLOOD_ENGINE
                Starling.Codecs.BloodNative.CssRollback(_rows, _current, mode) ??
#endif
                PreviousManaged(_rows, _current, mode);
            if (next <= 0)
            {
                return null;
            }

            _current = next - 1;
            return _ranked[_current];
        }

        private static int PreviousManaged(Span<int> rows, int current, int mode)
        {
            var at = current * Width;
            var winner = -1;
            for (var other = 0; other < rows.Length; other += Width)
            {
                var state = rows[other + 5];
                if (state == 1)
                {
                    continue;
                }

                var eligible = mode == 3
                    ? other > at && rows[other + 4] != rows[at + 4]
                    : rows[other] < rows[at] || mode == 2 && rows[other] == rows[at] && EarlierLayer(rows, at, other);
                if (eligible && winner < 0)
                {
                    // An important revert-rule can lead to a normal revert
                    // that selects the first rule again (CSSWG issue 13916).
                    if (state == 2)
                    {
                        return -1;
                    }
                    winner = other / Width + 1;
                }
                else if (!eligible && state == 0)
                {
                    rows[other + 5] = other == at && mode == 3 ? 2 : 1;
                }
            }

            return winner;
        }

        private static bool EarlierLayer(ReadOnlySpan<int> rows, int at, int other)
        {
            if (rows[other + 1] != rows[at + 1])
            {
                return true;
            }
            if (rows[other + 2] != rows[at + 2])
            {
                return rows[at + 2] == 1;
            }

            return rows[other + 3] < rows[at + 3];
        }
    }
}
