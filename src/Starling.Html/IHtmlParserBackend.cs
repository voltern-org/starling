// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Html;

/// <summary>
/// The HTML-parser backend behind <see cref="HtmlParsing.Backend"/>. Both
/// <see cref="Parse"/> (full document) and <see cref="ParseFragment"/>
/// (<c>innerHTML</c> and friends) route through here, so a backend covers every
/// parse path, not just document load.
/// </summary>
public interface IHtmlParserBackend
{
    /// <summary>Backend identifier, e.g. <c>"starling"</c>.</summary>
    string Name { get; }

    /// <summary>Parses a full document. See <see cref="HtmlParser.Parse"/> for the
    /// <paramref name="scriptingEnabled"/> contract.</summary>
    Document Parse(string html, bool scriptingEnabled);

    /// <summary>Runs the HTML fragment parsing algorithm (§13.4) for
    /// <paramref name="markup"/> in the context of <paramref name="context"/>,
    /// returning a <see cref="DocumentFragment"/> owned by
    /// <paramref name="ownerDocument"/>.</summary>
    DocumentFragment ParseFragment(string markup, Element context, Document ownerDocument);

    /// <summary>Parses a document whose "allow declarative shadow roots" is true:
    /// a document that navigation creates, or one from <c>parseHTMLUnsafe</c>
    /// (HTML §8.5.2), which passes <paramref name="scriptingEnabled"/> false.</summary>
    Document ParseWithDeclarativeShadowRoots(string html, bool scriptingEnabled);

    /// <summary>Parses an iframe srcdoc document: one that allows declarative shadow
    /// roots and is never in quirks mode.</summary>
    Document ParseIframeSrcdoc(string html, bool scriptingEnabled);

    /// <summary>The fragment parsing algorithm with "allow declarative shadow
    /// roots" set (HTML §8.5.2 <c>setHTMLUnsafe</c>).</summary>
    DocumentFragment ParseFragmentWithDeclarativeShadowRoots(string markup, Element context, Document ownerDocument);
}
