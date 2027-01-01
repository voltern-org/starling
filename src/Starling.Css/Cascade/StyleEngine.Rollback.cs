// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

public sealed partial class StyleEngine
{
    // Keep a frame's search independent from every other frame's rollbacks.
    internal sealed record Rollback(CascadedValue Winner, CascadedValue[] Competing);

    // The animation origin collapses into the author origin for revert.
    // Match the two earlier origins only when a keyframe calls for them.
    // Its custom properties and writing mode still come from the full style.
    internal CssValue RevertAnimationOrigin(
        Element element,
        PseudoElement? pseudo,
        PropertyId property,
        ComputedStyle style,
        ComputedStyle? parent,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties)
    {
        var scratch = MatchScratch.Rent();
        try
        {
            GatherEarlierOrigins(element, pseudo, style, scratch);
            var mode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
            var direction = (style.Get(PropertyId.Direction) as CssKeyword)?.Name ?? "ltr";
            MergeLogicalIntoPhysical(scratch.Candidates, LogicalToPhysical(mode, direction));
            if (scratch.Candidates.TryGetValue(property, out var candidates) && Strongest(candidates) is { } best)
            {
                var scope = new ArbitrarySubstitution.Scope(customProperties, element, CustomPropertyRegistrations);
                return ResolveSpecialKeywords(best, property, parent, scratch.Candidates, ref scope, out _);
            }

            return DefaultForProperty(property, parent);
        }
        finally
        {
            MatchScratch.Return(scratch);
        }
    }

    internal IReadOnlyList<CssComponentValue> RevertCustomAnimationOrigin(Element element, string name)
    {
        var scratch = MatchScratch.Rent();
        try
        {
            GatherEarlierOrigins(element, null, null, scratch);
            return scratch.CustomCandidates.TryGetValue(name, out var candidates)
                ? WinningCustomDeclaration(candidates)
                : UnsetTokens;
        }
        finally
        {
            MatchScratch.Return(scratch);
        }
    }

    private static IReadOnlyList<CssComponentValue> WinningCustomDeclaration(List<CustomPropertyValue> candidates)
    {
        var best = Strongest(candidates);
        RollbackSearch<CustomPropertyValue>? search = null;
        while (best is not null && PropertyRegistry.CssWideKeyword(best.Value)
            is ("revert" or "revert-layer" or "revert-rule") and var revert)
        {
            search ??= new RollbackSearch<CustomPropertyValue>(candidates);
            best = search.Previous(revert);
        }

        return best?.Value ?? UnsetTokens;
    }

    private void GatherEarlierOrigins(Element element, PseudoElement? pseudo, ComputedStyle? elementStyle, MatchScratch scratch)
    {
        var context = InteractionContext ?? SelectorMatchContext.Default;
        if (pseudo is { } target)
        {
            context = PseudoContext(context, target, null, elementStyle);
        }
        context = context.WithShadowHost((element.GetRootNode(default) as ShadowRoot)?.Host);
        var matched = MatchedStyleKey.Rent();
        try
        {
            foreach (var sheet in _documentSheets)
            {
                if (sheet.Origin != StyleOrigin.Author && _sheetIndexes.TryGetValue(sheet, out var index))
                {
                    GatherFromIndexedRules(index, sheet.Origin, element, context, matched, _layerOrders[sheet.Origin],
                        OwnTreeContextRank, scratch.Entries, scratch.Seen, cache: null);
                }
            }

            var order = 0;
            var restrictions = PseudoProperties.RestrictedSet(pseudo);
            for (var i = 0; i < matched.Count; i++)
            {
                ref readonly var block = ref matched[i];
                AddDeclarations(element, block.Declarations, block.Origin, inline: false, block.Specificity,
                    scratch.Candidates, scratch.CustomCandidates, ref order, block.LayerIndex, block.LayerPath,
                    block.ContextRank, block.ScopeProximity, restrictions);
            }
        }
        finally
        {
            MatchedStyleKey.Return(matched);
        }
    }

    private static T? Strongest<T>(List<T> candidates) where T : class, ICascadeCandidate<T>
    {
        T? best = null;
        foreach (var candidate in candidates)
        {
            if (best is null || candidate.IsStrongerThan(best))
            {
                best = candidate;
            }
        }

        return best;
    }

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
