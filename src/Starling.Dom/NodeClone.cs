namespace Starling.Dom;

/// <summary>
/// DOM §4.4.4 cloneNode primitives, lifted to <see cref="Starling.Dom"/> so
/// algorithms in this project (Range cloneContents / extractContents) can
/// duplicate subtrees without reaching into the binding layer.
/// </summary>
/// <remarks>
/// The JS-visible <c>cloneNode</c> in <c>Starling.Bindings</c> still owns the
/// wrapper-cache / prototype routing — that's where the JS shape lives.
/// What this class adds is the engine-internal clone walk for host-side
/// operations.
/// </remarks>
public static class NodeClone
{
    /// <summary>Omits light children but includes a clonable shadow tree.</summary>
    public static Node Shallow(Node source) => Clone(source, deep: false);

    public static Node Deep(Node source) => Clone(source, deep: true);

    private static Node Clone(Node source, bool deep)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var reactions = new CustomElementReactionScope(source);
        var doc = source.OwnerDocument ?? (source as Document);
        Node clone = source switch
        {
            Element el => CloneElementWithState(doc, el),
            CData cd => doc?.CreateCDataSection(cd.Data) ?? new CData(cd.Data),
            Text t => doc?.CreateTextNode(t.Data) ?? new Text(t.Data),
            Comment c => doc?.CreateComment(c.Data) ?? new Comment(c.Data),
            ProcessingInstruction pi => doc?.CreateProcessingInstruction(pi.Target, pi.Data)
                ?? new ProcessingInstruction(pi.Target, pi.Data),
            ShadowRoot => throw DomException.Create("NotSupportedError", "A shadow root cannot be cloned."),
            DocumentFragment when doc is not null => doc.CreateDocumentFragment(),
            DocumentFragment => new DocumentFragment(),
            DocumentType dt => doc?.CreateDocumentType(dt.Name, dt.PublicId, dt.SystemId)
                ?? new DocumentType(dt.Name, dt.PublicId, dt.SystemId),
            _ => source, // unknown node types — pass through
        };

        if (ReferenceEquals(clone, source))
        {
            return clone;
        }

        if (deep)
        {
            CopyChildren(source, clone);
            if (source is HtmlTemplateElement template && clone is HtmlTemplateElement copy)
            {
                CopyChildren(template.Content, copy.Content);
            }
        }

        if (source is Element { ShadowRoot: { Clonable: true } root } && clone is Element host)
        {
            var shadow = host.AttachShadow(new ShadowRootInit
            {
                Mode = root.Mode,
                DelegatesFocus = root.DelegatesFocus,
                SlotAssignment = root.SlotAssignment,
                Clonable = true,
                Serializable = root.Serializable,
            });
            CopyChildren(root, shadow);
        }

        return clone;
    }

    private static void CopyChildren(Node source, Node clone)
    {
        for (var c = source.FirstChild; c is not null; c = c.NextSibling)
        {
            clone.AppendChild(Deep(c));
        }
    }

    private static Element CloneElementWithState(Document? doc, Element el)
    {
        var clone = doc is not null ? CloneElement(doc, el)
            : el.Namespace == Element.HtmlNamespace ? new Element(el.TagName, el.Namespace)
            : Element.CreateNamespaced(el.Namespace, el.TagName);
        if (doc is null && el.IsValue is { } isValue)
        {
            clone.SetIsValue(isValue);
        }

        HtmlFormControls.CloneState(el, clone);
        return clone;
    }

    private static Element CloneElement(Document doc, Element el)
    {
        var clone = el.Prefix is not null || el.Namespace != Element.HtmlNamespace
            ? doc.CreateElementNS(el.Namespace, el.Prefix is null ? el.LocalName : el.Prefix + ":" + el.LocalName)
            : doc.CreateElement(el.LocalName);
        foreach (var attr in el.Attributes)
        {
            clone.Attributes.SetNamedItemNS(attr.Clone());
        }

        if (el.IsValue is { } isValue)
        {
            clone.SetIsValue(isValue);
        }

        ScriptTextSlot.Copy(el, clone);
        HtmlImageElements.Cloned(clone);

        if (clone.CustomElementState == CustomElementState.Undefined)
        {
            doc.CustomElementHost?.Cloned(clone);
        }

        return clone;
    }
}
