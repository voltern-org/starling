// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Selectors;

namespace Starling.Css.Cssom;

/// <summary>A live CSSOM style rule (CSSOM §6.4.3 CSSStyleRule) with a
/// mutable selector, declaration block and nested rules (CSS Nesting 1 §5.1).</summary>
public sealed class CssomStyleRule : CssomGroupingRule
{
    private readonly SelectorParseContext _selectors;
    private IReadOnlyList<CssComponentValue> _prelude;
    private string? _selectorText;

    /// <summary>A top-level rule that belongs to no sheet.</summary>
    public CssomStyleRule(string selectorText, CssomDeclarationBlock style)
        : base([], CssomRuleContext.StyleRule, SelectorParseContext.Default with { Nesting = NestingSelector.Instance })
    {
        ArgumentNullException.ThrowIfNull(style);
        _selectors = SelectorParseContext.Default;
        _prelude = CssParser.ParseStyleSheet($"{selectorText} {{ }}").Rules.OfType<StyleRule>().FirstOrDefault()?.Prelude ?? [];
        Style = style;
        Style.Owner = this;
        Style.Changed = Invalidate;
    }

    internal CssomStyleRule(StyleRule source, SelectorParseContext selectors)
        : base(source.NestedRulesOrEmpty, CssomRuleContext.StyleRule,
            selectors with { Nesting = NestingSelector.Instance, ScopeAnchors = false })
    {
        _selectors = selectors;
        _prelude = source.Prelude;
        Style = new CssomDeclarationBlock(source.Declarations) { Owner = this };
        Style.Changed = Invalidate;
    }

    public override ushort Type => 1;

    /// <summary>CSSOM §6.4.3: the serialized selector list. Setting text that
    /// does not parse as a selector list leaves the rule unchanged.</summary>
    public string SelectorText
    {
        get => _selectorText ??= TryParseSelectors(_prelude, _selectors) is { } parsed
            ? SelectorSerializer.Serialize(parsed) : string.Empty;
        set => TrySetSelectorText(value);
    }

    public CssomDeclarationBlock Style { get; }

    /// <summary>CSS Typed OM 1 § 3: the rule's declarations as typed values.</summary>
    public TypedOm.StylePropertyMap StyleMap => TypedOm.StylePropertyMapReadOnly.ForRule(this);

    /// <summary>CSSOM §6.4.3 selectorText setter. Returns false and leaves the
    /// selector unchanged when <paramref name="value"/> does not parse.</summary>
    public bool TrySetSelectorText(string value)
    {
        if (CssParser.ParseStyleSheet($"{value} {{ }}").Rules is not [StyleRule rule]
            || TryParseSelectors(rule.Prelude, _selectors) is not { } parsed)
        {
            return false;
        }

        _prelude = rule.Prelude;
        _selectorText = SelectorSerializer.Serialize(parsed);
        Invalidate();
        return true;
    }

    private protected override CssRule BuildCascadeRule()
    {
        var nested = ChildCascadeRules();
        return new StyleRule(_prelude, Style.Declarations, nested.Count == 0 ? null : nested) { IsNestedDeclarations = false };
    }

    // CSSOM §6.4.2 "serialize a CSS rule" for CSSStyleRule.
    internal override string Serialize()
    {
        var declarations = Style.CssText;
        var children = ChildTexts().ToList();
        if (children.Count == 0)
        {
            return declarations.Length == 0 ? $"{SelectorText} {{ }}" : $"{SelectorText} {{ {declarations} }}";
        }

        if (declarations.Length > 0)
        {
            children.Insert(0, declarations);
        }

        return CssomText.Block(SelectorText, children);
    }

    // A style rule inserts its parent selector for a relative selector. A
    // scoped rule keeps relative syntax, including any leading combinator.
    internal static SelectorList? TryParseSelectors(IReadOnlyList<CssComponentValue> prelude, SelectorParseContext selectors)
    {
        try
        {
            return selectors switch
            {
                { ScopeAnchors: true } => SelectorParser.ParseScopedStyleRule(prelude, selectors),
                { Nesting: { } parent } => SelectorParser.ParseRelativeSelectorList(prelude, selectors, parent),
                _ => SelectorParser.ParseSelectorList(prelude, selectors),
            };
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
