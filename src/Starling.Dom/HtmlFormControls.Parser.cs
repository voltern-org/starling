// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public static partial class HtmlFormControls
{
    // HTML §13.2.6.1. Ordinary associations follow ancestry without stored state.
    internal static void AssignParserFormOwner(Element control, Element form, Node intendedParent)
    {
        if (control.ParentNode is not null || !ReferenceEquals(TreeRoot(form), TreeRoot(intendedParent)))
        {
            return;
        }

        for (Node? node = intendedParent; node is not null; node = node.ParentNode)
        {
            if (ReferenceEquals(node, form))
            {
                return;
            }
            if (node is Element { LocalName: "form", Namespace: Element.HtmlNamespace })
            {
                break;
            }
        }

        control.FormState.ParserFormOwner = form;
        (form.FormState.ParserControls ??= []).Add(control);
        if (control.OwnerDocument is { } document)
        {
            document.MayHaveParserFormOwners = true;
        }
    }

    private static void ClearParserFormOwner(Element control)
    {
        if (control.FormStateIfAny?.ParserFormOwner is { } owner)
        {
            owner.FormState.ParserControls!.Remove(control);
            control.FormState.ParserFormOwner = null;
        }
    }

    // HTML §4.10.18.3. Removing an ancestor of both endpoints preserves
    // their association. Removing either endpoint alone breaks it.
    private static void ResetSeparatedParserOwners(Element subtree, bool moving)
    {
        ResetIfSeparated(subtree, subtree, moving);
        foreach (var element in subtree.DescendantElements())
        {
            ResetIfSeparated(subtree, element, moving);
        }
    }

    private static void ResetIfSeparated(Element subtree, Element element, bool moving)
    {
        var state = element.FormStateIfAny;
        if (state?.ParserFormOwner is { } form && !subtree.Contains(form))
        {
            ClearParserFormOwner(element);
        }

        // An atomic move of the form alone leaves it in the same tree.
        if (!moving && state?.ParserControls is { Count: > 0 } controls)
        {
            foreach (var control in controls)
            {
                if (!subtree.Contains(control))
                {
                    ClearParserFormOwner(control);
                }
            }
        }
    }
}
