// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Selectors;

namespace Starling.Css.Cssom;

/// <summary>A live <c>@scope</c> grouping rule (CSS Cascade 6).</summary>
public sealed class CssomScopeRule : CssomGroupingRule
{
    private readonly AtRule _source;

    private CssomScopeRule(AtRule source, ScopePrelude prelude, CssomRuleContext children, SelectorParseContext selectors)
        : base(source.Rules, children, selectors.InScope())
    {
        _source = source;
        Start = prelude.Start is null ? null : SelectorSerializer.Serialize(prelude.Start);
        End = prelude.End is null ? null : SelectorSerializer.Serialize(prelude.End);
    }

    public override ushort Type => 0;

    /// <summary>The selector list for the scope roots, or null for an implicit root.</summary>
    public string? Start { get; }

    /// <summary>The selector list for the scope limits, or null when unrestricted.</summary>
    public string? End { get; }

    internal static CssomScopeRule? TryCreate(AtRule source, CssomRuleContext children, SelectorParseContext selectors)
    {
        try
        {
            var prelude = ScopePrelude.Parse(source.Prelude, selectors, forCssom: true);
            return new CssomScopeRule(source, prelude, children, selectors);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal override string Serialize()
    {
        var start = Start is null ? string.Empty : $" ({Start})";
        var end = End is null ? string.Empty : $" to ({End})";
        return CssomText.Block($"@scope{start}{end}", ChildTexts());
    }

    private protected override CssRule BuildCascadeRule() => _source with { Rules = ChildCascadeRules() };
}
