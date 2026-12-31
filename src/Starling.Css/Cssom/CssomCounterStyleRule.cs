// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.CounterStyle;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Cssom;

/// <summary>A <c>@counter-style</c> rule (CSS Counter Styles 3 §9
/// CSSCounterStyleRule). Each descriptor attribute reads the descriptor's
/// serialized value, or the empty string when the rule does not declare it.
/// Setting a value that does not match the descriptor's grammar does nothing.</summary>
public sealed class CssomCounterStyleRule : CssomRule
{
    private readonly AtRule _source;

    private List<CssDeclaration> _descriptors;
    private string _name;
    private CssRule? _cascade;

    private CssomCounterStyleRule(AtRule source, string name)
    {
        _source = source;
        _name = name;
        _descriptors = CounterStyleParser.Descriptors(source);
        _cascade = source;
    }

    public override ushort Type => 11;

    /// <summary>The counter style name. Setting a name that cannot name a
    /// counter style does nothing.</summary>
    public string Name
    {
        get => SelectorSerializer.SerializeIdent(_name);
        set
        {
            if (CounterStyleSyntax.DefinitionName(new CssParser(value).ParseComponentValueList()) is { } name)
            {
                _name = name;
                Invalidate();
            }
        }
    }

    public string System
    {
        get => Get("system");
        set => Set("system", value);
    }

    public string Symbols
    {
        get => Get("symbols");
        set => Set("symbols", value);
    }

    public string AdditiveSymbols
    {
        get => Get("additive-symbols");
        set => Set("additive-symbols", value);
    }

    public string Negative
    {
        get => Get("negative");
        set => Set("negative", value);
    }

    public string Prefix
    {
        get => Get("prefix");
        set => Set("prefix", value);
    }

    public string Suffix
    {
        get => Get("suffix");
        set => Set("suffix", value);
    }

    public string Range
    {
        get => Get("range");
        set => Set("range", value);
    }

    public string Pad
    {
        get => Get("pad");
        set => Set("pad", value);
    }

    public string SpeakAs
    {
        get => Get("speak-as");
        set => Set("speak-as", value);
    }

    public string Fallback
    {
        get => Get("fallback");
        set => Set("fallback", value);
    }

    internal override CssRule CascadeRule => _cascade ??= _source with
    {
        Prelude = [new CssTokenValue(new CssToken(CssTokenType.Ident, _name))],
        Declarations = [.. _descriptors],
    };

    internal override string Serialize()
    {
        var sb = new StringBuilder("@counter-style ").Append(SelectorSerializer.SerializeIdent(_name)).Append(" {");
        foreach (var descriptor in _descriptors)
        {
            sb.Append(' ').Append(descriptor.Name).Append(": ").Append(CssomText.Prelude(descriptor.Value)).Append(';');
        }

        return sb.Append(" }").ToString();
    }

    internal static CssomCounterStyleRule? TryCreate(AtRule source) =>
        source.HasBlock && CounterStyleSyntax.DefinitionName(source.Prelude) is { } name
            ? new CssomCounterStyleRule(source, name)
            : null;

    private string Get(string descriptor) => _descriptors.Find(d => d.Name == descriptor) is { } declaration
        ? CssomText.Prelude(declaration.Value) : string.Empty;

    private void Set(string descriptor, string text)
    {
        var value = new CssParser(text).ParseComponentValueList();
        if (CounterStyleSyntax.Normalize(new CssDeclaration(descriptor, value)) is not { } valid)
        {
            return;
        }

        // CSS Counter Styles 3 §9.2. Setters cannot switch algorithms or
        // leave the rule without the symbols its current algorithm requires.
        if (descriptor == "system" && valid.Value[0] is CssTokenValue token)
        {
            var current = _descriptors.Find(d => d.Name == "system")?.Value[0] as CssTokenValue;
            if (token.Token.Value != (current?.Token.Value ?? "symbolic"))
            {
                return;
            }
        }

        var updated = new List<CssDeclaration>(_descriptors);
        CounterStyleParser.Replace(updated, valid);
        if (CounterStyleParser.DefinesStyle(updated))
        {
            _descriptors = updated;
            Invalidate();
        }
    }

    private void Invalidate()
    {
        _cascade = null;
        NotifyChanged();
    }
}
