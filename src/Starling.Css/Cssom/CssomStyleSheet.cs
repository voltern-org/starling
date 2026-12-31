// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Dom;

namespace Starling.Css.Cssom;

/// <summary>A live CSSOM style sheet (CSSOM §6.1.2 CSSStyleSheet): the sheet of
/// a <c>&lt;style&gt;</c> or <c>&lt;link&gt;</c> element or a constructed sheet.
/// The cascade reads <see cref="CascadeSheet"/>, so a CSSOM edit changes
/// computed style.</summary>
public sealed class CssomStyleSheet : IStyleSheet
{
    private readonly HashSet<Node> _adopters = [];
    private string _text;
    private bool _disabled;

    // The title of a style element's sheet: the element's title at the style block update that the sheet is for.
    private readonly string? _styleTitle;

    // The preferred style sheet set name that the disabled flag last followed; null for a sheet outside the sets.
    private string? _setName;
    private StyleSheet? _cascade;
    private bool _cascadeDisabled;

    // The URL the sheet's relative URLs resolve against; null for the document's base URL.
    private readonly Starling.Url.Url? _baseUrl;
    private string? _ownerMedia;

    public CssomStyleSheet(StyleSheet parsed)
        : this(parsed, ownerNode: null, href: null, originClean: true)
    {
    }

    internal CssomStyleSheet(StyleSheet parsed, Element? ownerNode, string? href, bool originClean)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        _text = parsed.Source;
        _baseUrl = parsed.BaseUrl;
        OwnerNode = ownerNode;
        Href = href;
        OriginClean = originClean;
        _ownerMedia = ownerNode?.GetAttribute("media");
        _styleTitle = ownerNode is { LocalName: "style" } ? HtmlStyleElements.BlockTitle(ownerNode) : null;
        Media = new CssomMediaList(_ownerMedia ?? parsed.Media ?? string.Empty, MarkChanged);
        Rules = new CssomRuleList(this, MarkChanged);
        foreach (var rule in parsed.Rules)
        {
            Rules.Add(rule, CssomRuleContext.StyleSheet);
        }

        // The parsed sheet keeps its identity until the first edit, so the
        // cascade can reuse its index.
        // A sheet fetched once for several links shares one index unless an
        // @scope needs its owner.
        _cascade = parsed with
        {
            Media = Media.Length == 0 ? null : Media.MediaText,
            OwnerNode = HasScopeRule(parsed.Rules) ? ownerNode : parsed.OwnerNode,
        };
        if (_cascade.Media == parsed.Media && _cascade.OwnerNode == parsed.OwnerNode)
        {
            _cascade = parsed;
        }
    }

    private static bool HasScopeRule(IReadOnlyList<CssRule> rules)
    {
        foreach (var rule in rules)
        {
            var found = rule switch
            {
                AtRule at => at.Name.Equals("scope", StringComparison.OrdinalIgnoreCase) || HasScopeRule(at.Rules),
                StyleRule style => HasScopeRule(style.NestedRulesOrEmpty),
                _ => false,
            };
            if (found)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The sheet that <paramref name="ownerRule"/> imported from <paramref name="href"/>.</summary>
    internal CssomStyleSheet(StyleSheet parsed, CssomImportRule ownerRule, string href, bool originClean)
        : this(parsed with { Media = ownerRule.Media.Length == 0 ? null : ownerRule.Media.MediaText }, ownerNode: null, href, originClean)
    {
        OwnerRule = ownerRule;
        // CSSOM §6.4.5: the sheet's media is the rule's media object. The
        // rule's cascade form applies it, so an edit notifies the rule.
        Media = ownerRule.Media;
    }

    private CssomStyleSheet(Document constructorDocument, string media, bool disabled, Starling.Url.Url? baseUrl)
    {
        _text = string.Empty;
        _baseUrl = baseUrl;
        ConstructorDocument = constructorDocument;
        _disabled = disabled;
        OriginClean = true;
        Media = new CssomMediaList(media, MarkChanged);
        Rules = new CssomRuleList(this, MarkChanged);
    }

    /// <summary>CSSOM §6.1.2 <c>new CSSStyleSheet()</c>: an empty constructed
    /// sheet that only roots whose node document is
    /// <paramref name="constructorDocument"/> can adopt.</summary>
    public static CssomStyleSheet Construct(Document constructorDocument, bool disabled) =>
        Construct(constructorDocument, string.Empty, disabled);

    /// <summary>A constructed sheet whose media list is <paramref name="media"/>
    /// and whose URLs resolve against <paramref name="baseUrl"/>, or the
    /// document's base URL when it is null.</summary>
    public static CssomStyleSheet Construct(Document constructorDocument, string media, bool disabled, Starling.Url.Url? baseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(constructorDocument);
        return new(constructorDocument, media ?? string.Empty, disabled, baseUrl);
    }

    /// <summary>The <c>&lt;style&gt;</c> or <c>&lt;link&gt;</c> element of the
    /// sheet, or null after removal or for a constructed sheet.</summary>
    public Element? OwnerNode { get; private set; }

    internal void DetachOwner()
    {
        if (_cascade is { OwnerNode: not null })
        {
            _cascade = _cascade with { OwnerNode = null };
        }
        OwnerNode = null;
        _setName = null;
    }

    /// <summary>The document a constructed sheet was made for, or null when
    /// the sheet was not constructed.</summary>
    public Document? ConstructorDocument { get; }

    public string Type => "text/css";

    /// <summary>The absolute URL a <c>&lt;link&gt;</c> sheet was fetched from;
    /// null for other sheets.</summary>
    public string? Href { get; }

    /// <summary>The title of the sheet, or null without one. A style
    /// element's sheet keeps the <c>title</c> attribute that the element had
    /// at its last style block update. A link's sheet follows the link's
    /// attribute. An owner outside a document tree gives no title.</summary>
    public string? Title => OwnerNode is { LocalName: "link" } link ? TitleAttribute(link) : _styleTitle;

    private static string? TitleAttribute(Element owner) =>
        owner.GetAttribute("title") is { Length: > 0 } title && owner.GetRootNode(default) is Document ? title : null;

    /// <summary>CSSOM §6.3 "add a CSS style sheet" steps 3 to 5, for the
    /// sheet of a style or link element. <paramref name="alternate"/> is the
    /// sheet's alternate flag.</summary>
    internal void AddToStyleSheetSets(bool alternate)
    {
        if (OwnerNode?.OwnerDocument is not { } document)
        {
            return;
        }

        var title = Title;
        if (title is not null && !alternate)
        {
            document.OfferPreferredStyleSheetSet(title);
        }

        _setName = document.PreferredStyleSheetSetName;
        _disabled = title is not null && !string.Equals(title, _setName, StringComparison.Ordinal);
    }

    /// <summary>The media the sheet applies to. It starts as the owner
    /// element's <c>media</c> attribute or the constructor's media option.</summary>
    public CssomMediaList Media { get; }

    /// <summary>The sheet whose <c>@import</c> rule imported this one, or null.</summary>
    public CssomStyleSheet? ParentStyleSheet => OwnerRule?.ParentStyleSheet;

    /// <summary>The <c>@import</c> rule that imported this sheet, or null.</summary>
    public CssomImportRule? OwnerRule { get; }

    /// <summary>A disabled sheet contributes no rules to the cascade. A
    /// sheet with a title starts disabled when its title is not the
    /// document's preferred style sheet set name (CSSOM §6.3). A change of
    /// the title alone leaves the flag.</summary>
    public bool Disabled
    {
        get
        {
            // CSSOM §6.3 "enable a CSS style sheet set" runs when the
            // preferred name changes, and sets the flag of each titled sheet.
            if (_setName is not null && OwnerNode?.OwnerDocument is { } document
                && !string.Equals(_setName, document.PreferredStyleSheetSetName, StringComparison.Ordinal))
            {
                _setName = document.PreferredStyleSheetSetName;
                if (Title is { } title)
                {
                    _disabled = !string.Equals(title, _setName, StringComparison.Ordinal);
                }
            }

            return _disabled;
        }

        set
        {
            if (Disabled != value)
            {
                _disabled = value;
                MarkChanged();
            }
        }
    }

    /// <summary>CSSOM §6.1.2 origin-clean flag: false for a sheet fetched from
    /// another origin without CORS allowing it.</summary>
    public bool OriginClean { get; }

    /// <summary>CSSOM §6.1.2 <c>cssRules</c>. Throws SecurityError when the
    /// sheet is not <see cref="OriginClean"/>.</summary>
    public CssomRuleList CssRules
    {
        get
        {
            ThrowUnlessOriginClean();
            return Rules;
        }
    }

    /// <summary>The rules whatever the origin-clean flag, for the engine's own reads.</summary>
    internal CssomRuleList Rules { get; }

    private void ThrowUnlessOriginClean()
    {
        if (!OriginClean)
        {
            throw DomException.Create("SecurityError", "The rules of a cross-origin style sheet are not readable.");
        }
    }

    /// <summary>The rules as the cascade reads them. Each CSSOM edit replaces
    /// this object.</summary>
    public StyleSheet CascadeSheet
    {
        get
        {
            // The disabled flag of a titled sheet follows the document's
            // preferred style sheet set, which no edit of this sheet changes.
            var disabled = Disabled;
            if (_cascade is null || disabled != _cascadeDisabled)
            {
                _cascadeDisabled = disabled;
                _cascade = new StyleSheet(_text, disabled ? [] : [.. Rules.CascadeRules], StyleOrigin.Author)
                {
                    Media = Media.Length == 0 ? null : Media.MediaText,
                    BaseUrl = _baseUrl,
                    OwnerNode = OwnerNode,
                };
            }

            return _cascade;
        }
    }

    /// <summary>CSSOM §6.1.2 <c>insertRule</c>. Throws SyntaxError when
    /// <paramref name="rule"/> is not exactly one valid rule or is an
    /// <c>@import</c> in a constructed sheet, IndexSizeError when
    /// <paramref name="index"/> is past the end, and HierarchyRequestError or
    /// InvalidStateError when the rule cannot sit there. Returns the index.</summary>
    public int InsertRule(string rule, int index)
    {
        ThrowUnlessOriginClean();
        var parsed = CssomRule.Parse(rule, CssomRuleContext.StyleSheet, Rules.Selectors);
        if (parsed is CssomImportRule && ConstructorDocument is not null)
        {
            throw DomException.Create("SyntaxError", $"'{rule}' is not a valid rule for this sheet.");
        }

        return Rules.Insert(parsed, index, CssomRuleContext.StyleSheet);
    }

    /// <summary>CSSOM §6.1.2 <c>deleteRule</c>. Throws IndexSizeError when no
    /// rule has <paramref name="index"/>.</summary>
    public void DeleteRule(int index)
    {
        ThrowUnlessOriginClean();
        Rules.RemoveAt(index);
    }

    /// <summary>The legacy <c>removeRule</c>: <see cref="DeleteRule"/>.</summary>
    public void RemoveRule(int index) => DeleteRule(index);

    /// <summary>CSSOM §6.1.2 <c>replaceSync</c>: replaces every rule with the
    /// rules of <paramref name="text"/>, without <c>@import</c> rules. Throws
    /// NotAllowedError on a sheet that was not constructed.</summary>
    public void ReplaceSync(string text)
    {
        if (ConstructorDocument is null)
        {
            throw DomException.Create("NotAllowedError", "Only a constructed style sheet can be replaced.");
        }

        var parsed = CssParser.ParseStyleSheet(text ?? string.Empty);
        Rules.Clear();
        foreach (var rule in parsed.Rules)
        {
            if (rule is not AtRule at || !at.Name.Equals("import", StringComparison.OrdinalIgnoreCase))
            {
                Rules.Add(rule, CssomRuleContext.StyleSheet);
            }
        }

        _text = parsed.Source;
        MarkChanged();
    }

    /// <summary>HTML §4.2.4, §4.2.6: a new <c>media</c> attribute value on the
    /// owner element replaces the sheet's media list.</summary>
    internal void SyncOwnerMedia()
    {
        var media = OwnerNode?.GetAttribute("media");
        if (OwnerNode is null || media == _ownerMedia)
        {
            return;
        }

        _ownerMedia = media;
        Media.MediaText = media ?? string.Empty;
    }

    internal void AddAdopter(Node root) => _adopters.Add(root);

    internal void RemoveAdopter(Node root) => _adopters.Remove(root);

    private void MarkChanged()
    {
        _cascade = null;
        OwnerRule?.NotifyImportChanged();
        OwnerNode?.OwnerDocument?.NotifyStyleSheetsChanged();
        foreach (var root in _adopters)
        {
            root.OwnerDocument?.NotifyStyleSheetsChanged();
        }
    }
}
