// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Dom;

namespace Starling.Css.Cssom;

/// <summary>
/// A live CSSOM rule (CSSOM §6.4 CSSRule). Each rule keeps its cascade form
/// current, so an edit through the rule reaches computed style through the
/// sheet that holds it.
/// </summary>
public abstract class CssomRule
{
    private protected CssomRule()
    {
    }

    /// <summary>The historical <c>type</c> constant; 0 for rule kinds that have none.</summary>
    public abstract ushort Type { get; }

    /// <summary>CSSOM §6.4.2 "serialize a CSS rule". Setting it does nothing,
    /// as CSSOM requires.</summary>
    public string CssText
    {
        get => Serialize();
        set { }
    }

    /// <summary>The rule whose list holds this rule; null at the top level
    /// and after removal.</summary>
    public CssomRule? ParentRule => Owner?.OwnerRule;

    /// <summary>The sheet that holds this rule, directly or through its
    /// parent rules; null after removal.</summary>
    public CssomStyleSheet? ParentStyleSheet => Owner?.OwnerSheet ?? Owner?.OwnerRule?.ParentStyleSheet;

    internal CssomRuleList? Owner { get; set; }

    /// <summary>False for an at-rule that Starling keeps for the cascade but
    /// exposes no CSSOM interface for.</summary>
    internal virtual bool IsExposed => true;

    internal abstract CssRule CascadeRule { get; }

    internal abstract string Serialize();

    /// <summary>Reports an edit, so the owning sheet rebuilds its cascade form.</summary>
    private protected void NotifyChanged() => Owner?.NotifyChanged();

    /// <summary>CSSOM §6.3 "parse a CSS rule": exactly one rule that Starling
    /// exposes. Inside a style rule, declarations alone parse as nested
    /// declarations (CSS Nesting 1 §5). Throws SyntaxError.</summary>
    internal static CssomRule Parse(string text, CssomRuleContext context, SelectorParseContext selectors)
    {
        text ??= string.Empty;
        var rule = selectors.Nesting is not null ? ParseNested(text, context, selectors) : ParseTopLevel(text, context, selectors);
        return rule is { IsExposed: true } ? rule : throw DomException.Create("SyntaxError", $"'{text}' is not a valid rule.");
    }

    private static CssomRule? ParseTopLevel(string text, CssomRuleContext context, SelectorParseContext selectors)
    {
        if (CssParser.ParseStyleSheet(text).Rules is not [var single]
            || (single is StyleRule && !Tokens(text).Any(t => t.Type == CssTokenType.LeftBrace)))
        {
            return null;
        }

        return Create(single, context, selectors);
    }

    private static CssomRule? ParseNested(string text, CssomRuleContext context, SelectorParseContext selectors)
    {
        // An unmatched `}` would close the wrapper block early.
        var depth = 0;
        foreach (var token in Tokens(text))
        {
            depth += token.Type switch
            {
                CssTokenType.LeftBrace => 1,
                CssTokenType.RightBrace => -1,
                _ => 0,
            };
            if (depth < 0)
            {
                return null;
            }
        }

        if (CssParser.ParseStyleSheet($"& {{{text}\n}}").Rules is not [StyleRule parent])
        {
            return null;
        }

        if (parent.Declarations.Count == 0 && parent.NestedRulesOrEmpty is [var single and not StyleRule { IsNestedDeclarations: true }])
        {
            return Create(single, context, selectors);
        }

        if (parent.NestedRulesOrEmpty.Count != 0 || parent.Declarations.Count == 0)
        {
            return null;
        }
        var declarations = new CssomNestedDeclarations(parent.Declarations);
        return declarations.Style.Count == 0 ? null : declarations;
    }

    private static IReadOnlyList<CssToken> Tokens(string text) => CssTokenizer.Tokenize(text);

    /// <summary>The CSSOM view of a parsed rule in a list at <paramref name="context"/>,
    /// whose selectors parse in <paramref name="selectors"/>.</summary>
    internal static CssomRule Create(CssRule source, CssomRuleContext context, SelectorParseContext selectors)
    {
        var children = context is CssomRuleContext.StyleRule or CssomRuleContext.Function ? context : CssomRuleContext.GroupingRule;
        if (context == CssomRuleContext.Function)
        {
            return source switch
            {
                StyleRule { IsNestedDeclarations: true } group => new CssomFunctionDeclarations(group.Declarations),
                AtRule condition when CreateAtRule(condition, context, children, selectors) is CssomConditionRule rule => rule,
                _ => new CssomUnexposedRule(source),
            };
        }
        return source switch
        {
            StyleRule { IsNestedDeclarations: true } declarations => new CssomNestedDeclarations(declarations.Declarations),
            StyleRule style when CssomStyleRule.TryParseSelectors(style.Prelude, selectors) is not null =>
                new CssomStyleRule(style, selectors),
            AtRule at => CreateAtRule(at, context, children, selectors) ?? new CssomUnexposedRule(at),
            _ => new CssomUnexposedRule(source),
        };
    }

    private static CssomRule? CreateAtRule(AtRule at, CssomRuleContext context, CssomRuleContext children, SelectorParseContext selectors)
    {
        var name = at.Name.ToLowerInvariant();
        if (at.HasBlock)
        {
            return name switch
            {
                "media" => new CssomMediaRule(at, children, selectors),
                "supports" when at.Prelude.Count > 0 => new CssomSupportsRule(at, children, selectors),
                "container" when at.Prelude.Count > 0 => new CssomContainerRule(at, children, selectors),
                "layer" when LayerNameParser.Parse(at) is { } names => new CssomLayerBlockRule(at, names, children, selectors),
                "starting-style" when at.Prelude.Count == 0 => new CssomStartingStyleRule(at, children, selectors),
                "scope" => CssomScopeRule.TryCreate(at, children, selectors),
                "keyframes" or "-webkit-keyframes" when context != CssomRuleContext.StyleRule
                    && CssomKeyframesRule.NameOf(at.Prelude) is { } keyframesName => new CssomKeyframesRule(at, keyframesName),
                "font-face" when context != CssomRuleContext.StyleRule && at.Prelude.Count == 0 => new CssomFontFaceRule(at),
                "function" when context != CssomRuleContext.StyleRule && Values.CustomFunction.Parse(at) is { } function =>
                    new CssomFunctionRule(function, selectors),
                "font-feature-values" when context != CssomRuleContext.StyleRule => CssomFontFeatureValuesRule.TryCreate(at),
                "font-palette-values" when context != CssomRuleContext.StyleRule => CssomFontPaletteValuesRule.TryCreate(at),
                "counter-style" when context != CssomRuleContext.StyleRule => CssomCounterStyleRule.TryCreate(at),
                "position-try" when context != CssomRuleContext.StyleRule && CssomPositionTryRule.NameOf(at) is { } option =>
                    new CssomPositionTryRule(at, option),
                "page" when context != CssomRuleContext.StyleRule && CssomPageRule.SelectorTextOf(at.Prelude) is { } pageSelector =>
                    new CssomPageRule(at, pageSelector),
                "property" when context != CssomRuleContext.StyleRule && PropertyDefinitionParser.TryParse(at, out var registered) =>
                    new CssomPropertyRule(at, registered!),
                _ => null,
            };
        }

        return name switch
        {
            "layer" when LayerNameParser.Parse(at) is { } names => new CssomLayerStatementRule(at, names),
            "import" when ImportRuleParser.TryParse(at, out var import) => new CssomImportRule(at, import),
            "namespace" when CssomNamespaceRule.TryCreate(at) is { } ns => ns,
            _ => null,
        };
    }
}

/// <summary>A rule that holds a list of child rules (CSSOM §6.4.4 CSSGroupingRule).</summary>
public abstract class CssomGroupingRule : CssomRule
{
    private readonly CssomRuleContext _childContext;
    private CssRule? _cascade;

    private protected CssomGroupingRule(IEnumerable<CssRule> children, CssomRuleContext childContext, SelectorParseContext selectors)
    {
        _childContext = childContext;
        CssRules = new CssomRuleList(this, Invalidate, selectors);
        foreach (var child in children)
        {
            CssRules.Add(child, childContext);
        }
    }

    public CssomRuleList CssRules { get; }

    internal sealed override CssRule CascadeRule => _cascade ??= BuildCascadeRule();

    /// <summary>CSSOM §6.4.4 <c>insertRule</c>: throws IndexSizeError past the
    /// end, SyntaxError for text that is not one rule, and
    /// HierarchyRequestError for a rule that cannot be a child here.</summary>
    public int InsertRule(string rule, int index) => CssRules.InsertRule(rule, index, _childContext);

    /// <summary>CSSOM §6.4.4 <c>deleteRule</c>: throws IndexSizeError when no
    /// rule has <paramref name="index"/>.</summary>
    public void DeleteRule(int index) => CssRules.RemoveAt(index);

    private protected abstract CssRule BuildCascadeRule();

    private protected List<CssRule> ChildCascadeRules() => [.. CssRules.CascadeRules];

    private protected IEnumerable<string> ChildTexts()
    {
        foreach (var child in CssRules.Rules)
        {
            if (child.Serialize() is { Length: > 0 } text)
            {
                yield return text;
            }
        }
    }

    private protected void Invalidate()
    {
        _cascade = null;
        NotifyChanged();
    }
}

/// <summary>A conditional group rule (CSS Conditional 3 §7.1 CSSConditionRule).</summary>
public abstract class CssomConditionRule : CssomGroupingRule
{
    private protected CssomConditionRule(IEnumerable<CssRule> children, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(children, childContext, selectors)
    {
    }

    public abstract string ConditionText { get; }
}

/// <summary>An <c>@media</c> rule (CSS Conditional 3 §7.2 CSSMediaRule).</summary>
public sealed class CssomMediaRule : CssomConditionRule
{
    private readonly AtRule _source;

    internal CssomMediaRule(AtRule source, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(source.Rules, childContext, selectors)
    {
        _source = source;
        Media = new CssomMediaList(source.Prelude, Invalidate);
    }

    public override ushort Type => 4;

    /// <summary>The rule's media queries. An edit changes which media the child rules apply to.</summary>
    public CssomMediaList Media { get; }

    public override string ConditionText => Media.MediaText;

    internal override string Serialize() => CssomText.Block($"@media {Media.MediaText}", ChildTexts());

    private protected override CssRule BuildCascadeRule() => _source with { Prelude = Media.Prelude, Rules = ChildCascadeRules() };
}

/// <summary>An <c>@supports</c> rule (CSS Conditional 3 §7.3 CSSSupportsRule).</summary>
public sealed class CssomSupportsRule : CssomConditionRule
{
    private readonly AtRule _source;
    private readonly SelectorParseContext _selectors;

    internal CssomSupportsRule(AtRule source, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(source.Rules, childContext, selectors)
    {
        _source = source;
        _selectors = selectors;
    }

    public override ushort Type => 12;

    public override string ConditionText => CssomText.Prelude(_source.Prelude, supportsCondition: true);

    /// <summary>CSS Conditional 5 §8.2: whether Starling supports the condition.</summary>
    public bool Matches => SupportsEvaluator.Evaluate(_source.Prelude, _selectors);

    internal override string Serialize() => CssomText.Block($"@supports {ConditionText}", ChildTexts());

    private protected override CssRule BuildCascadeRule() => _source with { Rules = ChildCascadeRules() };
}

/// <summary>A <c>@container</c> rule (CSS Conditional 5 §8.3 CSSContainerRule).</summary>
public sealed class CssomContainerRule : CssomConditionRule
{
    private readonly AtRule _source;

    internal CssomContainerRule(AtRule source, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(source.Rules, childContext, selectors)
    {
        _source = source;
    }

    public override ushort Type => 0;

    public override string ConditionText => CssomText.Prelude(_source.Prelude, containerQuery: true);

    /// <summary>The container name before the query; empty when the rule names none.</summary>
    public string ContainerName => HasName ? CssomText.Prelude(_source.Prelude.Take(1).ToList()) : string.Empty;

    /// <summary>The query after the container name.</summary>
    public string ContainerQuery => HasName ? CssomText.Prelude(_source.Prelude.Skip(1).ToList(), containerQuery: true) : ConditionText;

    private bool HasName => _source.Prelude is [CssTokenValue { Token.Type: CssTokenType.Ident } first, ..]
        && !first.Token.Value.Equals("not", StringComparison.OrdinalIgnoreCase);

    internal override string Serialize() => CssomText.Block($"@container {ConditionText}", ChildTexts());

    private protected override CssRule BuildCascadeRule() => _source with { Rules = ChildCascadeRules() };
}

/// <summary>An <c>@layer</c> rule with a block (CSS Cascade 5 §7.1 CSSLayerBlockRule).</summary>
public sealed class CssomLayerBlockRule : CssomGroupingRule
{
    private readonly AtRule _source;

    internal CssomLayerBlockRule(AtRule source, IReadOnlyList<string> names, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(source.Rules, childContext, selectors)
    {
        _source = source;
        Name = names is [var name] ? name : string.Empty;
    }

    public override ushort Type => 0;

    /// <summary>The layer name; empty for an anonymous layer.</summary>
    public string Name { get; }

    internal override string Serialize() => CssomText.Block(Name.Length == 0 ? "@layer" : $"@layer {Name}", ChildTexts());

    private protected override CssRule BuildCascadeRule() => _source with { Rules = ChildCascadeRules() };
}

/// <summary>An <c>@layer</c> statement (CSS Cascade 5 §7.2 CSSLayerStatementRule).</summary>
public sealed class CssomLayerStatementRule : CssomRule
{
    private readonly AtRule _source;

    internal CssomLayerStatementRule(AtRule source, IReadOnlyList<string> names)
    {
        _source = source;
        NameList = names;
    }

    public override ushort Type => 0;

    public IReadOnlyList<string> NameList { get; }

    internal override CssRule CascadeRule => _source;

    internal override string Serialize() => $"@layer {string.Join(", ", NameList)};";
}

/// <summary>A <c>@starting-style</c> rule (CSS Transitions 2 §4.1 CSSStartingStyleRule).</summary>
public sealed class CssomStartingStyleRule : CssomGroupingRule
{
    private readonly AtRule _source;

    internal CssomStartingStyleRule(AtRule source, CssomRuleContext childContext, SelectorParseContext selectors)
        : base(source.Rules, childContext, selectors)
    {
        _source = source;
    }

    public override ushort Type => 0;

    internal override string Serialize() => CssomText.Block("@starting-style", ChildTexts());

    private protected override CssRule BuildCascadeRule() => _source with { Rules = ChildCascadeRules() };
}

/// <summary>An <c>@import</c> rule (CSSOM §6.4.5 CSSImportRule).</summary>
public sealed class CssomImportRule : CssomRule
{
    private readonly AtRule _source;
    private readonly IReadOnlyList<CssComponentValue>? _supports;
    private readonly ImportScope? _scope;

    internal CssomImportRule(AtRule source, ImportRule import)
    {
        _source = source;
        Href = import.Url;
        LayerName = import.LayerName;
        _supports = import.SupportsCondition;
        _scope = import.Scope;
        Media = new CssomMediaList(import.MediaQueryText, NotifyChanged);
    }

    public override ushort Type => 3;

    public string Href { get; }

    public CssomMediaList Media { get; }

    /// <summary>The imported sheet, or null until it loads and when it
    /// failed, formed a cycle or went past a limit.</summary>
    public CssomStyleSheet? StyleSheet { get; private set; }

    internal AtRule Source => _source;

    /// <summary>Null without a <c>layer</c> keyword, empty for an anonymous layer.</summary>
    public string? LayerName { get; }

    /// <summary>The condition of <c>supports()</c>, or null without one.</summary>
    public string? SupportsText => _supports is null ? null : CssomText.Verbatim(_supports);

    /// <summary>CSS Cascade 6 §2. The imported rules apply at the import's
    /// position, with its conditions, layer and scope.</summary>
    internal override CssRule CascadeRule => StyleSheet?.CascadeSheet is { } sheet
        ? Wrap(RulesForCascade(sheet))
        : _source;

    // CSS Cascade 5 §2. An import reserves its layer even when the load
    // fails. Leave the original rule available to the loader. The cascade
    // sees an empty layer under the same conditions as the loaded rules.
    internal static IReadOnlyList<CssRule> RulesForCascade(StyleSheet sheet)
    {
        var rules = sheet.BaseUrl is { } baseUrl ? StyleEngine.WithBaseUrl(sheet.Rules, baseUrl) : sheet.Rules;
        CssRule[]? rewritten = null;
        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i] is AtRule { FromImport: true })
            {
                continue;
            }

            if (rules[i] is not AtRule { HasBlock: false } at)
            {
                break;
            }

            if (at.Name.Equals("layer", StringComparison.OrdinalIgnoreCase) || at.Name.Equals("charset", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!at.Name.Equals("import", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (ImportRuleParser.TryParse(at, out var import) && import.LayerName is not null)
            {
                (rewritten ??= [.. rules])[i] = new CssomImportRule(at, import).Wrap([]);
            }
        }

        return rewritten ?? rules;
    }

    /// <summary>True once a fetch of the imported sheet failed.</summary>
    internal bool LoadFailed { get; private set; }

    internal void Attach(CssomStyleSheet sheet)
    {
        StyleSheet = sheet;
        LoadFailed = false;
        NotifyChanged();
    }

    internal void MarkFailed() => LoadFailed = true;

    /// <summary>A change inside the imported sheet changes this rule's cascade form.</summary>
    internal void NotifyImportChanged() => NotifyChanged();

    private AtRule Wrap(IReadOnlyList<CssRule> rules)
    {
        var wrapped = new List<CssRule>(rules);
        if (_scope is not null)
        {
            wrapped = [new AtRule("scope", _scope.Prelude, wrapped, []) { HasBlock = true, FromImport = true }];
        }

        if (LayerName is { } layer)
        {
            wrapped = [Block(layer.Length == 0 ? "@layer {}" : $"@layer {layer} {{}}", wrapped)];
        }

        if (SupportsText is { } supports)
        {
            wrapped = [Block($"@supports ({supports}) {{}}", wrapped)];
        }

        if (Media.Length > 0)
        {
            wrapped = [Block($"@media {Media.MediaText} {{}}", wrapped)];
        }

        return wrapped.Count == 1 && wrapped[0] is AtRule { FromImport: true } outer
            ? outer
            : Block("@media all {}", wrapped);
    }

    private static AtRule Block(string text, List<CssRule> rules) =>
        (AtRule)CssParser.ParseStyleSheet(text).Rules[0] with { Rules = rules, FromImport = true };

    internal override string Serialize()
    {
        var sb = new StringBuilder("@import url(").Append(SelectorSerializer.SerializeString(Href)).Append(')');
        if (LayerName is { } layer)
        {
            sb.Append(layer.Length == 0 ? " layer" : $" layer({layer})");
        }

        if (_scope is not null)
        {
            sb.Append(' ').Append(_scope.Text);
        }

        if (SupportsText is { } supports)
        {
            sb.Append(" supports(").Append(supports).Append(')');
        }

        if (Media.Length > 0)
        {
            sb.Append(' ').Append(Media.MediaText);
        }

        return sb.Append(';').ToString();
    }
}

/// <summary>A <c>@namespace</c> rule (CSSOM §6.4.8 CSSNamespaceRule).</summary>
public sealed class CssomNamespaceRule : CssomRule
{
    private readonly AtRule _source;

    private CssomNamespaceRule(AtRule source, string prefix, string namespaceUri)
    {
        _source = source;
        Prefix = prefix;
        NamespaceURI = namespaceUri;
    }

    public override ushort Type => 10;

    /// <summary>The prefix; empty for the default namespace.</summary>
    public string Prefix { get; }

    public string NamespaceURI { get; }

    internal override CssRule CascadeRule => _source;

    internal static CssomNamespaceRule? TryCreate(AtRule rule) =>
        NamespaceRuleParser.TryParse(rule, out var prefix, out var uri) ? new CssomNamespaceRule(rule, prefix, uri) : null;

    internal override string Serialize() =>
        $"@namespace {(Prefix.Length > 0 ? SelectorSerializer.SerializeIdent(Prefix) + " " : string.Empty)}url({SelectorSerializer.SerializeString(NamespaceURI)});";
}

/// <summary>A <c>@keyframes</c> rule (CSS Animations 1 §6.2 CSSKeyframesRule).</summary>
public sealed class CssomKeyframesRule : CssomRule
{
    private readonly AtRule _source;
    private string _name;
    private CssRule? _cascade;

    internal CssomKeyframesRule(AtRule source, string name)
    {
        _source = source;
        _name = name;
        CssRules = new CssomRuleList(this, Invalidate, SelectorParseContext.Default);
        foreach (var child in source.Rules)
        {
            if (child is StyleRule style && CssomKeyframeRule.KeyTextOf(style.Prelude) is { } keyText)
            {
                CssRules.Append(new CssomKeyframeRule(style, keyText));
            }
        }

        _cascade = null;
    }

    public override ushort Type => 7;

    /// <summary>The animation name. A name that cannot be an identifier
    /// serializes as a string.</summary>
    public string Name
    {
        get => _name;
        set
        {
            _name = value;
            Invalidate();
        }
    }

    public CssomRuleList CssRules { get; }

    public int Length => CssRules.Length;

    /// <summary>The keyframe at <paramref name="index"/>; the caller checks
    /// that the index is below <see cref="Length"/>.</summary>
    public CssomKeyframeRule Item(int index) => (CssomKeyframeRule)CssRules.Item(index)!;

    /// <summary>CSS Animations 1 §6.2 <c>appendRule</c>: appends a keyframe,
    /// or does nothing when <paramref name="rule"/> is not one keyframe rule.</summary>
    public void AppendRule(string rule)
    {
        if (CssParser.ParseStyleSheet(rule ?? string.Empty).Rules is [StyleRule style]
            && CssomKeyframeRule.KeyTextOf(style.Prelude) is { } keyText)
        {
            CssRules.Append(new CssomKeyframeRule(style, keyText));
        }
    }

    /// <summary>CSS Animations 1 §6.2 <c>deleteRule</c>: removes the last
    /// keyframe whose selector equals <paramref name="select"/>, if any.</summary>
    public void DeleteRule(string select)
    {
        if (FindRule(select) is { } rule)
        {
            CssRules.Remove(rule);
        }
    }

    /// <summary>CSS Animations 1 §6.2 <c>findRule</c>: the last keyframe whose
    /// selector equals <paramref name="select"/>, or null.</summary>
    public CssomKeyframeRule? FindRule(string select)
    {
        if (CssomKeyframeRule.ParseKeyText(select) is not { } wanted)
        {
            return null;
        }

        return CssRules.Rules.OfType<CssomKeyframeRule>().LastOrDefault(r => r.KeyText == wanted);
    }

    internal override CssRule CascadeRule => _cascade ??= _source with
    {
        Prelude = [new CssTokenValue(NeedsString(_name) ? new CssToken(CssTokenType.String, _name) : new CssToken(CssTokenType.Ident, _name))],
        Rules = [.. CssRules.CascadeRules],
    };

    internal override string Serialize() =>
        CssomText.Block($"@keyframes {CssomText.IdentOrString(_name, NeedsString)}", CssRules.Rules.Select(r => r.Serialize()));

    /// <summary>The name in a <c>@keyframes</c> prelude, or null when the
    /// prelude is not one identifier or string.</summary>
    internal static string? NameOf(IReadOnlyList<CssComponentValue> prelude) =>
        prelude.Where(v => v is not CssTokenValue { Token.Type: CssTokenType.Whitespace }).ToList() switch
        {
            [CssTokenValue { Token.Type: CssTokenType.Ident or CssTokenType.String } token] when token.Token.Value.Length > 0 => token.Token.Value,
            _ => null,
        };

    // CSS Animations 1 §3: `none` and the CSS-wide keywords are not valid
    // <custom-ident> names.
    private static bool NeedsString(string name) =>
        AnimationText.Reserved(name)
        || CssTokenizer.Tokenize(name).Where(t => t.Type != CssTokenType.Eof).ToList() is not [{ Type: CssTokenType.Ident } ident]
        || ident.Value != name;

    private void Invalidate()
    {
        _cascade = null;
        NotifyChanged();
    }
}

/// <summary>A keyframe of a <c>@keyframes</c> rule (CSS Animations 1 §6.1 CSSKeyframeRule).</summary>
public sealed class CssomKeyframeRule : CssomRule
{
    private IReadOnlyList<CssComponentValue> _prelude;
    private string _keyText;

    internal CssomKeyframeRule(StyleRule source, string keyText)
    {
        _prelude = source.Prelude;
        _keyText = keyText;
        Style = new CssomDeclarationBlock(source.Declarations, DeclarationContext.Keyframe) { Owner = this };
        Style.Changed = NotifyChanged;
    }

    public override ushort Type => 8;

    /// <summary>The keyframe selectors as percentages. Setting text that is
    /// not a keyframe selector list throws SyntaxError.</summary>
    public string KeyText
    {
        get => _keyText;
        set
        {
            if (CssParser.ParseStyleSheet($"{value} {{ }}").Rules is not [StyleRule rule] || KeyTextOf(rule.Prelude) is not { } keyText)
            {
                throw DomException.Create("SyntaxError", $"'{value}' is not a keyframe selector.");
            }

            _prelude = rule.Prelude;
            _keyText = keyText;
            NotifyChanged();
        }
    }

    public CssomDeclarationBlock Style { get; }

    internal override CssRule CascadeRule => new StyleRule(_prelude, Style.Declarations) { IsNestedDeclarations = false };

    internal override string Serialize() =>
        Style.CssText is { Length: > 0 } declarations ? $"{_keyText} {{ {declarations} }}" : $"{_keyText} {{ }}";

    internal static string? ParseKeyText(string text) =>
        CssParser.ParseStyleSheet($"{text} {{ }}").Rules is [StyleRule rule] ? KeyTextOf(rule.Prelude) : null;

    // CSS Animations 1 §3.1: <keyframe-selector># where each is `from`, `to`
    // or a percentage from 0% to 100%.
    internal static string? KeyTextOf(IReadOnlyList<CssComponentValue> prelude)
    {
        var selectors = new List<string>();
        var expectSelector = true;
        foreach (var value in prelude)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (!expectSelector)
            {
                if (value is not CssTokenValue { Token.Type: CssTokenType.Comma })
                {
                    return null;
                }

                expectSelector = true;
                continue;
            }

            string? selector = value switch
            {
                CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } when ident.Equals("from", StringComparison.OrdinalIgnoreCase) => "0%",
                CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } when ident.Equals("to", StringComparison.OrdinalIgnoreCase) => "100%",
                CssTokenValue { Token: { Type: CssTokenType.Percentage, Number: var n } } when n is >= 0 and <= 100 =>
                    CssValueSerializer.SerializeNumber(n) + "%",
                _ => null,
            };
            if (selector is null)
            {
                return null;
            }

            selectors.Add(selector);
            expectSelector = false;
        }

        return selectors.Count == 0 || expectSelector ? null : string.Join(", ", selectors);
    }
}

/// <summary>A <c>@font-face</c> rule (CSS Fonts 4 §15.1 CSSFontFaceRule).</summary>
public sealed class CssomFontFaceRule : CssomRule
{
    private readonly AtRule _source;

    internal CssomFontFaceRule(AtRule source)
    {
        _source = source;
        Style = new CssomFontFaceDescriptors(source.Declarations, this);
    }

    public override ushort Type => 5;

    public CssomFontFaceDescriptors Style { get; }

    internal override CssRule CascadeRule => _source with { Declarations = Style.Declarations };

    internal override string Serialize() =>
        Style.CssText is { Length: > 0 } declarations ? $"@font-face {{ {declarations} }}" : "@font-face { }";

    internal void OnStyleChanged() => NotifyChanged();
}

/// <summary>A <c>@property</c> rule (CSS Properties and Values API 1 §4.1 CSSPropertyRule).</summary>
public sealed class CssomPropertyRule : CssomRule
{
    private readonly AtRule _source;
    private readonly RegisteredProperty _property;

    internal CssomPropertyRule(AtRule source, RegisteredProperty property)
    {
        _source = source;
        _property = property;
    }

    public override ushort Type => 0;

    public string Name => _property.Name;

    public string Syntax => _property.Syntax;

    public bool Inherits => _property.Inherits;

    /// <summary>The initial value, or null when the rule has none.</summary>
    public string? InitialValue => _property.InitialValue;

    internal override CssRule CascadeRule => _source;

    internal override string Serialize()
    {
        var sb = new StringBuilder("@property ").Append(SelectorSerializer.SerializeIdent(Name))
            .Append(" { syntax: ").Append(SelectorSerializer.SerializeString(Syntax))
            .Append("; inherits: ").Append(Inherits ? "true" : "false").Append(';');
        if (InitialValue is { } initial)
        {
            sb.Append(" initial-value: ").Append(initial).Append(';');
        }

        return sb.Append(" }").ToString();
    }
}

/// <summary>Declarations in a style rule that follow a nested rule (CSS
/// Nesting 1 §5.2 CSSNestedDeclarations). They match like their parent rule.</summary>
public sealed class CssomNestedDeclarations : CssomRule
{
    private static readonly IReadOnlyList<CssComponentValue> Ampersand =
        [new CssTokenValue(new CssToken(CssTokenType.Delim, Delimiter: '&'))];

    internal CssomNestedDeclarations(IReadOnlyList<CssDeclaration> declarations)
    {
        Style = new CssomDeclarationBlock(declarations) { Owner = this };
        Style.Changed = NotifyChanged;
    }

    public override ushort Type => 0;

    public CssomDeclarationBlock Style { get; }

    internal override CssRule CascadeRule => new StyleRule(Ampersand, Style.Declarations) { IsNestedDeclarations = true };

    internal override string Serialize() => Style.CssText;
}

/// <summary>An at-rule that Starling parses and may use, but exposes no
/// CSSOM interface for. Script never sees it.</summary>
internal sealed class CssomUnexposedRule(CssRule source) : CssomRule
{
    public override ushort Type => 0;

    internal override bool IsExposed => false;

    internal override CssRule CascadeRule => source;

    internal override string Serialize() => string.Empty;
}
