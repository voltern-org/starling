// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

public static class ElementMarkup
{
    extension(Element element)
    {
        public string InnerHTML
        {
            get => HtmlSerializer.SerializeChildren(element);
            set
            {
                using var reactions = new CustomElementReactionScope(element);
                var fragment = ParseFragment(element, value);

                // HTML "target for HTML insertion": markup set on a template replaces its contents.
                Node target = element is HtmlTemplateElement template ? template.Content : element;
                while (target.FirstChild is { } child)
                {
                    target.RemoveChild(child);
                }

                target.AppendChild(fragment);
            }
        }

        public string OuterHTML
        {
            get => HtmlSerializer.SerializeNode(element);
            set
            {
                // HTML §8.5.2 outerHTML setter.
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
                parent.InsertBefore(ParseFragment(context, value), element);
                parent.RemoveChild(element);
            }
        }

        /// <summary>HTML §8.5.3 insertAdjacentHTML.</summary>
        public void InsertAdjacentHTML(string position, string markup)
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
            parent?.InsertBefore(ParseFragment(contextElement, markup), before);
        }

        /// <summary>HTML §8.5.2 <c>getHTML()</c>.</summary>
        public string GetHTML(ShadowRootSelection shadowRoots) => HtmlSerializer.SerializeChildren(element, shadowRoots);

        /// <summary>HTML §8.5.2 <c>setHTMLUnsafe()</c>: the markup may hold
        /// declarative shadow roots, and a template element receives it in its
        /// template contents.</summary>
        public void SetHTMLUnsafe(string html)
        {
            ArgumentNullException.ThrowIfNull(html);
            Node target = element is HtmlTemplateElement template ? template.Content : element;
            UnsafelySetHtml(target, element, html);
        }
    }

    extension(ShadowRoot shadowRoot)
    {
        /// <summary>HTML <c>ShadowRoot.innerHTML</c>: the fragment is parsed
        /// with the host as the context element.</summary>
        public string InnerHTML
        {
            get => HtmlSerializer.SerializeChildren(shadowRoot);
            set
            {
                using var reactions = new CustomElementReactionScope(shadowRoot);
                var fragment = ParseFragment(shadowRoot.Host, value);
                while (shadowRoot.FirstChild is { } child)
                {
                    shadowRoot.RemoveChild(child);
                }

                shadowRoot.AppendChild(fragment);
            }
        }

        /// <summary>HTML §8.5.2 <c>ShadowRoot.getHTML()</c>.</summary>
        public string GetHTML(ShadowRootSelection shadowRoots) => HtmlSerializer.SerializeChildren(shadowRoot, shadowRoots);

        /// <summary>HTML §8.5.2 <c>ShadowRoot.setHTMLUnsafe()</c>: the host is
        /// the context element.</summary>
        public void SetHTMLUnsafe(string html)
        {
            ArgumentNullException.ThrowIfNull(html);
            UnsafelySetHtml(shadowRoot, shadowRoot.Host, html);
        }
    }

    extension(Document)
    {
        /// <summary>HTML §8.5.2 <c>Document.parseHTMLUnsafe()</c>: a new HTML
        /// document with no browsing context, parsed with declarative shadow
        /// roots allowed and scripting disabled. Its scripts never run. The
        /// caller sets the document's origin.</summary>
        public static Document ParseHTMLUnsafe(string html)
        {
            ArgumentNullException.ThrowIfNull(html);
            var document = HtmlTreeBuilder.Parse(html, scriptingEnabled: false, allowDeclarativeShadowRoots: true);
            MarkScriptsStarted(document);
            document.ContentType = "text/html";
            return document;
        }
    }

    // HTML §8.5.2 "unsafely set HTML": parse with declarative shadow roots
    // allowed, then replace all with the fragment within target.
    private static void UnsafelySetHtml(Node target, Element context, string html)
    {
        using var reactions = new CustomElementReactionScope(context);
        var fragment = HtmlTreeBuilder.ParseFragment(html, context, context.OwnerDocument ?? new Document(), scriptingEnabled: false, allowDeclarativeShadowRoots: true, allowContentPatching: true);
        MarkScriptsStarted(fragment);
        target.ReplaceChildren([fragment]);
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

    private static DocumentFragment ParseFragment(Element context, string markup)
    {
        var fragment = HtmlTreeBuilder.ParseFragment(markup, context, context.OwnerDocument ?? new Document(), scriptingEnabled: false, allowDeclarativeShadowRoots: false, allowContentPatching: true);
        foreach (var node in fragment.Descendants())
        {
            if (node is Element { LocalName: "script" } script)
            {
                script.ScriptAlreadyStarted = true;
            }
        }

        return fragment;
    }
}
