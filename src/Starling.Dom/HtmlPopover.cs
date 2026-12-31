// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>The popover attribute's states.</summary>
public enum PopoverState
{
    None = 0,
    Auto,
    Manual,
    Hint,
}

/// <summary>HTML §6.12 the popover attribute: showing and hiding popovers,
/// the document's auto and hint popover stacks, toggle events, popover target
/// buttons and light dismiss. An open popover is in the document's top
/// layer.</summary>
public static class HtmlPopover
{
    private static readonly ConditionalWeakTable<Element, PopoverData> Popovers = [];
    private static readonly ConditionalWeakTable<Document, DocumentPopovers> Documents = [];

    /// <summary>The implicit CSS anchor supplied when the popover was shown.</summary>
    public static Element? ImplicitAnchor(Element element)
        => Popovers.TryGetValue(element, out var data) ? data.Source : null;

    /// <summary>Sets how <paramref name="document"/> queues an element task.
    /// Toggle events wait for one, and are not fired without it.</summary>
    public static void SetTaskQueue(Document document, Action<Action> queueTask)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(queueTask);
        Documents.GetOrCreateValue(document).QueueTask = queueTask;
    }

    /// <summary>Queues <paramref name="task"/> as an element task of <paramref name="document"/>. False when the
    /// document has no task queue, and the task never runs.</summary>
    internal static bool TryQueueElementTask(Document document, Action task)
    {
        if (Documents.TryGetValue(document, out var popovers) && popovers.QueueTask is { } queue)
        {
            queue(task);
            return true;
        }

        return false;
    }

    /// <summary>The state of the element's popover attribute.</summary>
    public static PopoverState State(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.Namespace == Element.HtmlNamespace ? StateOf(element.GetAttribute("popover")) : PopoverState.None;
    }

    /// <summary>True when the element's popover visibility state is showing;
    /// the <c>:popover-open</c> pseudo-class.</summary>
    public static bool IsOpen(Element element) =>
        Popovers.TryGetValue(element, out var data) && data.OpenedAs != PopoverState.None;

    /// <summary>The <c>popover</c> IDL attribute: null without the attribute,
    /// otherwise the keyword of its state.</summary>
    public static string? Keyword(Element element) => State(element) switch
    {
        PopoverState.Auto => "auto",
        PopoverState.Manual => "manual",
        PopoverState.Hint => "hint",
        _ => null,
    };

    /// <summary><c>showPopover()</c>.</summary>
    public static void ShowPopover(Element element, Element? source)
    {
        ArgumentNullException.ThrowIfNull(element);
        using var reactions = new CustomElementReactionScope(element);
        Show(element, throwExceptions: true, source);
    }

    /// <summary><c>hidePopover()</c>.</summary>
    public static void HidePopover(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        using var reactions = new CustomElementReactionScope(element);
        Hide(element, dispatch: EventDispatch.Direct, throwExceptions: true, ignoreDomState: false, focusPrevious: true);
    }

    /// <summary><c>togglePopover(options)</c>. Returns whether the popover is
    /// showing afterwards.</summary>
    public static bool TogglePopover(Element element, bool? force, Element? source)
    {
        ArgumentNullException.ThrowIfNull(element);
        using var reactions = new CustomElementReactionScope(element);
        if (IsOpen(element) && force != true)
        {
            Hide(element, dispatch: EventDispatch.Direct, throwExceptions: true, ignoreDomState: false, focusPrevious: true);
        }
        else if (!IsOpen(element) && force != false)
        {
            Show(element, throwExceptions: true, source);
        }
        else
        {
            CheckValidity(element, expectedToBeShowing: IsOpen(element), throwExceptions: true);
        }

        return IsOpen(element);
    }

    /// <summary>A close request, such as the Escape key: hides the topmost
    /// auto or hint popover. Returns true when one was open.
    /// <paramref name="dispatch"/> fires its events and the focus moves.</summary>
    public static bool CloseRequest(Document document, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!Documents.TryGetValue(document, out var popovers) || popovers.Topmost() is not { } topmost)
        {
            return false;
        }

        using var reactions = new CustomElementReactionScope(document);
        Hide(topmost, dispatch, throwExceptions: false, ignoreDomState: false, focusPrevious: true);
        return true;
    }

    /// <summary>HTML §6.12.4 light dismiss for a pointer press or release at
    /// <paramref name="target"/>. Press and release in the same popover keep
    /// it, and the popovers below it, open. <paramref name="dispatch"/> fires the events of the popovers it
    /// hides.</summary>
    public static void LightDismiss(Document document, Node? target, bool pointerDown, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!Documents.TryGetValue(document, out var popovers) || popovers.Topmost() is null)
        {
            return;
        }

        var clicked = TopmostClickedPopover(popovers, target);
        if (pointerDown)
        {
            popovers.PointerDownPopover = clicked;
            return;
        }

        var same = ReferenceEquals(popovers.PointerDownPopover, clicked);
        popovers.PointerDownPopover = null;
        if (same)
        {
            using var reactions = new CustomElementReactionScope(document);
            HideAllUntil(clicked is null ? document : clicked, dispatch, focusPrevious: false);
        }
    }

    /// <summary>The popover commands of a command button.</summary>
    internal static void RunCommand(Element popover, string command, Element invoker)
    {
        var open = IsOpen(popover);
        if (open && command is "hide-popover" or "toggle-popover")
        {
            Hide(popover, dispatch: EventDispatch.Direct, throwExceptions: false, ignoreDomState: false, focusPrevious: true);
        }
        else if (!open && command is "show-popover" or "toggle-popover"
            && CheckValidity(popover, expectedToBeShowing: false, throwExceptions: false))
        {
            Show(popover, throwExceptions: false, invoker);
        }
    }

    /// <summary>Hides the auto popovers that are not ancestors of
    /// <paramref name="element"/>, as showing a dialog does.</summary>
    internal static void HidePopoversOutside(Element element)
    {
        var document = element.OwnerDocument!;
        var popovers = Documents.GetOrCreateValue(document);
        HideAllUntil(TopmostPopoverAncestor(element, popovers, invoker: null) is { } ancestor ? ancestor : document, dispatch: EventDispatch.Direct, focusPrevious: false);
    }

    /// <summary>Queues an element task on the document's task queue. Returns false, and drops the task, when the
    /// document has no task queue.</summary>
    internal static bool QueueTask(Document document, Action task)
    {
        if (Documents.TryGetValue(document, out var popovers) && popovers.QueueTask is { } queue)
        {
            queue(task);
            return true;
        }

        return false;
    }

    /// <summary>The popover attribute changed: a showing popover whose state
    /// changes is hidden without events.</summary>
    internal static void AttributeChanged(Element element, string? oldValue, string? newValue)
    {
        if (IsOpen(element) && StateOf(oldValue) != StateOf(newValue))
        {
            Hide(element, dispatch: null, throwExceptions: false, ignoreDomState: true, focusPrevious: false);
        }
    }

    /// <summary>HTML element removing steps: a showing popover in the removed
    /// subtree is hidden without events.</summary>
    internal static void Removed(Node removed, Document document)
    {
        if (!Documents.TryGetValue(document, out var popovers) || popovers.Showing.Count == 0)
        {
            return;
        }

        foreach (var popover in popovers.Showing.ToArray())
        {
            if (IsShadowIncludingInclusiveAncestor(removed, popover))
            {
                Hide(popover, dispatch: null, throwExceptions: false, ignoreDomState: true, focusPrevious: false);
            }
        }
    }

    /// <summary>HTML §6.12.3 popover target attribute activation behavior of a
    /// button or input.</summary>
    internal static void TargetActivation(Element invoker, EventTarget? eventTarget)
    {
        if (TargetElement(invoker) is not { } popover)
        {
            return;
        }

        if (eventTarget is Node target && IsShadowIncludingInclusiveAncestor(popover, target)
            && IsShadowIncludingInclusiveAncestor(invoker, popover))
        {
            return;
        }

        var action = invoker.GetAttribute("popovertargetaction")?.ToLowerInvariant();
        var open = IsOpen(popover);
        if ((action == "show" && open) || (action == "hide" && !open))
        {
            return;
        }

        if (open)
        {
            Hide(popover, dispatch: EventDispatch.Direct, throwExceptions: false, ignoreDomState: false, focusPrevious: true);
        }
        else if (CheckValidity(popover, expectedToBeShowing: false, throwExceptions: false))
        {
            Show(popover, throwExceptions: false, invoker);
        }
    }

    // HTML "get the popover target element".
    private static Element? TargetElement(Element invoker)
    {
        var isButton = invoker.LocalName == "button"
            || (invoker.LocalName == "input" && HtmlFormControls.InputType(invoker) is "button" or "submit" or "image" or "reset");
        if (invoker.Namespace != Element.HtmlNamespace || !isButton || HtmlFormControls.IsActuallyDisabled(invoker)
            || (HtmlFormControls.FormOwner(invoker) is not null && HtmlFormControls.IsSubmitButton(invoker)))
        {
            return null;
        }

        return ReflectedAttributes.GetElement(invoker, "popovertarget") is { } popover && State(popover) != PopoverState.None
            ? popover
            : null;
    }

    // HTML "get the target popover": the popover a command button's popover command acts on, else the
    // popover target element.
    private static Element? TargetPopover(Element invoker)
    {
        if (invoker.LocalName == "button" && invoker.Namespace == Element.HtmlNamespace
            && ReflectedAttributes.GetElement(invoker, "commandfor") is { } target)
        {
            return HtmlCommands.Command(invoker) is "toggle-popover" or "show-popover" or "hide-popover"
                && HtmlFormControls.InputType(invoker) != "reset"
                && !HtmlFormControls.IsActuallyDisabled(invoker)
                && !(HtmlFormControls.FormOwner(invoker) is not null && HtmlFormControls.IsSubmitButton(invoker))
                && State(target) != PopoverState.None
                ? target
                : null;
        }

        return TargetElement(invoker);
    }

    // HTML "check popover validity". ignoreDomState lets a popover whose
    // attribute was removed, or that left the document, still be hidden.
    private static bool CheckValidity(Element element, bool expectedToBeShowing, bool throwExceptions,
        Document? expectedDocument = null, bool ignoreDomState = false)
    {
        if (!ignoreDomState && State(element) == PopoverState.None)
        {
            return throwExceptions
                ? throw DomException.Create("NotSupportedError", "The element is not a popover.")
                : false;
        }

        if (!ignoreDomState
            && (!element.IsConnectedToDocument || HtmlDialog.IsModal(element) || HtmlFullscreen.IsFlagged(element)
                || (expectedDocument is not null && !ReferenceEquals(element.OwnerDocument, expectedDocument))))
        {
            return throwExceptions
                ? throw DomException.Create("InvalidStateError", "A popover must be connected, non-modal and outside fullscreen mode.")
                : false;
        }

        return IsOpen(element) == expectedToBeShowing;
    }

    // HTML "show popover".
    private static void Show(Element element, bool throwExceptions, Element? invoker)
    {
        if (!CheckValidity(element, expectedToBeShowing: false, throwExceptions))
        {
            return;
        }

        var document = element.OwnerDocument!;
        var data = Popovers.GetOrCreateValue(element);
        var nested = data.ShowingOrHiding;
        data.ShowingOrHiding = true;
        try
        {
            if (!nested && !FireBeforeToggle(element, "closed", "open", invoker, cancelable: true, EventDispatch.Direct))
            {
                return;
            }

            if (!CheckValidity(element, expectedToBeShowing: false, throwExceptions, document))
            {
                return;
            }

            var popovers = Documents.GetOrCreateValue(document);
            var originalState = State(element);
            var effectiveState = originalState;
            var originallyFocused = document.FocusedElement;
            var restoreFocus = false;
            Element? ancestor = null;
            if (originalState is PopoverState.Auto or PopoverState.Hint)
            {
                ancestor = TopmostPopoverAncestor(element, popovers, invoker);
                if (ancestor is not null && OpenedAs(ancestor) == PopoverState.Hint)
                {
                    effectiveState = PopoverState.Hint;
                }

                HideStackUntil(popovers.HintStack, ancestor, dispatch: EventDispatch.Direct, focusPrevious: false);
                if (effectiveState == PopoverState.Auto)
                {
                    HideStackUntil(popovers.AutoStack, ancestor, dispatch: EventDispatch.Direct, focusPrevious: false);
                }

                if (State(element) != originalState)
                {
                    if (throwExceptions)
                    {
                        throw DomException.Create("InvalidStateError", "The popover attribute changed while other popovers were hidden.");
                    }

                    return;
                }

                if (!CheckValidity(element, expectedToBeShowing: false, throwExceptions, document))
                {
                    return;
                }

                restoreFocus = popovers.Topmost() is null;
                (effectiveState == PopoverState.Auto ? popovers.AutoStack : popovers.HintStack).Add(element);
                data.Watcher = new HtmlCloseWatcher(document)
                {
                    CancelAction = static (_, _) => true,
                    CloseAction = dispatch => Hide(element, dispatch, throwExceptions: false, ignoreDomState: false, focusPrevious: true),
                };
            }

            data.Source = invoker;
            SetOpenedAs(element, data, popovers, effectiveState);
            if (effectiveState == PopoverState.Hint && ancestor is not null && OpenedAs(ancestor) == PopoverState.Auto)
            {
                popovers.HintStackParent = ancestor;
            }

            data.PreviouslyFocused = null;
            FocusingSteps(element);
            if (restoreFocus && State(element) != PopoverState.None)
            {
                data.PreviouslyFocused = originallyFocused;
            }

            QueueToggleEvent(popovers, element, data, "closed", "open", invoker);
        }
        finally
        {
            if (!nested)
            {
                data.ShowingOrHiding = false;
            }
        }
    }

    // HTML "hide popover algorithm".
    // A null dispatch hides without events.
    private static void Hide(Element element, Action<EventTarget, Event>? dispatch, bool throwExceptions, bool ignoreDomState, bool focusPrevious)
    {
        if (!CheckValidity(element, expectedToBeShowing: true, throwExceptions, ignoreDomState: ignoreDomState))
        {
            return;
        }

        var document = element.OwnerDocument!;
        var popovers = Documents.GetOrCreateValue(document);
        var data = Popovers.GetOrCreateValue(element);
        var nested = data.ShowingOrHiding;
        data.ShowingOrHiding = true;
        var focusDispatch = dispatch ?? EventDispatch.Direct;
        if (nested)
        {
            dispatch = null;
        }

        try
        {
            if (data.OpenedAs is PopoverState.Auto or PopoverState.Hint)
            {
                var inAuto = popovers.AutoStack.Contains(element);
                if (popovers.HintStack.Contains(element))
                {
                    HideStackUntil(popovers.HintStack, element, dispatch, focusPrevious);
                }

                if (ReferenceEquals(element, popovers.HintStackParent))
                {
                    HideStackUntil(popovers.HintStack, endpoint: null, dispatch, focusPrevious);
                }

                if (inAuto)
                {
                    HideStackUntil(popovers.AutoStack, element, dispatch, focusPrevious);
                }

                if (!CheckValidity(element, expectedToBeShowing: true, throwExceptions, ignoreDomState: ignoreDomState))
                {
                    return;
                }
            }

            if (dispatch is not null)
            {
                FireBeforeToggle(element, "open", "closed", source: null, cancelable: false, dispatch);
                if (!CheckValidity(element, expectedToBeShowing: true, throwExceptions, ignoreDomState: ignoreDomState))
                {
                    return;
                }

                QueueToggleEvent(popovers, element, data, "open", "closed", source: null);
            }

            popovers.AutoStack.Remove(element);
            popovers.HintStack.Remove(element);
            data.Watcher?.Destroy();
            data.Watcher = null;
            SetOpenedAs(element, data, popovers, PopoverState.None);
            if (ReferenceEquals(element, popovers.HintStackParent) || popovers.HintStack.Count == 0)
            {
                popovers.HintStackParent = null;
            }

            if (data.PreviouslyFocused is { } previous)
            {
                data.PreviouslyFocused = null;
                if (focusPrevious && HtmlFocus.HoldsFocus(element))
                {
                    HtmlFocus.Focus(previous, dispatch: focusDispatch);
                }
            }
        }
        finally
        {
            if (!nested)
            {
                data.ShowingOrHiding = false;
            }
        }
    }

    // HTML popover focusing steps: only an autofocus element takes focus.
    private static void FocusingSteps(Element element)
    {
        if (element.LocalName == "dialog")
        {
            HtmlDialog.FocusingSteps(element);
            return;
        }

        var control = element.HasAttribute("autofocus") ? element : HtmlFocus.AutofocusDelegate(element);
        if (control is not null)
        {
            HtmlFocus.Focus(control);
        }
    }

    // HTML "hide popovers until": the hint stack above the endpoint, then the
    // auto stack above it, or above the hint stack parent for a hint endpoint.
    private static void HideAllUntil(Node endpoint, Action<EventTarget, Event>? dispatch, bool focusPrevious)
    {
        if (endpoint is Element element && !IsOpen(element))
        {
            return;
        }

        var document = endpoint as Document ?? endpoint.OwnerDocument!;
        var popovers = Documents.GetOrCreateValue(document);
        var target = endpoint as Element;
        var endpointIsHint = target is not null && popovers.HintStack.Contains(target);
        HideStackUntil(popovers.HintStack, target, dispatch, focusPrevious);
        HideStackUntil(popovers.AutoStack, endpointIsHint ? popovers.HintStackParent : target, dispatch, focusPrevious);
    }

    // HTML "hide popover stack until": hides the popovers above the endpoint,
    // or all of them, then without events any that opened meanwhile. Two
    // bounded passes, so script cannot keep it going.
    private static void HideStackUntil(List<Element> stack, Element? endpoint, Action<EventTarget, Event>? dispatch, bool focusPrevious)
    {
        var index = endpoint is null ? -1 : stack.IndexOf(endpoint);
        var lastHideIndex = index < 0 ? 0 : index + 1;
        var toRemain = stack.Take(lastHideIndex).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var popover in Enumerable.Reverse(stack.Skip(lastHideIndex).ToArray()))
        {
            Hide(popover, dispatch, throwExceptions: false, ignoreDomState: false, focusPrevious);
        }

        foreach (var popover in Enumerable.Reverse(stack.ToArray()))
        {
            if (toRemain.Contains(popover))
            {
                continue;
            }

            Hide(popover, dispatch: null, throwExceptions: false, ignoreDomState: false, focusPrevious);
            if (stack.Contains(popover))
            {
                // A popover that could not be hidden normally still leaves the stack.
                Hide(popover, dispatch: null, throwExceptions: false, ignoreDomState: true, focusPrevious: false);
            }
        }
    }

    // HTML "topmost popover ancestor": the highest open auto or hint popover
    // holding the new popover or its source.
    private static Element? TopmostPopoverAncestor(Element popover, DocumentPopovers popovers, Element? invoker)
    {
        var combined = popovers.AutoStack.Concat(popovers.HintStack).ToArray();
        var popoverIndex = Array.FindLastIndex(combined, open => !ReferenceEquals(open, popover) && IsFlatInclusiveAncestor(open, popover));
        var sourceIndex = invoker is null ? -1 : Array.FindLastIndex(combined, open => IsFlatInclusiveAncestor(open, invoker));
        var ancestorIndex = Math.Max(popoverIndex, sourceIndex);
        return ancestorIndex < 0 ? null : combined[ancestorIndex];
    }

    // HTML "topmost clicked popover": the higher of the nearest open auto or
    // hint popover around the target and the open popover of the nearest
    // popover target button around it.
    private static Element? TopmostClickedPopover(DocumentPopovers popovers, Node? target)
    {
        var clicked = NearestOpenAutoOrHintPopover(target);
        Element? invoked = null;
        for (var node = target; node is not null; node = FlatParent(node))
        {
            if (node is Element element && TargetPopover(element) is { } popover
                && State(popover) is PopoverState.Auto or PopoverState.Hint && IsOpen(popover))
            {
                invoked = popover;
                break;
            }
        }

        return popovers.Position(clicked) > popovers.Position(invoked) ? clicked : invoked;
    }

    private static Element? NearestOpenAutoOrHintPopover(Node? node)
    {
        for (; node is not null; node = FlatParent(node))
        {
            if (node is Element element && OpenedAs(element) is PopoverState.Auto or PopoverState.Hint)
            {
                return element;
            }
        }

        return null;
    }

    private static PopoverState OpenedAs(Element element)
        => Popovers.TryGetValue(element, out var data) ? data.OpenedAs : PopoverState.None;

    private static bool IsFlatInclusiveAncestor(Node ancestor, Node node)
    {
        for (Node? current = node; current is not null; current = FlatParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static Node? FlatParent(Node node) => node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode;

    private static bool IsShadowIncludingInclusiveAncestor(Node ancestor, Node node)
    {
        for (Node? current = node; current is not null; current = current.ParentNode ?? (current as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FireBeforeToggle(Element element, string oldState, string newState, Element? source, bool cancelable,
        Action<EventTarget, Event> dispatch)
    {
        var @event = new ToggleEvent("beforetoggle", new EventInit(Cancelable: cancelable))
        {
            OldState = oldState,
            NewState = newState,
            Source = source,
            IsTrusted = true,
        };
        dispatch(element, @event);
        return !@event.DefaultPrevented;
    }

    // HTML "queue a popover toggle event task": a pending toggle event keeps
    // its old state and is replaced, so quick changes coalesce into one event.
    private static void QueueToggleEvent(DocumentPopovers popovers, Element element, PopoverData data,
        string oldState, string newState, Element? source)
    {
        if (data.PendingToggle is { } pending)
        {
            oldState = pending.OldState;
            pending.Cancelled = true;
        }

        var task = new PendingToggle(oldState);
        data.PendingToggle = task;
        popovers.QueueTask?.Invoke(() =>
        {
            if (task.Cancelled)
            {
                return;
            }

            data.PendingToggle = null;
            element.DispatchEvent(new ToggleEvent("toggle")
            {
                OldState = task.OldState,
                NewState = newState,
                Source = source,
                IsTrusted = true,
            });
        });
    }

    private static void SetOpenedAs(Element element, PopoverData data, DocumentPopovers popovers, PopoverState state)
    {
        if (data.OpenedAs == state)
        {
            return;
        }

        data.OpenedAs = state;
        if (state == PopoverState.None)
        {
            data.Source = null;
            popovers.Showing.Remove(element);
            element.OwnerDocument?.RemoveFromTopLayer(element);
        }
        else
        {
            popovers.Showing.Add(element);
            element.OwnerDocument?.AddToTopLayer(element);
        }

        element.NoteStatePseudoClassChange(ElementStatePseudoClass.PopoverOpen);
    }

    private static PopoverState StateOf(string? value) =>
        value is null ? PopoverState.None
        : value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase) ? PopoverState.Auto
        : value.Equals("hint", StringComparison.OrdinalIgnoreCase) ? PopoverState.Hint
        : PopoverState.Manual;

    private sealed class PopoverData
    {
        /// <summary>None while hidden; the attribute state it was shown in
        /// while showing.</summary>
        public PopoverState OpenedAs { get; set; }
        public Element? Source { get; set; }
        public HtmlCloseWatcher? Watcher { get; set; }

        public bool ShowingOrHiding { get; set; }

        public PendingToggle? PendingToggle { get; set; }

        /// <summary>The element focused before the bottom auto popover
        /// opened, focused again when it hides.</summary>
        public Element? PreviouslyFocused { get; set; }
    }

    private sealed class PendingToggle(string oldState)
    {
        public string OldState { get; } = oldState;

        public bool Cancelled { get; set; }
    }

    private sealed class DocumentPopovers
    {
        public List<Element> AutoStack { get; } = [];

        public List<Element> HintStack { get; } = [];

        /// <summary>The auto popover that the hint stack opened from; hiding
        /// it hides every hint popover.</summary>
        public Element? HintStackParent { get; set; }

        public HashSet<Element> Showing { get; } = new(ReferenceEqualityComparer.Instance);

        public Element? PointerDownPopover { get; set; }

        public Action<Action>? QueueTask { get; set; }

        /// <summary>HTML "topmost auto or hint popover".</summary>
        public Element? Topmost() => HintStack.Count > 0 ? HintStack[^1] : AutoStack.Count > 0 ? AutoStack[^1] : null;

        /// <summary>HTML "get the popover stack position": hint popovers sit
        /// above auto popovers; -1 for null.</summary>
        public int Position(Element? popover)
        {
            if (popover is null)
            {
                return -1;
            }

            var hint = HintStack.IndexOf(popover);
            return hint >= 0 ? hint + AutoStack.Count + 1 : AutoStack.IndexOf(popover) + 1;
        }
    }
}
