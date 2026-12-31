// SPDX-License-Identifier: Apache-2.0
using System.Text;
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

    // Every source declaration stays, so the cascade reads an unedited rule as
    // the parser produced it. The CSSOM view shows only the valid ones.
    private readonly List<CssDeclaration> _descriptors;
    private string _name;
    private CssRule? _cascade;

    private CssomCounterStyleRule(AtRule source, string name)
    {
        _source = source;
        _name = name;
        _descriptors = [.. source.Declarations];
        _cascade = source;
    }

    public override ushort Type => 11;

    /// <summary>The counter style name. Setting a name that cannot name a
    /// counter style does nothing.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (NameOf(Parts(ParseValue(value))) is { } name)
            {
                _name = name;
                Invalidate();
            }
        }
    }

    public string System
    {
        get => Get("system");
        set
        {
            // §9: a different system keyword would change the algorithm, so it is refused.
            if (Keyword(Parts(ParseValue(value)), 0) == (Keyword(Parts(Declared("system")), 0) ?? "symbolic"))
            {
                Set("system", value);
            }
        }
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
        foreach (var descriptor in _descriptors.Where(IsValid))
        {
            sb.Append(' ').Append(descriptor.Name.ToLowerInvariant()).Append(": ").Append(CssomText.Prelude(descriptor.Value)).Append(';');
        }

        return sb.Append(" }").ToString();
    }

    internal static CssomCounterStyleRule? TryCreate(AtRule source) =>
        NameOf(Parts(source.Prelude)) is { } name ? new CssomCounterStyleRule(source, name) : null;

    private string Get(string descriptor) => Declared(descriptor) is { Count: > 0 } value ? CssomText.Prelude(value) : string.Empty;

    private IReadOnlyList<CssComponentValue> Declared(string descriptor) =>
        _descriptors.LastOrDefault(d => d.Name.Equals(descriptor, StringComparison.OrdinalIgnoreCase) && IsValid(d))?.Value ?? [];

    private static bool IsValid(CssDeclaration declaration) => Valid(declaration.Name.ToLowerInvariant(), Parts(declaration.Value));

    private void Set(string descriptor, string text)
    {
        var value = ParseValue(text);
        if (!Valid(descriptor, Parts(value)))
        {
            return;
        }

        var index = _descriptors.FindIndex(d => d.Name.Equals(descriptor, StringComparison.OrdinalIgnoreCase));
        _descriptors.RemoveAll(d => d.Name.Equals(descriptor, StringComparison.OrdinalIgnoreCase));
        _descriptors.Insert(index < 0 ? _descriptors.Count : index, new CssDeclaration(descriptor, value));

        Invalidate();
    }

    private void Invalidate()
    {
        _cascade = null;
        NotifyChanged();
    }

    private static IReadOnlyList<CssComponentValue> ParseValue(string text) =>
        text.Contains(';', StringComparison.Ordinal) || text.Contains('}', StringComparison.Ordinal)
            ? []
            : new CssParser($"x: {text}").ParseDeclarationList() is [{ Important: false } declaration] ? declaration.Value : [];

    private static List<CssComponentValue> Parts(IReadOnlyList<CssComponentValue> value) =>
        [.. value.Where(v => v is not CssTokenValue { Token.Type: CssTokenType.Whitespace })];

    // CSS Counter Styles 3 §3: a <counter-style-name> is a <custom-ident>
    // other than `none`, and the predefined styles that cannot be overridden.
    private static string? NameOf(List<CssComponentValue> parts) =>
        parts is [CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }] && IsCounterStyleName(name)
            && name.ToLowerInvariant() is not ("decimal" or "disc" or "square" or "circle" or "disclosure-open" or "disclosure-closed")
            ? name
            : null;

    private static bool IsCounterStyleName(string name) =>
        !name.Equals("none", StringComparison.OrdinalIgnoreCase) && !name.Equals("default", StringComparison.OrdinalIgnoreCase)
        && !Properties.PropertyRegistry.IsCssWideKeyword(name);

    // The grammar of each descriptor, CSS Counter Styles 3 §3.1 to §3.8.
    private static bool Valid(string descriptor, List<CssComponentValue> parts) => descriptor switch
    {
        "system" => parts switch
        {
            [_] when Keyword(parts, 0) is "cyclic" or "numeric" or "alphabetic" or "symbolic" or "additive" or "fixed" => true,
            [_, _] when Keyword(parts, 0) == "fixed" => IsInteger(parts[1]),
            [_, CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var extended } }] when Keyword(parts, 0) == "extends" =>
                IsCounterStyleName(extended),
            _ => false,
        },
        "symbols" => parts.Count > 0 && parts.All(IsSymbol),
        "additive-symbols" => Groups(parts).All(g => g is [var a, var b] && ((IsNonNegative(a) && IsSymbol(b)) || (IsSymbol(a) && IsNonNegative(b)))),
        "negative" => parts.Count is 1 or 2 && parts.All(IsSymbol),
        "prefix" or "suffix" => parts is [var symbol] && IsSymbol(symbol),
        "range" => (parts.Count == 1 && Keyword(parts, 0) == "auto") || Groups(parts).All(IsRangePair),
        "pad" => parts is [var a, var b] && ((IsNonNegative(a) && IsSymbol(b)) || (IsSymbol(a) && IsNonNegative(b))),
        "speak-as" => parts is [CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var mode } }] && IsCounterStyleName(mode),
        "fallback" => parts is [CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var fallback } }] && IsCounterStyleName(fallback),
        _ => false,
    };

    private static List<List<CssComponentValue>> Groups(List<CssComponentValue> parts)
    {
        var groups = new List<List<CssComponentValue>> { new() };
        foreach (var part in parts)
        {
            if (part is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                groups.Add([]);
            }
            else
            {
                groups[^1].Add(part);
            }
        }

        return parts.Count == 0 ? [[]] : groups;
    }

    private static bool IsRangePair(List<CssComponentValue> pair)
    {
        if (pair is not [var low, var high] || Bound(low, double.NegativeInfinity) is not { } lower || Bound(high, double.PositiveInfinity) is not { } upper)
        {
            return false;
        }

        return lower <= upper;
    }

    private static double? Bound(CssComponentValue value, double infinite) => value switch
    {
        CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var word } } when word.Equals("infinite", StringComparison.OrdinalIgnoreCase) => infinite,
        CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true, Number: var n } } => n,
        _ => null,
    };

    private static bool IsSymbol(CssComponentValue value) => value switch
    {
        CssTokenValue { Token.Type: CssTokenType.String or CssTokenType.Url } => true,
        CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } => IsCounterStyleName(ident),
        CssFunction { Name: var name } => name.ToLowerInvariant() is "url" or "image" or "image-set" or "linear-gradient" or "radial-gradient",
        _ => false,
    };

    private static bool IsInteger(CssComponentValue value) => value is CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true } };

    private static bool IsNonNegative(CssComponentValue value) =>
        value is CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true, Number: >= 0 } };

    private static string? Keyword(List<CssComponentValue> parts, int index) =>
        index < parts.Count && parts[index] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var word } } ? word.ToLowerInvariant() : null;
}
