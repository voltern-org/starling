// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Selectors;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>CSS Cascade 6. The start and end of a scope, together with
/// the style sheet owner and any enclosing scope.</summary>
internal sealed class ScopeCondition(SelectorList? start, SelectorList? end, ScopeCondition? parent, Element? owner)
{
    public SelectorList? Start { get; } = start;
    public SelectorList? End { get; } = end;
    private ScopeCondition? Parent { get; } = parent;

    // An adopted sheet can have several containing trees. Use the tree
    // currently being matched, even when the subject is its shadow host.
    private Node? ImplicitRoot(Element subject, SelectorMatchContext context) => owner?.ParentNode switch
    {
        Element holder => holder,
        ShadowRoot root => root.Host,
        _ => (Node?)context.ShadowHost ?? subject.OwnerDocument,
    };

    /// <summary>A search over the ancestors of one subject. A scope's
    /// activation at a candidate depends on its enclosing scopes and limits,
    /// independently of which inner scope asked for it.</summary>
    internal readonly struct RootSearch(ScopeCondition scope, Element subject, SelectorMatchContext context)
    {
        // Only nested scopes can visit the same outer root more than once.
        // Without a memo, a long chain tries every possible subset of roots.
        private readonly Dictionary<(ScopeCondition, Node), bool>? _memo = scope.Parent is null ? null : [];

        public Node? ParentOf(Node node) => ReferenceEquals(node, context.ShadowHost) ? null : node.ParentNode switch
        {
            Element or Document => node.ParentNode,
            ShadowRoot { Host: var host } when ReferenceEquals(host, context.ShadowHost) => host,
            _ => null,
        };

        public bool IsActive(Node root) => Check(scope, root);

        private bool IsOuterActive(ScopeCondition outer, Node root)
        {
            if (!_memo!.TryGetValue((outer, root), out var active))
            {
                active = Check(outer, root);
                _memo.Add((outer, root), active);
            }
            return active;
        }

        private bool Check(ScopeCondition current, Node root)
        {
            if (current.Start is null && !ReferenceEquals(root, current.ImplicitRoot(subject, context)))
            {
                return false;
            }

            if (current.Parent is null)
            {
                return (current.Start is null || root is Element element && SelectorMatcher.Matches(current.Start, element, context))
                    && WithinLimits(current.End, root);
            }

            for (var outer = root; outer is not null; outer = ParentOf(outer))
            {
                if (IsOuterActive(current.Parent, outer)
                    && (current.Start is null || root is Element candidate
                        && SelectorMatcher.Matches(current.Start, candidate, context.WithScope(outer))))
                {
                    return WithinLimits(current.End, root);
                }
            }

            return false;
        }

        private bool WithinLimits(SelectorList? end, Node root)
        {
            if (end is null)
            {
                return true;
            }

            var limitContext = context.WithScope(root);
            for (Element? current = subject; current is not null; current = ParentOf(current) as Element)
            {
                if (SelectorMatcher.Matches(end, current, limitContext))
                {
                    return false;
                }
                if (ReferenceEquals(current, root))
                {
                    break;
                }
            }

            return true;
        }
    }
}
