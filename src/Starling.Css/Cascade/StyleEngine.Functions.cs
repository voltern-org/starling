// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

public sealed partial class StyleEngine
{
    private Dictionary<(ShadowRoot? Scope, string Name), CustomFunction>? _functions;
    private static readonly ConditionalWeakTable<AtRule, RuleCondition> FunctionConditions = new();

    // Global definitions use the same cascade order as keyframes. Resolve
    // a nested call from the definition's tree, not the caller's tree.
    internal CustomFunction? FindFunction(string name, ref ShadowRoot? tree)
    {
        var definitions = _functions;
        if (definitions is null)
        {
            definitions = [];
            foreach (var (definition, scope) in TreeDefinitions(static index => index.Functions))
            {
                definitions[(scope, definition.Name)] = definition;
            }
            _functions = definitions;
        }

        while (true)
        {
            if (definitions.TryGetValue((tree, name), out var function))
            {
                return function;
            }
            if (tree is null)
            {
                return null;
            }
            tree = tree.Host.GetRootNode(default) as ShadowRoot;
        }
    }

    private static void IndexFunctionQueries(SheetIndex index, IReadOnlyList<CssRule> rules)
    {
        foreach (var rule in rules)
        {
            if (rule is AtRule group && FunctionCondition(group) is { } condition)
            {
                foreach (var query in condition.ContainerQueries)
                {
                    index.HasStyleQueries |= query.QueriesStyle;
                    index.HasSizeQueries |= query.QueriesSize;
                    index.HasScrollQueries |= query.QueriesScroll;
                }
                IndexFunctionQueries(index, group.Rules);
            }
        }
    }

    internal bool MatchesFunctionGroup(AtRule group, Element element, ArbitrarySubstitution.IdentifierContext context)
        => FunctionCondition(group) is { } condition && ConditionsMatch([condition], element, context.Matching, context.Cache);

    private static RuleCondition? FunctionCondition(AtRule group)
    {
        if (FunctionConditions.TryGetValue(group, out var cached))
        {
            return cached;
        }
        var kind = group.Name.ToLowerInvariant() switch
        {
            "media" => RuleConditionKind.Media,
            "supports" => RuleConditionKind.Supports,
            "container" => RuleConditionKind.Container,
            _ => (RuleConditionKind?)null,
        };
        if (kind is null || !group.HasBlock)
        {
            return null;
        }
        return FunctionConditions.GetValue(group, rule => new RuleCondition(kind.Value, rule));
    }
}
