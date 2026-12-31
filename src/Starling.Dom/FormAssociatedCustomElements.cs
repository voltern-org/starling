// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>The form owner and disabled state changes that queue the
/// callbacks of form-associated custom elements (HTML §4.13.7).</summary>
public static partial class HtmlFormControls
{
    /// <summary>Queues formAssociatedCallback when the element's form owner
    /// changed, then formDisabledCallback when its disabled state changed,
    /// since the last report.</summary>
    internal static void UpdateFormAssociatedState(Element element)
    {
        if (element.FormAssociated is not { } face || element.CustomElementState != CustomElementState.Custom
            || element.OwnerDocument is not { CustomElementReactionHost: { } host } document)
        {
            return;
        }

        if (!document.MayHaveCustomFormReferences && element.HasAttributeNS(null, "form"))
        {
            document.MayHaveCustomFormReferences = true;
        }

        var owner = FormOwner(element);
        if (!ReferenceEquals(owner, face.NotifiedFormOwner))
        {
            face.NotifiedFormOwner = owner;
            host.FormAssociated(element, owner);
        }

        var disabled = IsActuallyDisabled(element);
        if (disabled != face.NotifiedDisabled)
        {
            face.NotifiedDisabled = disabled;
            host.FormDisabled(element, disabled);
        }
    }

    // HTML §4.10.18.3. Any element with the referenced ID can change the
    // first match, including a non-form that hides a form later in the tree.
    internal static void CustomFormIdChanged(Node context, string? oldId, string? id, HashSet<string>? more = null)
    {
        foreach (var element in TreeRoot(context).DescendantElements())
        {
            if (element.FormAssociated is not null && element.GetAttributeNS(null, "form") is { Length: > 0 } target
                && (target == oldId || target == id || more?.Contains(target) == true))
            {
                UpdateFormAssociatedState(element);
            }
        }
    }

    internal static void CustomFormTreeChanged(Node parent, Node changed, bool detached)
    {
        if (changed is not Element root || (parent.OwnerDocument ?? parent as Document) is not { MayHaveCustomFormControls: true } doc)
        {
            return;
        }

        if (root is { Namespace: Element.HtmlNamespace, LocalName: "legend" }
            && parent is Element { Namespace: Element.HtmlNamespace, LocalName: "fieldset" } fieldset
            && fieldset.HasAttribute("disabled"))
        {
            // The first legend's descendants are exempt from disabledness.
            FormAssociatedAttributeChanged(fieldset, "disabled");
        }

        bool scanIds = doc.MayHaveCustomFormReferences && parent.IsConnected;
        if (!detached && !scanIds)
        {
            return;
        }

        string? first = null;
        HashSet<string>? more = null;
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is not Element element)
            {
                continue;
            }

            // A detached fieldset or form can affect a descendant without
            // triggering connection or disconnection callbacks.
            if (detached && element.FormAssociated is not null)
            {
                UpdateFormAssociatedState(element);
            }
            if (scanIds && element.Id is { Length: > 0 } id)
            {
                if (first is null)
                {
                    first = id;
                }
                else if (first != id)
                {
                    (more ??= new(StringComparer.Ordinal)).Add(id);
                }
            }
        }

        if (first is not null)
        {
            CustomFormIdChanged(parent, first, null, more);
        }
    }

    /// <summary>The attribute change steps that can change the form owner or
    /// disabled state of form-associated custom elements: their own
    /// <c>form</c> and <c>disabled</c> attributes and a fieldset's
    /// <c>disabled</c> attribute.</summary>
    internal static void FormAssociatedAttributeChanged(Element element, string localName)
    {
        if (element.IsFormAssociatedCustomElement && localName is "form" or "disabled")
        {
            UpdateFormAssociatedState(element);
            return;
        }

        if (localName == "disabled" && element is { LocalName: "fieldset", Namespace: Element.HtmlNamespace })
        {
            foreach (var descendant in element.DescendantElements())
            {
                if (descendant.IsFormAssociatedCustomElement)
                {
                    UpdateFormAssociatedState(descendant);
                }
            }
        }
    }
}
