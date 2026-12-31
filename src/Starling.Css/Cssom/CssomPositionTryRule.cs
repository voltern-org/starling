// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Cssom;

/// <summary>A named position option (CSS Anchor Positioning 1 §6.4).</summary>
public sealed class CssomPositionTryRule : CssomRule
{
    private readonly AtRule _source;

    internal CssomPositionTryRule(AtRule source, string name)
    {
        _source = source;
        Name = SelectorSerializer.SerializeIdent(name);
        Style = new CssomPositionTryDescriptors(source.Declarations, this, NotifyChanged);
    }

    public override ushort Type => 0;
    public string Name { get; }
    public CssomPositionTryDescriptors Style { get; }

    internal static string? NameOf(AtRule source)
    {
        string? result = null;
        foreach (var part in source.Prelude)
        {
            if (part is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (result is not null || part is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
                || !name.StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }
            result = name;
        }
        return source.HasBlock ? result : null;
    }

    internal override CssRule CascadeRule => _source with { Declarations = Style.Declarations };

    internal override string Serialize() => Style.CssText is { Length: > 0 } text
        ? $"@position-try {Name} {{ {text} }}" : $"@position-try {Name} {{ }}";
}

/// <summary>The editable declaration block of a <c>@position-try</c> rule.</summary>
public sealed class CssomPositionTryDescriptors : CssStyleDeclaration
{
    private readonly CssomDeclarationBlock _block;

    internal CssomPositionTryDescriptors(IReadOnlyList<CssDeclaration> declarations, CssomPositionTryRule owner, Action changed)
    {
        ParentRule = owner;
        _block = new CssomDeclarationBlock(declarations, DeclarationContext.PositionTry) { Changed = changed };
    }

    internal static bool Allows(string name)
        => name is "margin" or "margin-top" or "margin-right" or "margin-bottom"
            or "margin-left" or "margin-block" or "margin-block-start" or "margin-block-end"
            or "margin-inline" or "margin-inline-start" or "margin-inline-end" or "inset"
            or "inset-block" or "inset-block-start" or "inset-block-end" or "inset-inline"
            or "inset-inline-start" or "inset-inline-end" or "top" or "left"
            or "right" or "bottom" or "width" or "min-width"
            or "max-width" or "height" or "min-height" or "max-height"
            or "block-size" or "min-block-size" or "max-block-size" or "inline-size"
            or "min-inline-size" or "max-inline-size" or "place-self" or "align-self"
            or "justify-self" or "position-anchor" or "position-area";

    internal IReadOnlyList<CssDeclaration> Declarations => _block.Declarations;
    public override CssomRule ParentRule { get; }
    public override string CssText { get => _block.CssText; set => _block.CssText = value; }
    public override int Count => _block.Count;
    public override string ItemName(int index) => _block.ItemName(index);
    public override string GetPropertyValue(string property) => _block.GetPropertyValue(property);
    public override string GetPropertyPriority(string property) => _block.GetPropertyPriority(property);
    public override void SetProperty(string property, string value, string? priority) => _block.SetProperty(property, value, priority);
    public override string RemoveProperty(string property) => _block.RemoveProperty(property);

    public string Margin { get => GetPropertyValue("margin"); set => SetProperty("margin", value, ""); }
    public string MarginTop { get => GetPropertyValue("margin-top"); set => SetProperty("margin-top", value, ""); }
    public string MarginRight { get => GetPropertyValue("margin-right"); set => SetProperty("margin-right", value, ""); }
    public string MarginBottom { get => GetPropertyValue("margin-bottom"); set => SetProperty("margin-bottom", value, ""); }
    public string MarginLeft { get => GetPropertyValue("margin-left"); set => SetProperty("margin-left", value, ""); }
    public string MarginBlock { get => GetPropertyValue("margin-block"); set => SetProperty("margin-block", value, ""); }
    public string MarginBlockStart { get => GetPropertyValue("margin-block-start"); set => SetProperty("margin-block-start", value, ""); }
    public string MarginBlockEnd { get => GetPropertyValue("margin-block-end"); set => SetProperty("margin-block-end", value, ""); }
    public string MarginInline { get => GetPropertyValue("margin-inline"); set => SetProperty("margin-inline", value, ""); }
    public string MarginInlineStart { get => GetPropertyValue("margin-inline-start"); set => SetProperty("margin-inline-start", value, ""); }
    public string MarginInlineEnd { get => GetPropertyValue("margin-inline-end"); set => SetProperty("margin-inline-end", value, ""); }
    public string Inset { get => GetPropertyValue("inset"); set => SetProperty("inset", value, ""); }
    public string InsetBlock { get => GetPropertyValue("inset-block"); set => SetProperty("inset-block", value, ""); }
    public string InsetBlockStart { get => GetPropertyValue("inset-block-start"); set => SetProperty("inset-block-start", value, ""); }
    public string InsetBlockEnd { get => GetPropertyValue("inset-block-end"); set => SetProperty("inset-block-end", value, ""); }
    public string InsetInline { get => GetPropertyValue("inset-inline"); set => SetProperty("inset-inline", value, ""); }
    public string InsetInlineStart { get => GetPropertyValue("inset-inline-start"); set => SetProperty("inset-inline-start", value, ""); }
    public string InsetInlineEnd { get => GetPropertyValue("inset-inline-end"); set => SetProperty("inset-inline-end", value, ""); }
    public string Top { get => GetPropertyValue("top"); set => SetProperty("top", value, ""); }
    public string Left { get => GetPropertyValue("left"); set => SetProperty("left", value, ""); }
    public string Right { get => GetPropertyValue("right"); set => SetProperty("right", value, ""); }
    public string Bottom { get => GetPropertyValue("bottom"); set => SetProperty("bottom", value, ""); }
    public string Width { get => GetPropertyValue("width"); set => SetProperty("width", value, ""); }
    public string MinWidth { get => GetPropertyValue("min-width"); set => SetProperty("min-width", value, ""); }
    public string MaxWidth { get => GetPropertyValue("max-width"); set => SetProperty("max-width", value, ""); }
    public string Height { get => GetPropertyValue("height"); set => SetProperty("height", value, ""); }
    public string MinHeight { get => GetPropertyValue("min-height"); set => SetProperty("min-height", value, ""); }
    public string MaxHeight { get => GetPropertyValue("max-height"); set => SetProperty("max-height", value, ""); }
    public string BlockSize { get => GetPropertyValue("block-size"); set => SetProperty("block-size", value, ""); }
    public string MinBlockSize { get => GetPropertyValue("min-block-size"); set => SetProperty("min-block-size", value, ""); }
    public string MaxBlockSize { get => GetPropertyValue("max-block-size"); set => SetProperty("max-block-size", value, ""); }
    public string InlineSize { get => GetPropertyValue("inline-size"); set => SetProperty("inline-size", value, ""); }
    public string MinInlineSize { get => GetPropertyValue("min-inline-size"); set => SetProperty("min-inline-size", value, ""); }
    public string MaxInlineSize { get => GetPropertyValue("max-inline-size"); set => SetProperty("max-inline-size", value, ""); }
    public string PlaceSelf { get => GetPropertyValue("place-self"); set => SetProperty("place-self", value, ""); }
    public string AlignSelf { get => GetPropertyValue("align-self"); set => SetProperty("align-self", value, ""); }
    public string JustifySelf { get => GetPropertyValue("justify-self"); set => SetProperty("justify-self", value, ""); }
    public string PositionAnchor { get => GetPropertyValue("position-anchor"); set => SetProperty("position-anchor", value, ""); }
    public string PositionArea { get => GetPropertyValue("position-area"); set => SetProperty("position-area", value, ""); }
}
