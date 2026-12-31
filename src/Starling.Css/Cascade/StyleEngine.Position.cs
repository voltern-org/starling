// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

public sealed partial class StyleEngine
{
    private Dictionary<(ShadowRoot? Scope, string Name), PositionDefinition>? _positionRules;

    /// <summary>An active stylesheet or computed style can select a position fallback.</summary>
    public bool HasPositionFallbacks { get; private set; }

    private sealed record PositionDefinition(string Name, List<PropertyDeclaration> Properties)
    {
        public static PositionDefinition Parse(string name, AtRule rule)
        {
            List<PropertyDeclaration> properties = [];
            foreach (var declaration in rule.Declarations)
            {
                if (!declaration.Important && CssomPositionTryDescriptors.Allows(declaration.Name.ToLowerInvariant()))
                {
                    properties.AddRange(PropertyRegistry.Parse(declaration));
                }
            }
            return new(name, properties);
        }
    }

    /// <summary>Resolve a named position option in the tree of the declaration
    /// that references it, then compute its values against the candidate box.</summary>
    public ComputedStyle? ApplyPositionRule(string name, ComputedStyle style, Element? target, ComputedStyle? parent)
        => FindPositionRule(name, style, out var tree) is { } rule ? Apply(rule, tree, style, target, parent) : null;

    /// <summary>Identity of the declaration list for detecting changes to a remembered fallback.</summary>
    public IReadOnlyList<PropertyDeclaration>? PositionRuleDeclarations(string name, ComputedStyle style)
        => FindPositionRule(name, style, out _)?.Properties;

    private PositionDefinition? FindPositionRule(string name, ComputedStyle style, out ShadowRoot? tree)
    {
        var rules = _positionRules;
        if (rules is null)
        {
            rules = [];
            foreach (var (definition, root) in TreeDefinitions(static index => index.PositionRules))
            {
                rules[(root, definition.Name)] = definition;
            }
            _positionRules = rules;
        }
        tree = style.AnchorTree(PropertyId.PositionTryFallbacks);
        while (true)
        {
            if (rules.TryGetValue((tree, name), out var rule))
            {
                return rule;
            }
            if (tree is null)
            {
                return null;
            }
            tree = tree.Host.GetRootNode(default) as ShadowRoot;
        }
    }

    private static ComputedStyle Apply(PositionDefinition definition, ShadowRoot? tree, ComputedStyle style,
        Element? target, ComputedStyle? parent)
    {
        var scopes = style.NameScopes;
        Dictionary<PropertyId, CssValue> overrides = [];
        foreach (var declaration in definition.Properties)
        {
            var id = PhysicalProperty(style, declaration.Id);
            if (!style.CanApplyPositionFallback(id))
            {
                continue;
            }
            var value = target is null ? declaration.Value
                : ResolveKeyframeValue(declaration.Value, style.CustomProperties, target, style.LengthContext);
            var scope = tree;
            switch (value)
            {
                case CssKeyword { Name: "revert-layer" or "revert-rule" }:
                    overrides.Remove(id);
                    scopes = TreeNameScopes.With(scopes, id, style.AnchorTree(id));
                    continue;
                case CssKeyword { Name: "inherit" } when parent is not null:
                    value = parent.Get(id);
                    scope = parent.AnchorTree(id);
                    break;
                case null or CssPendingSubstitution or CssKeyword { Name: "initial" or "unset" or "inherit" or "revert" }:
                    value = PropertyRegistry.InitialValue(id);
                    break;
                default:
                    value = CssCalcResolver.ResolveProperty(id, value, style.LengthContext);
                    break;
            }
            overrides[id] = value;
            scopes = TreeNameScopes.With(scopes, id, scope);
        }
        var result = style.WithOverrides(overrides);
        return scopes == style.NameScopes ? result : result.WithAnimatedWillChange(result.AnimatedWillChange, scopes);
    }
}
