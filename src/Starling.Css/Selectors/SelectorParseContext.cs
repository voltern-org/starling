// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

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

    /// <summary>CSS Namespaces 3 §3: the context of a sheet's top-level
    /// style rules, with the prefixes its <c>@namespace</c> rules declare.</summary>
    internal static SelectorParseContext ForRules(IReadOnlyList<CssRule> rules)
    {
        Dictionary<string, string>? namespaces = null;
        foreach (var rule in rules)
        {
            // Namespaces precede style and grouping rules. A wrapped
            // import still occupies the position of its @import.
            if (rule is AtRule { FromImport: true })
            {
                continue;
            }
            if (rule is not AtRule { HasBlock: false, Name: var name } at)
            {
                break;
            }
            if (name.Equals("import", StringComparison.OrdinalIgnoreCase)
                || name.Equals("layer", StringComparison.OrdinalIgnoreCase)
                || name.Equals("charset", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!name.Equals("namespace", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string? prefix = null;
            string? uri = null;
            foreach (var value in at.Prelude)
            {
                switch (value)
                {
                    case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                        break;
                    case CssTokenValue { Token: { Type: CssTokenType.Ident } ident } when prefix is null && uri is null:
                        prefix = ident.Value;
                        break;
                    case CssTokenValue { Token: { Type: CssTokenType.Url or CssTokenType.String } url } when uri is null:
                        uri = url.Value;
                        break;
                    case CssFunction { Name: var function } url when uri is null && function.Equals("url", StringComparison.OrdinalIgnoreCase)
                        && url.Values.FirstOrDefault(v => v is CssTokenValue { Token.Type: CssTokenType.String }) is CssTokenValue { Token: var text }:
                        uri = text.Value;
                        break;
                }
            }

            if (uri is not null)
            {
                (namespaces ??= new(StringComparer.Ordinal))[prefix ?? string.Empty] = uri;
            }
        }

        return namespaces is null
            ? Default
            : new SelectorParseContext { Namespaces = namespaces.ToFrozenDictionary(StringComparer.Ordinal) };
    }
}
