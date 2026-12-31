// SPDX-License-Identifier: Apache-2.0
using Starling.Css.CounterStyle;
using Starling.Dom;

namespace Starling.Css.Cascade;

// An extends or fallback reference starts at the defining tree, even when
// a nested shadow tree supplies the list item that uses the rule.
internal sealed class ScopedCounterStyles
{
    private readonly Dictionary<ShadowRoot, CounterStyleResolver>? _trees;

    internal ScopedCounterStyles(IEnumerable<(CounterStyleRule Rule, ShadowRoot? Scope)> definitions)
    {
        List<CounterStyleRule>? global = null;
        Dictionary<ShadowRoot, List<CounterStyleRule>>? scoped = null;
        foreach (var (rule, scope) in definitions)
        {
            if (scope is null)
            {
                (global ??= []).Add(rule);
                continue;
            }

            scoped ??= new(ReferenceEqualityComparer.Instance);
            if (!scoped.TryGetValue(scope, out var local))
            {
                scoped.Add(scope, local = []);
            }
            local.Add(rule);
        }

        Document = global is null ? CounterStyleResolver.Default : new CounterStyleResolver(global);
        if (scoped is null)
        {
            return;
        }

        _trees = new(ReferenceEqualityComparer.Instance);
        var path = new Stack<ShadowRoot>();
        foreach (var root in scoped.Keys)
        {
            var parent = Find(root, path);
            while (path.TryPop(out var scope))
            {
                if (scoped.TryGetValue(scope, out var styles))
                {
                    parent = new CounterStyleResolver(styles, parent);
                }
                _trees.Add(scope, parent);
            }
        }
    }

    internal CounterStyleResolver Document { get; }

    internal CounterStyleResolver Find(ShadowRoot? root, Stack<ShadowRoot>? path = null)
    {
        if (_trees is not null)
        {
            for (var scope = root; scope is not null; scope = scope.Host.GetRootNode(default) as ShadowRoot)
            {
                if (_trees.TryGetValue(scope, out var resolver))
                {
                    return resolver;
                }
                path?.Push(scope);
            }
        }
        return Document;
    }
}
