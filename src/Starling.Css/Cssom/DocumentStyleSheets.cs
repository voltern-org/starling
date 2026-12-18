// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Dom;

namespace Starling.Css.Cssom;

public static class DocumentStyleSheets
{
    private sealed record ElementSheet(string Source, int BlockVersion, CssomStyleSheet Sheet);

    private static readonly ConditionalWeakTable<Element, ElementSheet> ElementSheets = new();
    private static readonly ConditionalWeakTable<Element, CssomStyleSheet> LinkSheets = new();

    /// <summary>HTML §4.6.8 link type "stylesheet": associates the fetched
    /// <paramref name="parsed"/> sheet with <paramref name="link"/>, or removes
    /// the association when <paramref name="parsed"/> is null. A sheet already
    /// fetched from <paramref name="href"/> is kept, so it keeps its CSSOM
    /// identity and edits. A change invalidates the document's cascade.
    /// <paramref name="originClean"/> is false when the response came from
    /// another origin without CORS allowing it.</summary>
    public static void SetLinkSheet(Element link, StyleSheet? parsed, string? href, bool originClean)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (parsed is null)
        {
            if (!LinkSheets.Remove(link))
            {
                return;
            }
        }
        else
        {
            if (LinkSheets.TryGetValue(link, out var current) && current.Href == href && current.OriginClean == originClean)
            {
                return;
            }

            var sheet = new CssomStyleSheet(parsed, link, href, originClean);
            LinkSheets.AddOrUpdate(link, sheet);
            sheet.AddToStyleSheetSets(HtmlLinkElements.IsAlternateStyleSheet(link));
        }

        link.OwnerDocument?.NotifyStyleSheetsChanged();
    }

    extension(Document document)
    {
        /// <summary>The sheets of the document's <c>&lt;style&gt;</c> and
        /// <c>&lt;link&gt;</c> elements, in tree order.</summary>
        public IReadOnlyList<CssomStyleSheet> StyleSheets
        {
            get
            {
                var sheets = new List<CssomStyleSheet>();
                foreach (var element in document.DescendantElements())
                {
                    if (element.Sheet is { } sheet)
                    {
                        sheets.Add(sheet);
                    }
                }

                return sheets;
            }
        }

        /// <summary>CSSOM §6.1.4 <c>adoptedStyleSheets</c> of the document.</summary>
        public IReadOnlyList<CssomStyleSheet> AdoptedStyleSheets
        {
            get => DocumentOrShadowRoot.GetAdoptedStyleSheets(document);
            set => DocumentOrShadowRoot.SetAdoptedStyleSheets(document, value);
        }
    }

    extension(Element element)
    {
        /// <summary>The CSSOM sheet of a <c>&lt;style&gt;</c> element, or of a
        /// connected <c>&lt;link&gt;</c> whose sheet has loaded; null otherwise.
        /// The same <c>&lt;style&gt;</c> sheet is returned, and keeps its CSSOM
        /// edits, until the element's text changes.</summary>
        public CssomStyleSheet? Sheet
        {
            get
            {
                if (element.LocalName.Equals("link", StringComparison.OrdinalIgnoreCase))
                {
                    // HTML §4.2.4: a removed link no longer has a sheet.
                    if (!element.IsConnected || !LinkSheets.TryGetValue(element, out var linkSheet))
                    {
                        return null;
                    }

                    linkSheet.SyncOwnerMedia();
                    return linkSheet;
                }

                if (!element.LocalName.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                // HTML "update a style block": a style of another type has no sheet.
                if (!HtmlStyleElements.HasCssType(element))
                {
                    return null;
                }

                // TextContent allocates a new string on each read, so compare values.
                var source = element.TextContent ?? string.Empty;

                // HTML "update a style block": a style the policy blocks has no sheet.
                if (!InlineStylePolicy.Allows(element, InlineStyleKind.StyleElement, source))
                {
                    return null;
                }

                // HTML "update a style block" gives the element a new sheet, also when the text stays the same.
                var version = HtmlStyleElements.BlockVersion(element);
                if (!ElementSheets.TryGetValue(element, out var entry) || entry.BlockVersion != version
                    || !string.Equals(entry.Source, source, StringComparison.Ordinal))
                {
                    entry = new(source, version, new CssomStyleSheet(CssParser.ParseStyleSheet(source, StyleOrigin.Author), element, href: null, originClean: true));
                    ElementSheets.AddOrUpdate(element, entry);
                    // The style block update offered the title; this sets the sheet's disabled flag.
                    entry.Sheet.AddToStyleSheetSets(alternate: false);
                }

                entry.Sheet.SyncOwnerMedia();
                return entry.Sheet;
            }
        }
    }
}

/// <summary>The live list of the style sheets of a document or shadow root
/// (CSSOM §6.2.1 StyleSheetList).</summary>
public sealed class CssomStyleSheetList
{
    private static readonly ConditionalWeakTable<Node, CssomStyleSheetList> Lists = new();
    private readonly Node _root;

    private CssomStyleSheetList(Node root)
    {
        _root = root;
    }

    /// <summary>The one list of <paramref name="document"/>.</summary>
    public static CssomStyleSheetList For(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Lists.GetValue(document, d => new CssomStyleSheetList(d));
    }

    /// <summary>The one list of <paramref name="shadowRoot"/>: the sheets of the
    /// <c>&lt;style&gt;</c> and <c>&lt;link&gt;</c> elements in its tree.</summary>
    public static CssomStyleSheetList For(ShadowRoot shadowRoot)
    {
        ArgumentNullException.ThrowIfNull(shadowRoot);
        return Lists.GetValue(shadowRoot, r => new CssomStyleSheetList(r));
    }

    public int Length => Sheets().Count;

    /// <summary>The sheet at <paramref name="index"/>, or null past the end.</summary>
    public CssomStyleSheet? Item(int index)
    {
        var sheets = Sheets();
        return (uint)index < (uint)sheets.Count ? sheets[index] : null;
    }

    private IReadOnlyList<CssomStyleSheet> Sheets()
    {
        if (_root is Document document)
        {
            return document.StyleSheets;
        }

        var sheets = new List<CssomStyleSheet>();
        foreach (var element in _root.DescendantElements())
        {
            if (element.Sheet is { } sheet)
            {
                sheets.Add(sheet);
            }
        }

        return sheets;
    }
}
