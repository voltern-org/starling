// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

public static class ElementMarkup
{
    extension(Element element)
    {
        public string InnerHTML
        {
            get => element.OwnerDocument?.IsHtml == false
                ? XmlMarkup.SerializeFragment(element, childrenOnly: true) : HtmlSerializer.SerializeChildren(element);
            set => element.SetInnerHTML(value, sanitizer: null, runScripts: false);
        }

        /// <summary>HTML §8.5.5 the <c>innerHTML</c> setter, with the parser
        /// options that a Trusted Types default policy decides.</summary>
        /// <param name="markup">The markup to parse.</param>
        /// <param name="sanitizer">The configuration that the parser sanitizes
        /// with as it parses. Null means no sanitization.</param>
        /// <param name="runScripts">True when the scripts of the markup run
        /// when the setter inserts them into a document.</param>
        public void SetInnerHTML(string markup, ParserSanitizer? sanitizer, bool runScripts)
        {
            using var reactions = new CustomElementReactionScope(element);
            var fragment = ParseLegacyFragment(element, markup, sanitizer, runScripts);

            // HTML "target for HTML insertion": markup set on a template replaces its contents.
            Node target = element is HtmlTemplateElement template ? template.Content : element;
            target.ReplaceAll(fragment);
        }

        public string OuterHTML
        {
            get => element.OwnerDocument?.IsHtml == false
                ? XmlMarkup.SerializeFragment(element, childrenOnly: false) : HtmlSerializer.SerializeNode(element);
            set => element.SetOuterHTML(value, sanitizer: null, runScripts: false);
        }

        /// <summary>HTML §8.5.6 the <c>outerHTML</c> setter, with the parser
        /// options that a Trusted Types default policy decides.</summary>
        /// <param name="markup">The markup to parse.</param>
        /// <param name="sanitizer">The configuration that the parser sanitizes
        /// with as it parses. Null means no sanitization.</param>
        /// <param name="runScripts">True when the scripts of the markup run
        /// when the setter inserts them into a document.</param>
        /// <exception cref="DomException">A <c>NoModificationAllowedError</c>
        /// when the parent is a document.</exception>
        public void SetOuterHTML(string markup, ParserSanitizer? sanitizer, bool runScripts)
        {
            var parent = element.ParentNode;
            if (parent is null)
            {
                return;
            }

            if (parent is Document)
            {
                throw DomException.Create("NoModificationAllowedError", "Cannot set outerHTML on a child of a document.");
            }

            using var reactions = new CustomElementReactionScope(parent);
            var context = parent as Element ?? BodyContext(element);
            parent.InsertBefore(ParseLegacyFragment(context, markup, sanitizer, runScripts, parent as ShadowRoot), element);
            parent.RemoveChild(element);
        }

        /// <summary>HTML §8.5.7 insertAdjacentHTML.</summary>
        /// <param name="position">One of <c>beforebegin</c>, <c>afterbegin</c>,
        /// <c>beforeend</c> and <c>afterend</c>, in any ASCII case.</param>
        /// <param name="markup">The markup to parse.</param>
        /// <param name="sanitizer">The configuration that the parser sanitizes
        /// with as it parses. Null means no sanitization.</param>
        /// <param name="runScripts">True when the scripts of the markup run
        /// when the method inserts them into a document.</param>
        public void InsertAdjacentHTML(string position, string markup, ParserSanitizer? sanitizer, bool runScripts)
        {
            Node? context;
            if (position.Equals("beforebegin", StringComparison.OrdinalIgnoreCase)
                || position.Equals("afterend", StringComparison.OrdinalIgnoreCase))
            {
                context = element.ParentNode;
                if (context is null or Document)
                {
                    throw DomException.Create("NoModificationAllowedError", $"insertAdjacentHTML: '{position}' needs a parent element.");
                }
            }
            else if (position.Equals("afterbegin", StringComparison.OrdinalIgnoreCase)
                || position.Equals("beforeend", StringComparison.OrdinalIgnoreCase))
            {
                context = element;
            }
            else
            {
                throw DomException.Create("SyntaxError", $"insertAdjacentHTML: '{position}' is not a valid position.");
            }

            var contextElement = context is Element e
                && !(e.OwnerDocument is { IsHtml: true } && e.LocalName == "html" && e.Namespace == Element.HtmlNamespace)
                ? e
                : BodyContext(element);
            element.TryAdjacentInsertionPoint(position, out var parent, out var before);
            using var reactions = new CustomElementReactionScope(element);
            parent?.InsertBefore(ParseLegacyFragment(contextElement, markup, sanitizer, runScripts, parent as ShadowRoot), before);
        }

        /// <summary>HTML §8.5.2 <c>getHTML()</c>.</summary>
        public string GetHTML(ShadowRootSelection shadowRoots) => HtmlSerializer.SerializeChildren(element, shadowRoots);
    }

    extension(ShadowRoot shadowRoot)
    {
        /// <summary>HTML <c>ShadowRoot.innerHTML</c>: the fragment is parsed
        /// with the host as the context element.</summary>
        public string InnerHTML
        {
            get => shadowRoot.OwnerDocument?.IsHtml == false
                ? XmlMarkup.SerializeFragment(shadowRoot, childrenOnly: true) : HtmlSerializer.SerializeChildren(shadowRoot);
            set => shadowRoot.SetInnerHTML(value, sanitizer: null, runScripts: false);
        }

        /// <summary>HTML §8.5.5 the <c>ShadowRoot.innerHTML</c> setter, with
        /// the parser options that a Trusted Types default policy decides.</summary>
        /// <param name="markup">The markup to parse.</param>
        /// <param name="sanitizer">The configuration that the parser sanitizes
        /// with as it parses. Null means no sanitization.</param>
        /// <param name="runScripts">True when the scripts of the markup run
        /// when the setter inserts them into a document.</param>
        public void SetInnerHTML(string markup, ParserSanitizer? sanitizer, bool runScripts)
        {
            using var reactions = new CustomElementReactionScope(shadowRoot);
            var fragment = ParseLegacyFragment(shadowRoot.Host, markup, sanitizer, runScripts, shadowRoot);
            shadowRoot.ReplaceAll(fragment);
        }

        /// <summary>HTML §8.5.2 <c>ShadowRoot.getHTML()</c>.</summary>
        public string GetHTML(ShadowRootSelection shadowRoots) => HtmlSerializer.SerializeChildren(shadowRoot, shadowRoots);
    }

    extension(Document)
    {
        /// <summary>HTML §8.5.2 <c>Document.parseHTML()</c> and
        /// <c>Document.parseHTMLUnsafe()</c>: a new HTML document with no
        /// browsing context, parsed with declarative shadow roots allowed and
        /// scripting disabled. Its scripts never run. The caller sets the
        /// document's origin.</summary>
        /// <param name="html">The markup to parse.</param>
        /// <param name="sanitizer">The configuration that the parser sanitizes
        /// with as it parses. Null means no sanitization.</param>
        public static Document ParseHTML(string html, ParserSanitizer? sanitizer)
        {
            ArgumentNullException.ThrowIfNull(html);
            var document = sanitizer is null
                ? HtmlTreeBuilder.Parse(html, scriptingEnabled: false, allowDeclarativeShadowRoots: true)
                : HtmlTreeBuilder.ParseSanitized(html, sanitizer);
            MarkScriptsStarted(document);
            document.ContentType = "text/html";
            return document;
        }
    }

    /// <summary>HTML §8.5.4 "fragment parsing algorithm steps" in the Legacy
    /// mode. XML documents use the XML fragment parser.</summary>
    /// <param name="context">The parser context element.</param>
    /// <param name="markup">The markup to parse.</param>
    /// <param name="sanitizer">The configuration that the parser sanitizes
    /// with as it parses. Null means no sanitization.</param>
    /// <param name="runScripts">False marks each script of the fragment
    /// "already started", so that it never runs.</param>
    /// <param name="shadow">The shadow root that supplies the registry when parsing its inner HTML.</param>
    /// <param name="contextual">Whether a range requested this fragment.</param>
    internal static DocumentFragment ParseLegacyFragment(Element context, string markup, ParserSanitizer? sanitizer, bool runScripts,
        ShadowRoot? shadow = null, bool contextual = false)
    {
        var document = context.OwnerDocument ?? new Document();
        if (!document.IsHtml)
        {
            return FrameDocumentParser.ParseXmlFragment(context, markup, runScripts, contextual, shadow);
        }

        if (sanitizer is not null || runScripts)
        {
            return HtmlTreeBuilder.ParseFragmentForInsertion(markup, context, document, sanitizer, runScripts,
                allowDeclarativeShadowRoots: false, registryShadow: shadow);
        }

        var target = context is HtmlTemplateElement template ? template.Content.OwnerDocument : context.OwnerDocument;
        var fragment = HtmlTreeBuilder.ParseFragment(markup, context, document, DynamicMarkupInsertion.ScriptingEnabledFor(target),
            allowDeclarativeShadowRoots: false, allowContentPatching: true, registryContext: (Node?)shadow ?? context);
        foreach (var node in fragment.Descendants())
        {
            if (node is Element { LocalName: "script" } script)
            {
                script.ScriptAlreadyStarted = true;
            }
        }

        return fragment;
    }

    // The fragment parser marks every script it creates "already started",
    // including those in declarative shadow roots.
    private static void MarkScriptsStarted(Node root)
    {
        foreach (var node in root.ShadowIncludingDescendants())
        {
            if (node is Element { LocalName: "script" } script)
            {
                script.ScriptAlreadyStarted = true;
            }
        }
    }

    private static Element BodyContext(Element element) =>
        (element.OwnerDocument ?? new Document()).CreateElement("body", Element.HtmlNamespace);
}
