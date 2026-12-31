using Starling.Css.Tokenizer;

namespace Starling.Css.Parser;

public sealed record StyleSheet(
    string Source,
    IReadOnlyList<CssRule> Rules,
    StyleOrigin Origin = StyleOrigin.Author)
{
    /// <summary>The media query list the sheet's style rules apply under,
    /// such as the <c>media</c> attribute of its <c>&lt;style&gt;</c> or
    /// <c>&lt;link&gt;</c> element (HTML §4.2.4, §4.2.6); null for all media.
    /// The cascade evaluates it against the current media context.</summary>
    public string? Media { get; init; }

    /// <summary>The base for relative URLs in this sheet. A null value
    /// uses the document base URL.</summary>
    public Starling.Url.Url? BaseUrl { get; init; }

    /// <summary>The element that owns the sheet, such as its
    /// <c>&lt;style&gt;</c>; null for a sheet without one. CSS Cascade 6
    /// §2.5.1: its parent element, or the host when its parent is a shadow
    /// root, is the scoping root of an <c>@scope</c> without a prelude.</summary>
    public Starling.Dom.Element? OwnerNode { get; init; }
}

public abstract record CssRule;

public sealed record StyleRule(
    IReadOnlyList<CssComponentValue> Prelude,
    IReadOnlyList<CssDeclaration> Declarations,
    IReadOnlyList<CssRule>? NestedRules = null) : CssRule
{
    public IReadOnlyList<CssRule> NestedRulesOrEmpty => NestedRules ?? [];

    /// <summary>CSS Nesting 1 §3.2: declarations of a style rule's block that
    /// follow a nested rule, or that sit directly in a nested group rule. The
    /// prelude is <c>&amp;</c>, so they match like their parent rule.</summary>
    public required bool IsNestedDeclarations { get; init; }
}

public sealed record AtRule(
    string Name,
    IReadOnlyList<CssComponentValue> Prelude,
    IReadOnlyList<CssRule> Rules,
    IReadOnlyList<CssDeclaration> Declarations) : CssRule
{
    /// <summary>True when the rule ended with a <c>{}</c> block rather than a
    /// semicolon, so <c>@layer a {}</c> differs from <c>@layer a;</c>.</summary>
    public required bool HasBlock { get; init; }

    /// <summary>True for a block that holds an imported sheet's rules under
    /// the import's conditions, so name-defining rules inside it count as
    /// top level.</summary>
    internal bool FromImport { get; init; }
}

public sealed record CssDeclaration(
    string Name,
    IReadOnlyList<CssComponentValue> Value,
    bool Important = false)
{
    /// <summary>After a CSSOM edit removes one pending longhand, the
    /// remaining longhands still parse their shared shorthand at computation.</summary>
    internal string? PendingShorthand { get; init; }

    /// <summary>The base for URLs when the declaration was parsed. An
    /// edited inline style can have declarations with different bases.</summary>
    internal Starling.Url.Url? BaseUrl { get; init; }
}

/// <summary>
/// A declaration value whose serialization is its source text (CSS Variables 1
/// §4.1): a custom property value or an <c>@property</c> initial value.
/// <see cref="Text"/> is the author's text between the colon and the end of the
/// value, comments included, with leading and trailing white space removed.
/// A value built by <c>var()</c> substitution builds its text on first read.
/// </summary>
public sealed class SourcedComponentValues : IReadOnlyList<CssComponentValue>
{
    private readonly IReadOnlyList<CssComponentValue> values;
    private Func<string>? _build;
    private string? _text;
    private readonly int _pendingTextDepth;

    public SourcedComponentValues(IReadOnlyList<CssComponentValue> values, string text)
    {
        this.values = values;
        _text = text;
    }

    internal SourcedComponentValues(IReadOnlyList<CssComponentValue> values, Func<string> text)
    {
        this.values = values;
        _build = text;
    }

    /// <summary>The base URL of the style sheet that declared the value; null for the document's.</summary>
    internal Starling.Url.Url? BaseUrl { get; init; }

    /// <summary>The number of values, this one included, whose text the
    /// first read of <see cref="Text"/> builds one inside the other; 0 once
    /// the text exists.</summary>
    internal int PendingTextDepth
    {
        get => _text is null ? _pendingTextDepth : 0;
        init => _pendingTextDepth = value;
    }

    public string Text
    {
        get
        {
            if (_text is null)
            {
                _text = _build!();
                _build = null;
            }

            return _text;
        }
    }

    public int Count => values.Count;

    public CssComponentValue this[int index] => values[index];

    public IEnumerator<CssComponentValue> GetEnumerator() => values.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

public abstract record CssComponentValue
{
    // CSS Values 5 §8.7.2. The marker follows substituted tokens into
    // custom properties until the receiving declaration can check its URLs.
    internal bool AttributeTainted { get; init; }
}

public sealed record CssTokenValue(CssToken Token) : CssComponentValue;

public sealed record CssSimpleBlock(
    CssTokenType StartToken,
    IReadOnlyList<CssComponentValue> Values) : CssComponentValue;

public sealed record CssFunction(
    string Name,
    IReadOnlyList<CssComponentValue> Values) : CssComponentValue
{
    // Tree of a projected --function() relative to the element's tree.
    internal int CallScopeRank { get; init; }

    // An attr() name may come from a variable at computed-value time.
    internal IReadOnlyDictionary<string, string>? AttributeNamespaces { get; init; }

    // The exporting host for an attr() written in a ::part() rule.
    internal Starling.Dom.Element? AttributeOrigin { get; init; }
}
