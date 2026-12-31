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
    public static Node Shallow(Node source) => Clone(source, source.OwnerDocument, deep: false, excludeDescendant: null);

    public static Node Deep(Node source) => Clone(source, source.OwnerDocument, deep: true, excludeDescendant: null);

    internal static Node Clone(Node source, Document? doc, bool deep, Predicate<Node>? excludeDescendant,
        CustomElementRegistryMode? fallbackRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var reactions = new CustomElementReactionScope(doc ?? source);
        Node clone = source switch
        {
            Document document => CloneDocument(document),
            AttrNode attribute => attribute.Clone(),
            Element el => CloneElementWithState(doc, el, fallbackRegistry),
            CData cd => doc?.CreateCDataSection(cd.Data) ?? new CData(cd.Data),
            Text t => doc?.CreateTextNode(t.Data) ?? new Text(t.Data),
            Comment c => doc?.CreateComment(c.Data) ?? new Comment(c.Data),
            ProcessingInstruction pi => pi.CopyFor(doc),
            ShadowRoot => throw DomException.Create("NotSupportedError", "A shadow root cannot be cloned."),
            DocumentFragment when doc is not null => doc.CreateDocumentFragment(),
            DocumentFragment => new DocumentFragment(),
            DocumentType dt => doc?.CreateDocumentType(dt.Name, dt.PublicId, dt.SystemId)
                ?? new DocumentType(dt.Name, dt.PublicId, dt.SystemId),
            _ => throw DomException.Create("NotSupportedError", "Unsupported node type for cloning."),
        };

        if (clone is AttrNode)
        {
            clone.OwnerDocument = doc;
        }

        if (deep)
        {
            var fallback = source is Element element && element.RegistryMode == CustomElementRegistryMode.KeepNull
                ? null : fallbackRegistry;
            CopyChildren(source, clone, excludeDescendant, fallback);
            if (source is HtmlTemplateElement template && clone is HtmlTemplateElement copy)
            {
                CopyChildren(template.Content, copy.Content, excludeDescendant, fallback);
            }
        }

        if (source is Element { ShadowRoot: { Clonable: true } root } && clone is Element host)
        {
            var shadow = host.AttachShadow(new ShadowRootInit
            {
                Mode = root.Mode,
                RegistryMode = root.RegistryMode.ForClone(root.OwnerDocument),
                DelegatesFocus = root.DelegatesFocus,
                SlotAssignment = root.SlotAssignment,
                Clonable = true,
                Serializable = root.Serializable,
            });
            shadow.IsDeclarative = root.IsDeclarative;
            if (root.IsDeclarative)
            {
                shadow.AvailableToElementInternals = true;
            }
            CopyChildren(root, shadow, excludeDescendant);
        }

        return clone;
    }

    private static Document CloneDocument(Document source)
    {
        var copy = new Document
        {
            IsHtml = source.IsHtml,
            SerializeInputColor = source.OutsideTemplates().SerializeInputColor,
            ContentType = source.ContentType,
            CharacterSet = source.CharacterSet,
            Mode = source.Mode,
            CustomElementHost = source.CustomElementHost is { IsScoped: true } scoped ? scoped : null,
        };
        copy.SetUrl(source.Url, null);
        return copy;
    }

    internal static void CopyChildren(Node source, Node clone, Predicate<Node>? excludeDescendant,
        CustomElementRegistryMode? fallbackRegistry = null)
    {
        for (var c = source.FirstChild; c is not null; c = c.NextSibling)
        {
            if (excludeDescendant?.Invoke(c) != true)
            {
                clone.AppendChild(Clone(c, clone.OwnerDocument ?? clone as Document, deep: true, excludeDescendant, fallbackRegistry));
            }
        }
    }

    private static Element CloneElementWithState(Document? doc, Element el, CustomElementRegistryMode? fallbackRegistry)
    {
        var clone = doc is not null ? CloneElement(doc, el, fallbackRegistry)
            : el.Namespace == Element.HtmlNamespace ? new Element(el.TagName, el.Namespace)
            : Element.CreateNamespaced(el.Namespace, el.TagName);
        if (doc is null && el.IsValue is { } isValue)
        {
            clone.SetIsValue(isValue);
        }

        HtmlFormControls.CloneState(el, clone);

        // HTML script cloning steps: the copy takes "already started".
        clone.ScriptAlreadyStarted = el.ScriptAlreadyStarted;
        return clone;
    }

    private static Element CloneElement(Document doc, Element el, CustomElementRegistryMode? fallbackRegistry)
    {
        var clone = el.Prefix is null && el.Namespace != Svg.SvgElement.SvgNamespace
            ? doc.CreateUnprefixedElement(el.Namespace, el.LocalName)
            : doc.CreateElementNS(el.Namespace, el.TagName);
        clone.RegistryMode = el.RegistryMode.ForClone(el.OwnerDocument, fallbackRegistry);
        if (doc.CustomElementHost is null)
        {
            doc.ScopedReactionHost ??= clone.RegistryMode.Scoped;
        }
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
            doc.CustomElementReactionHost?.Created(clone);
        }

        return clone;
    }
}
