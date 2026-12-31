// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Css.Parser;

namespace Starling.Css.Selectors;

/// <summary>What the rules around a selector declare that its parse needs.</summary>
public sealed record SelectorParseContext
{
    /// <summary>A context with no namespace prefix or parent style rule.</summary>
    public static SelectorParseContext Default { get; } = new();

    /// <summary>CSS Namespaces 3 §3: each prefix a sheet's <c>@namespace</c>
    /// rules declare, mapped to its namespace URI. The empty key holds the
    /// default namespace. Any other prefix makes a selector invalid.</summary>
    public IReadOnlyDictionary<string, string> Namespaces { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>What <c>&amp;</c> stands for: the parent selectors inside a
    /// nested style rule, <c>:where(:scope)</c> inside <c>@scope</c>, or null
    /// at the top level where only an explicit <c>&amp;</c> refers to the scope.</summary>
    public SimpleSelector? Nesting { get; init; }

    /// <summary>CSS Cascade 6 §2.5: whether an explicit <c>:scope</c>, like
    /// <c>&amp;</c>, keeps a relative selector from taking
    /// <see cref="Nesting"/> as its implied start, as in the style rules
    /// directly inside <c>@scope</c>.</summary>
    public bool ScopeAnchors { get; init; }

    internal SelectorParseContext InScope()
        => this with { Nesting = NestingSelector.Instance, ScopeAnchors = true };

    // Conditional blocks synthesized for @import contain a separate sheet.
    internal SelectorParseContext InGroup(AtRule rule) => rule.FromImport ? ForRules(rule.Rules) : this;

    /// <summary>CSS Namespaces 3 §3: the context of a sheet's top-level
    /// style rules, with the prefixes its <c>@namespace</c> rules declare.</summary>
    internal static SelectorParseContext ForRules(IReadOnlyList<CssRule> rules)
    {
        Dictionary<string, string>? namespaces = null;
        foreach (var rule in rules)
        {
            // Discarded at-rules do not close the namespace prelude. A
            // wrapped import still occupies the position of its @import.
            if (rule is not AtRule at)
            {
                break;
            }
            if (at.FromImport)
            {
                continue;
            }
            if (at.HasBlock && AtRuleNames.TopLevelBlocks.Contains(at.Name))
            {
                break;
            }
            if (at.Name.Equals("namespace", StringComparison.OrdinalIgnoreCase)
                && NamespaceRuleParser.TryParse(at, out var prefix, out var uri))
            {
                (namespaces ??= new(StringComparer.Ordinal))[prefix] = uri;
            }
        }

        return namespaces is null
            ? Default
            : new SelectorParseContext { Namespaces = namespaces.ToFrozenDictionary(StringComparer.Ordinal) };
    }
}
