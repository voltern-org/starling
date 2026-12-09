using Starling.Dom;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

/// <summary>
/// Stable façade over the active HTML parser implementation.
/// Public callers (Engine, Headless) bind here so parser internals can change.
/// </summary>
/// <remarks>
/// The active parser is <see cref="HtmlTreeBuilder"/>, the spec-driven tree
/// construction stage. The earlier <c>TokenizingHtmlParser</c> is retained on
/// disk as the reference for the simplest token-to-DOM mapping. It remains
/// useful for diffing while we close the remaining edge-case gaps.
/// </remarks>
public static class HtmlParser
{
    /// <summary>Parses <paramref name="html"/> into a <see cref="Document"/>.</summary>
    /// <param name="html">The HTML source to parse.</param>
    /// <param name="scriptingEnabled">
    /// WHATWG HTML §13.2 scripting flag. The engine (which runs JS) passes
    /// <c>true</c> so <c>&lt;noscript&gt;</c> contents become inert raw text;
    /// the html5lib conformance harness leaves it <c>false</c>.
    /// </param>
    public static Document Parse(string html, bool scriptingEnabled = false)
        => HtmlTreeBuilder.Parse(html, scriptingEnabled, allowDeclarativeShadowRoots: false);

    /// <summary>Parses the document that a navigation creates. Its "allow
    /// declarative shadow roots" is true (HTML §7.5.1), so a <c>template</c> with
    /// <c>shadowrootmode</c> attaches a shadow root, in the source and in markup
    /// that <c>document.write</c> adds later.</summary>
    /// <param name="html">The HTML source to parse.</param>
    /// <param name="scriptingEnabled">The scripting flag, as for <see cref="Parse"/>.</param>
    public static Document ParseNavigatedDocument(string html, bool scriptingEnabled)
        => HtmlTreeBuilder.Parse(html, scriptingEnabled, allowDeclarativeShadowRoots: true);
}
