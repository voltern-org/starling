// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

public sealed class CssomFunctionRule : CssomGroupingRule
{
    private readonly CustomFunction _function;

    internal CssomFunctionRule(CustomFunction function, SelectorParseContext selectors)
        : base(function.Source.Rules, CssomRuleContext.Function, selectors)
    {
        _function = function;
    }

    public override ushort Type => 0;
    public string Name => _function.Name;
    public string ReturnType => _function.Type;

    public IReadOnlyList<(string Name, string Type, string? DefaultValue)> GetParameters()
    {
        var parameters = new (string Name, string Type, string? DefaultValue)[_function.Parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = _function.Parameters[i];
            parameters[i] = (parameter.Name, parameter.Type,
                parameter.Default is null ? null : CssomText.Verbatim(parameter.Default));
        }
        return parameters;
    }

    private protected override CssRule BuildCascadeRule() => _function.Source with { Rules = ChildCascadeRules() };

    internal override string Serialize()
    {
        var text = new StringBuilder("@function ").Append(SelectorSerializer.SerializeIdent(Name)).Append('(');
        for (var i = 0; i < _function.Parameters.Length; i++)
        {
            if (i > 0)
            {
                text.Append(", ");
            }
            var parameter = _function.Parameters[i];
            text.Append(SelectorSerializer.SerializeIdent(parameter.Name));
            if (parameter.Type != "*")
            {
                text.Append(' ').Append(TypeText(parameter.Type));
            }
            if (parameter.Default is { } fallback)
            {
                var group = fallback.Any(static token => token is CssTokenValue { Token.Type: CssTokenType.Comma });
                text.Append(": ");
                if (group)
                {
                    text.Append('{');
                }
                text.Append(CssomText.Verbatim(fallback));
                if (group)
                {
                    text.Append('}');
                }
            }
        }
        text.Append(')');
        if (ReturnType != "*")
        {
            text.Append(" returns ").Append(TypeText(ReturnType));
        }
        text.Append(" { ");
        foreach (var child in ChildTexts())
        {
            text.Append(child).Append(' ');
        }
        return text.Append('}').ToString();

        static string TypeText(string type) => type.Contains('|') ? "type(" + type + ")" : type;
    }
}

public sealed class CssomFunctionDeclarations : CssomRule
{
    internal CssomFunctionDeclarations(IReadOnlyList<CssDeclaration> declarations)
        => Style = new CssomFunctionDescriptors(declarations, this);

    public override ushort Type => 0;
    public CssomFunctionDescriptors Style { get; }
    internal void OnStyleChanged() => NotifyChanged();
    internal override CssRule CascadeRule => new StyleRule([], Style.Declarations) { IsNestedDeclarations = true };
    internal override string Serialize() => Style.CssText;
}

public sealed class CssomFunctionDescriptors : CssStyleDeclaration
{
    private readonly CssomDeclarationBlock _block;

    internal CssomFunctionDescriptors(IReadOnlyList<CssDeclaration> declarations, CssomFunctionDeclarations owner)
    {
        ParentRule = owner;
        _block = new CssomDeclarationBlock(declarations, DeclarationContext.Function) { Changed = owner.OnStyleChanged };
    }

    internal IReadOnlyList<CssDeclaration> Declarations => _block.Declarations;

    public override CssomRule? ParentRule { get; }
    public override string CssText
    {
        get => _block.CssText;
        set => _block.CssText = value;
    }
    public override int Count => _block.Count;
    public override string ItemName(int index) => _block.ItemName(index);
    public override string GetPropertyValue(string property) => _block.GetPropertyValue(property);
    public override string GetPropertyPriority(string property) => _block.GetPropertyPriority(property);
    public override void SetProperty(string property, string value, string? priority) => _block.SetProperty(property, value, priority);
    public override string RemoveProperty(string property) => _block.RemoveProperty(property);

    public string Result
    {
        get => GetPropertyValue("result");
        set => SetProperty("result", value, string.Empty);
    }
}
