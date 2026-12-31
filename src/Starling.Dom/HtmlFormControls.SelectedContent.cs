// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

internal sealed class SelectedContentState
{
    public int Targets;
    public bool Pending;
    public bool Parsing;
}

public static partial class HtmlFormControls
{
    private enum SelectOperation { Queue, PerformPending, OptionConnected, Selection, ReplaceOptions }
    private enum SelectAction { Skip, Schedule, ReplaceSingle, CloneOptions, SyncSelection, Cancel }

    internal static void SelectParsingStarted(Element select) =>
        (select.FormState.SelectedContent ??= new()).Parsing = true;

    internal static void SelectChildrenParsed(Element select)
    {
        if (select.FormStateIfAny?.SelectedContent is not { } state)
        {
            return;
        }

        state.Parsing = false;
        if (select.HasAttribute("multiple"))
        {
            UpdateSelectedContent(select, SelectOperation.ReplaceOptions);
        }
    }

    // HTML §4.10.10. The option's insertion steps ran before the parser knew its children.
    internal static void OptionChildrenParsed(Element option)
    {
        if (OptionSelected(option) && SelectOf(option) is { } select && !select.HasAttribute("multiple"))
        {
            UpdateSelectedContent(select, SelectOperation.Selection);
        }
    }

    // Only the enabled owner receives updates. Moving a whole select keeps this link intact.
    private static Element? EnabledContentOwner(Element target)
    {
        Element? select = null;
        for (var ancestor = target.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor.Namespace != Element.HtmlNamespace)
            {
                continue;
            }

            if (ancestor.LocalName is "option" or "selectedcontent" || (ancestor.LocalName == "select" && select is not null))
            {
                return null;
            }

            if (ancestor.LocalName == "select")
            {
                select = ancestor;
            }
        }

        return select;
    }

    // Wrapping a detached tree does not affect any selectedcontent below it
    // unless one of the new ancestors can change its owner or disabledness.
    private static bool AffectsContentOwner(Node? parent)
    {
        for (var ancestor = parent as Element; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor is { Namespace: Element.HtmlNamespace, LocalName: "select" or "option" or "selectedcontent" })
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateContentOwners(Element root, bool inserted, bool moving)
    {
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is not Element { Namespace: Element.HtmlNamespace, LocalName: "selectedcontent" } target)
            {
                continue;
            }

            var before = target.FormStateIfAny?.SelectedContentOwner;
            var select = EnabledContentOwner(target);
            if (before != select)
            {
                if (before?.FormStateIfAny?.SelectedContent is { } previous)
                {
                    previous.Targets--;
                }

                target.FormState.SelectedContentOwner = select;
                if (select is not null)
                {
                    (select.FormState.SelectedContent ??= new()).Targets++;
                }
            }

            if (select is not null && (moving ? before != select : inserted && target.IsConnected))
            {
                UpdateSelectedContent(select, SelectOperation.Queue, postConnection: !moving);
            }
        }
    }

    internal static void SelectPostConnection(Node node)
    {
        if (node is not Element { Namespace: Element.HtmlNamespace } element)
        {
            return;
        }

        if (element.LocalName == "selectedcontent" && element.FormStateIfAny?.SelectedContentOwner is { } owner)
        {
            UpdateSelectedContent(owner, SelectOperation.PerformPending);
        }
        else if (element.LocalName == "option" && SelectOf(element) is { } select)
        {
            // A standalone DOM without a window has no later microtask checkpoint.
            var op = select.OwnerDocument?.SelectMicrotaskQueue is null
                ? SelectOperation.PerformPending : SelectOperation.OptionConnected;
            UpdateSelectedContent(select, op);
        }
    }

    // HTML §§4.10.7 and 4.10.17. In a multiple select a selection change must not
    // cancel the queued replacement of a structurally changed list of options.
    private static SelectAction SelectUpdateAction(SelectOperation op, SelectedContentState state, bool multiple)
    {
        var targets = state.Targets != 0;
#if STARLING_BLOOD_ENGINE
        var flags = (targets ? 1 : 0) | (multiple ? 2 : 0) | (state.Parsing ? 4 : 0) | (state.Pending ? 8 : 0);
        if (Codecs.BloodNative.HtmlSelectUpdate((int)op, flags) is { } action)
        {
            return (SelectAction)action;
        }
#endif
        if (op == SelectOperation.Queue)
        {
            return !targets || state.Pending || (multiple && state.Parsing) ? SelectAction.Skip : SelectAction.Schedule;
        }

        if (op is SelectOperation.PerformPending or SelectOperation.OptionConnected)
        {
            if (!state.Pending || (multiple && op == SelectOperation.OptionConnected))
            {
                return SelectAction.Skip;
            }

            if (!targets || (multiple && state.Parsing))
            {
                return SelectAction.Cancel;
            }
        }

        if (op == SelectOperation.Selection && multiple)
        {
            return targets ? SelectAction.SyncSelection : SelectAction.Skip;
        }

        if (multiple && state.Parsing)
        {
            return SelectAction.Skip;
        }

        return !targets ? SelectAction.Cancel : multiple ? SelectAction.CloneOptions : SelectAction.ReplaceSingle;
    }

    private static void UpdateSelectedContent(Element select, SelectOperation op, bool postConnection = false)
    {
        if (select.FormStateIfAny?.SelectedContent is not { } state || (!state.Pending && state.Targets == 0))
        {
            return;
        }

        var action = SelectUpdateAction(op, state, select.HasAttribute("multiple"));
        switch (action)
        {
            case SelectAction.Skip:
                return;
            case SelectAction.Schedule:
                state.Pending = true;
                if (select.OwnerDocument?.SelectMicrotaskQueue is { } queue)
                {
                    ScheduleSelectUpdate(select, queue);
                }
                else if (!postConnection)
                {
                    UpdateSelectedContent(select, SelectOperation.PerformPending);
                }
                return;
            case SelectAction.Cancel:
                state.Pending = false;
                return;
            case SelectAction.ReplaceSingle:
            case SelectAction.CloneOptions:
                state.Pending = false;
                break;
        }

        // The clone's upgrade and the old child's disconnect belong to one
        // reaction queue. Invoke them only after the entire replacement.
        using var reactions = new CustomElementReactionScope(select);
        // Clone reactions can change the tree. Snapshot the destinations in tree order.
        var targets = new List<Element>(state.Targets);
        for (var node = select.FirstChild; node is not null; node = node.NextInSubtree(select))
        {
            if (node is Element { LocalName: "selectedcontent" } target && target.FormStateIfAny?.SelectedContentOwner == select)
            {
                targets.Add(target);
            }
        }

        foreach (var target in targets)
        {
            if (target.FormStateIfAny?.SelectedContentOwner != select)
            {
                continue;
            }

            if (action == SelectAction.SyncSelection)
            {
                SynchronizeOptionClones(target);
            }
            else
            {
                ReplaceSelectedContent(select, target, action == SelectAction.CloneOptions);
            }
        }
    }

    private static void ScheduleSelectUpdate(Element select, Action<Action> queue) =>
        queue(() => UpdateSelectedContent(select, SelectOperation.PerformPending));

    private static void SynchronizeOptionClones(Element target)
    {
        for (var clone = target.FirstElementChild; clone is not null; clone = clone.NextElementSibling)
        {
            if (clone.FormStateIfAny?.SourceOption is not { } source || OptionSelected(clone) == OptionSelected(source))
            {
                continue;
            }

            clone.FormState.SetSelectedness(OptionSelected(source), dirty: false);
            clone.NoteStatePseudoClassChange(ElementStatePseudoClass.Checked);
        }
    }

    private static void ReplaceSelectedContent(Element select, Element target, bool multiple)
    {
        var doc = target.OwnerDocument!;
        DocumentFragment? fragment = multiple ? doc.CreateDocumentFragment() : null;
        foreach (var option in Options(select))
        {
            if (multiple)
            {
                var clone = (Element)NodeClone.Shallow(option);
                clone.FormState.SourceOption = option;
                clone.FormState.SetSelectedness(OptionSelected(option), dirty: false);
                NodeClone.CopyChildren(option, clone, ExcludedFromSelectedContent);
                fragment!.AppendChild(clone);
            }
            else if (OptionSelected(option))
            {
                fragment = doc.CreateDocumentFragment();
                NodeClone.CopyChildren(option, fragment, ExcludedFromSelectedContent);
                break;
            }
        }

        target.ReplaceAll(fragment);
    }

    private static bool ExcludedFromSelectedContent(Node node) => node is
        Element { Namespace: Element.HtmlNamespace, LocalName: "script" or "frame" or "iframe" or "embed" or "object" }
        or Element { Namespace: Svg.SvgElement.SvgNamespace, LocalName: "script" };
}
