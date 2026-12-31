// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>
/// The HTML <c>&lt;template&gt;</c> element (DOM §4.13.3 / HTML §4.12.3). Its
/// parsed children do not become normal child nodes — they live in a separate
/// <see cref="Content"/> fragment.
/// </summary>
/// <remarks>
/// The content fragment belongs to the node document's inert template
/// document. It has no browsing context and does not run scripts.
/// </remarks>
public sealed class HtmlTemplateElement : Element
{
    private DocumentFragment? _content;

    public HtmlTemplateElement(string tagName, string? @namespace = null)
        : base(tagName, @namespace)
    {
    }

    internal HtmlTemplateElement(string qualifiedName, string localName, string? prefix)
        : base(qualifiedName, localName, prefix, HtmlNamespace)
    {
    }

    internal TemplateContents? ExistingContents => _content as TemplateContents;

    /// <summary>The template's content fragment, created on first access and
    /// owned by a dedicated inert document.</summary>
    public DocumentFragment Content => _content ??= new TemplateContents(this)
    {
        OwnerDocument = (OwnerDocument ?? new Document()).TemplateDocument,
    };

    internal sealed class TemplateContents(HtmlTemplateElement host) : DocumentFragment
    {
        internal HtmlTemplateElement Host { get; } = host;
    }

    /// <summary>HTML §13.2.6.4.4: a declarative shadow root template parses
    /// its contents into <paramref name="shadowRoot"/>.</summary>
    internal void UseAsTemplateContents(ShadowRoot shadowRoot) => _content = shadowRoot;

    /// <summary>The patch that the HTML parser applies with this template,
    /// from "prepare content patching" until the template end tag. Null
    /// otherwise: the parser then inserts into <see cref="Content"/>.</summary>
    internal TemplateContentPatch? ContentPatch { get; set; }
}

/// <summary>HTML §4.12.3: the insertion target, the insertion start marker,
/// the insertion end marker and the template content namespace of a template
/// element that patches content.</summary>
/// <param name="InsertionTarget">The parent of the start marker when the patch started.</param>
/// <param name="StartMarker">The <c>marker</c> or <c>start</c> processing instruction.</param>
/// <param name="EndMarker">Null when the range runs to the end of the insertion target.</param>
/// <param name="ContentNamespace">The HTML, SVG or MathML namespace.</param>
internal sealed record TemplateContentPatch(
    Node InsertionTarget,
    ProcessingInstruction StartMarker,
    ProcessingInstruction? EndMarker,
    string ContentNamespace);
