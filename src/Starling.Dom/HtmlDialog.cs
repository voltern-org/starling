// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>HTML §4.11.4 the dialog element: show, showModal, close,
/// requestClose, cancel and close events, closedby, and inertness outside a
/// modal dialog. A modal dialog is in the document's top layer.</summary>
public static class HtmlDialog
{
    private static readonly ConditionalWeakTable<Element, DialogData> Dialogs = [];
    private static readonly ConditionalWeakTable<Document, List<Element>> OpenDialogs = [];

    /// <summary>True for a dialog shown with <c>showModal()</c> that is still
    /// open; the <c>:modal</c> pseudo-class.</summary>
    public static bool IsModal(Element element) =>
        Dialogs.TryGetValue(element, out var data) && data.IsModal;

    /// <summary>A modal dialog that has requested top layer removal still
    /// keeps its modal UA styles while its overlay is auto.</summary>
    internal static bool NeedsModalTopLayerStyle(Element element)
        => Dialogs.TryGetValue(element, out var data) && data.ModalTopLayer && !data.IsModal
            && element.OwnerDocument is { } document && document.IsPendingTopLayerRemoval(element);

    /// <summary>The <c>returnValue</c> IDL attribute.</summary>
    public static string ReturnValue(Element dialog) =>
        Dialogs.TryGetValue(dialog, out var data) ? data.ReturnValue : "";

    public static void SetReturnValue(Element dialog, string value)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        Dialogs.GetOrCreateValue(dialog).ReturnValue = value;
    }

    /// <summary>The <c>closedBy</c> IDL attribute: the keyword of the
    /// closedby attribute, or of its automatic state.</summary>
    public static string ClosedBy(Element dialog) =>
        dialog.GetAttribute("closedby")?.ToLowerInvariant() switch
        {
            "any" => "any",
            "closerequest" => "closerequest",
            "none" => "none",
            _ => IsModal(dialog) ? "closerequest" : "none",
        };

    /// <summary><c>show()</c>.</summary>
    public static void Show(Element dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        using var reactions = new CustomElementReactionScope(dialog);
        if (dialog.HasAttribute("open"))
        {
            if (IsModal(dialog))
            {
                throw DomException.Create("InvalidStateError", "The dialog is already open as a modal dialog.");
            }

            return;
        }

        if (!FireBeforeToggle(dialog, "closed", "open", cancelable: true, EventDispatch.Direct) || dialog.HasAttribute("open"))
        {
            return;
        }

        var data = Dialogs.GetOrCreateValue(dialog);
        data.ModalTopLayer = false;
        if (dialog.OwnerDocument is { } document)
        {
            document.RemoveFromTopLayerImmediately(dialog);
        }

        QueueToggleEvent(dialog, data, "closed", "open");
        dialog.SetAttribute("open", "");
        Opened(dialog);
        data.PreviouslyFocused = dialog.OwnerDocument?.FocusedElement;
        HtmlPopover.HidePopoversOutside(dialog);
        FocusingSteps(dialog);
    }

    /// <summary><c>showModal()</c>.</summary>
    public static void ShowModal(Element dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        using var reactions = new CustomElementReactionScope(dialog);
        if (dialog.HasAttribute("open"))
        {
            if (IsModal(dialog))
            {
                return;
            }

            throw DomException.Create("InvalidStateError", "The dialog is already open as a non-modal dialog.");
        }

        if (!dialog.IsConnectedToDocument || !HtmlCloseWatcher.FullyActive(dialog.OwnerDocument!) || HtmlPopover.IsOpen(dialog))
        {
            throw DomException.Create("InvalidStateError", "The dialog requires an active document and a closed popover state.");
        }

        if (!FireBeforeToggle(dialog, "closed", "open", cancelable: true, EventDispatch.Direct)
            || dialog.HasAttribute("open") || !dialog.IsConnectedToDocument || HtmlPopover.IsOpen(dialog))
        {
            return;
        }

        var data = Dialogs.GetOrCreateValue(dialog);
        QueueToggleEvent(dialog, data, "closed", "open");
        dialog.SetAttribute("open", "");
        SetModal(dialog, data, true);
        Opened(dialog);
        data.PreviouslyFocused = dialog.OwnerDocument?.FocusedElement;
        HtmlPopover.HidePopoversOutside(dialog);
        FocusingSteps(dialog);
    }

    /// <summary>HTML dialog focusing steps: the dialog itself when it has
    /// autofocus, else its focus delegate, else the dialog.</summary>
    internal static void FocusingSteps(Element dialog)
    {
        if (IsInert(dialog))
        {
            return;
        }

        var control = dialog.HasAttribute("autofocus") ? dialog : HtmlFocus.FocusDelegate(dialog) ?? dialog;
        HtmlFocus.Focus(control, evenIfNotFocusable: ReferenceEquals(control, dialog));
    }

    /// <summary><c>close(result)</c>: HTML "close the dialog".</summary>
    public static void Close(Element dialog, string? result)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        using var reactions = new CustomElementReactionScope(dialog);
        CloseDialog(dialog, result, EventDispatch.Direct);
    }

    /// <summary><c>requestClose(result)</c>: fires a cancelable
    /// <c>cancel</c> event, then closes the dialog unless it was canceled.</summary>
    public static void RequestClose(Element dialog, string? result)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        using var reactions = new CustomElementReactionScope(dialog);
        if (!dialog.IsConnectedToDocument || !dialog.HasAttribute("open")
            || !Dialogs.TryGetValue(dialog, out var data) || data.Watcher is not { } watcher
            || !HtmlCloseWatcher.FullyActive(dialog.OwnerDocument!))
        {
            return;
        }

        data.RequestingClose = true;
        data.RequestValue = result;
        try
        {
            watcher.Request(requireActivation: false, EventDispatch.Direct);
        }
        finally
        {
            data.RequestingClose = false;
        }
    }

    /// <summary>A close request, such as the Escape key, for the most recently
    /// opened dialog whose closedby state allows it. Returns true when a
    /// dialog received the request. <paramref name="dispatch"/> fires its events and the focus moves.</summary>
    public static bool CloseRequest(Document document, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!OpenDialogs.TryGetValue(document, out var open)
            || open.LastOrDefault(d => ClosedBy(d) != "none") is not { } dialog)
        {
            return false;
        }

        using var reactions = new CustomElementReactionScope(document);
        Dialogs.GetOrCreateValue(dialog).Watcher?.Request(requireActivation: true, dispatch);
        return true;
    }

    /// <summary>HTML light dismiss for dialogs with <c>closedby=any</c>: a
    /// press and release outside the topmost such dialog request its close.</summary>
    public static void LightDismiss(Document document, Node? target, bool pointerDown, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!OpenDialogs.TryGetValue(document, out var open) || open.Count == 0)
        {
            return;
        }

        var clicked = target is null ? null : open.LastOrDefault(d => IsInclusiveAncestor(d, target));
        var state = Dialogs.GetOrCreateValue(open[^1]);
        if (pointerDown)
        {
            state.PointerDownDialog = clicked;
            return;
        }

        var same = ReferenceEquals(state.PointerDownDialog, clicked);
        state.PointerDownDialog = null;
        if (same && open[^1] is var topmost && ClosedBy(topmost) == "any" && !ReferenceEquals(clicked, topmost))
        {
            using var reactions = new CustomElementReactionScope(document);
            state.Watcher?.Request(requireActivation: false, dispatch);
        }
    }

    /// <summary>The most recently opened modal dialog, which blocks the rest
    /// of the document.</summary>
    public static Element? BlockingDialog(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return OpenDialogs.TryGetValue(document, out var open) ? open.LastOrDefault(IsModal) : null;
    }

    /// <summary>True when a modal dialog blocks the document and
    /// <paramref name="node"/> is outside it, so the node is inert.</summary>
    public static bool IsInert(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var document = node as Document ?? node.OwnerDocument;
        if (document is null || BlockingDialog(document) is not { } blocking)
        {
            return false;
        }

        return !IsInclusiveAncestor(blocking, node);
    }

    /// <summary>The dialog submission of a <c>method=dialog</c> form: closes
    /// the nearest dialog ancestor with the submitter's value. Returns false
    /// when the method is not dialog.</summary>
    internal static bool SubmitToDialog(Element form, Element submitter)
    {
        if (!IsDialogSubmission(form, submitter))
        {
            return false;
        }

        if (FormDialog(form) is { } dialog)
        {
            var result = ReferenceEquals(submitter, form) ? null : submitter.GetAttribute("value");
            if (HtmlImageElements.IsImageButton(submitter))
            {
                var (x, y) = submitter.FormStateIfAny?.ImageCoordinates ?? default;
                result = FormattableString.Invariant($"{x},{y}");
            }

            CloseDialog(dialog, result, EventDispatch.Direct);
        }

        return true;
    }

    /// <summary>True when <paramref name="submitter"/> submits
    /// <paramref name="form"/> with the dialog method, from its
    /// <c>formmethod</c> or the form's <c>method</c>.</summary>
    public static bool IsDialogSubmission(Element form, Element submitter)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(submitter);
        var method = !ReferenceEquals(submitter, form) && submitter.GetAttribute("formmethod") is { } formMethod
            ? formMethod
            : form.GetAttribute("method");
        return string.Equals(method, "dialog", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The nearest dialog ancestor of a form, which a dialog-method
    /// submission closes. Null when there is none, so the submission does
    /// nothing.</summary>
    public static Element? FormDialog(Element form)
    {
        ArgumentNullException.ThrowIfNull(form);
        for (var ancestor = form.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor.LocalName == "dialog" && ancestor.Namespace == Element.HtmlNamespace)
            {
                return ancestor;
            }
        }

        return null;
    }

    /// <summary>The open attribute changed. Added to a connected dialog, it
    /// joins the open dialogs list. Removed by script, the dialog stops being
    /// modal without close events.</summary>
    internal static void AttributeChanged(Element dialog, string localName, string? newValue)
    {
        if (localName != "open")
        {
            return;
        }

        if (newValue is not null)
        {
            if (dialog.IsConnectedToDocument)
            {
                AddOpenDialog(dialog);
            }

            return;
        }

        if (Dialogs.TryGetValue(dialog, out var data))
        {
            SetModal(dialog, data, false);
            Closed(dialog);
        }
    }

    /// <summary>HTML dialog insertion steps: an inserted dialog with an open
    /// attribute joins the open dialogs list.</summary>
    internal static void Inserted(Element inserted, Document document)
    {
        if (IsOpenDialogElement(inserted))
        {
            AddOpenDialog(inserted);
        }

        if (inserted.FirstChild is null)
        {
            return;
        }

        foreach (var descendant in inserted.DescendantElements())
        {
            if (IsOpenDialogElement(descendant))
            {
                AddOpenDialog(descendant);
            }
        }
    }

    /// <summary>HTML dialog removing steps.</summary>
    internal static void Removed(Node removed, Document document)
    {
        if (!OpenDialogs.TryGetValue(document, out var open) || open.Count == 0)
        {
            return;
        }

        foreach (var dialog in open.ToArray())
        {
            if (IsInclusiveAncestor(removed, dialog) && Dialogs.TryGetValue(dialog, out var data))
            {
                SetModal(dialog, data, false);
                Closed(dialog);
            }
        }
    }

    // HTML "close the dialog".
    private static void CloseDialog(Element dialog, string? result, Action<EventTarget, Event> dispatch)
    {
        if (!dialog.HasAttribute("open"))
        {
            return;
        }

        FireBeforeToggle(dialog, "open", "closed", cancelable: false, dispatch);
        if (!dialog.HasAttribute("open"))
        {
            return;
        }

        var data = Dialogs.GetOrCreateValue(dialog);
        QueueToggleEvent(dialog, data, "open", "closed");
        var wasModal = data.IsModal;
        dialog.RemoveAttribute("open");
        SetModal(dialog, data, false);
        Closed(dialog);
        data.RequestValue = null;
        if (data.PreviouslyFocused is { } previous)
        {
            data.PreviouslyFocused = null;
            if (wasModal || HtmlFocus.HoldsFocus(dialog))
            {
                HtmlFocus.Focus(previous, dispatch: dispatch);
            }
        }

        if (result is not null)
        {
            data.ReturnValue = result;
        }

        QueueTask(dialog, () => dialog.DispatchEvent(new Event("close") { IsTrusted = true }));
    }

    private static void Opened(Element dialog)
    {
        if (dialog.IsConnectedToDocument)
        {
            AddOpenDialog(dialog);
        }
    }

    private static void AddOpenDialog(Element dialog)
    {
        var document = dialog.OwnerDocument!;
        var open = OpenDialogs.GetOrCreateValue(document);
        if (!open.Contains(dialog))
        {
            open.Add(dialog);
            var data = Dialogs.GetOrCreateValue(dialog);
            data.Watcher = new HtmlCloseWatcher(document)
            {
                Enabled = () => data.RequestingClose || ClosedBy(dialog) != "none",
                CancelAction = (cancelable, dispatch) =>
                {
                    var cancel = new Event("cancel", new EventInit(Cancelable: cancelable)) { IsTrusted = true };
                    dispatch(dialog, cancel);
                    return !cancel.DefaultPrevented;
                },
                CloseAction = dispatch => CloseDialog(dialog, data.RequestValue, dispatch),
            };
        }
    }

    private static bool IsOpenDialogElement(Element element)
        => element.LocalName == "dialog" && element.Namespace == Element.HtmlNamespace && element.HasAttribute("open");

    private static void Closed(Element dialog)
    {
        if (Dialogs.TryGetValue(dialog, out var data))
        {
            data.Watcher?.Destroy();
            data.Watcher = null;
        }
        if (dialog.OwnerDocument is { } document && OpenDialogs.TryGetValue(document, out var open))
        {
            open.Remove(dialog);
        }
    }

    private static void SetModal(Element dialog, DialogData data, bool modal)
    {
        if (data.IsModal == modal)
        {
            return;
        }

        data.IsModal = modal;
        data.ModalTopLayer |= modal;
        if (dialog.OwnerDocument is { } document)
        {
            if (modal)
            {
                document.AddToTopLayer(dialog);
            }
            else
            {
                document.RemoveFromTopLayer(dialog);
            }
        }

        dialog.NoteStatePseudoClassChange(ElementStatePseudoClass.Modal);
    }

    private static bool IsInclusiveAncestor(Node ancestor, Node node)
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

    private static bool FireBeforeToggle(Element dialog, string oldState, string newState, bool cancelable,
        Action<EventTarget, Event> dispatch)
    {
        var @event = new ToggleEvent("beforetoggle", new EventInit(Cancelable: cancelable))
        {
            OldState = oldState,
            NewState = newState,
            IsTrusted = true,
        };
        dispatch(dialog, @event);
        return !@event.DefaultPrevented;
    }

    // HTML "queue a dialog toggle event task": a pending toggle event keeps
    // its old state, so quick changes coalesce into one event.
    private static void QueueToggleEvent(Element dialog, DialogData data, string oldState, string newState)
    {
        if (data.PendingToggle is { } pending)
        {
            oldState = pending.OldState;
            pending.Cancelled = true;
        }

        var task = new PendingToggle(oldState);
        data.PendingToggle = task;
        QueueTask(dialog, () =>
        {
            if (task.Cancelled)
            {
                return;
            }

            data.PendingToggle = null;
            dialog.DispatchEvent(new ToggleEvent("toggle") { OldState = task.OldState, NewState = newState, IsTrusted = true });
        });
    }

    private static void QueueTask(Element dialog, Action task)
    {
        if (dialog.OwnerDocument is { } document)
        {
            HtmlPopover.QueueTask(document, task);
        }
    }

    private sealed class DialogData
    {
        public bool IsModal { get; set; }

        public bool ModalTopLayer { get; set; }

        public HtmlCloseWatcher? Watcher { get; set; }

        public bool RequestingClose { get; set; }

        public string? RequestValue { get; set; }

        public string ReturnValue { get; set; } = "";

        public PendingToggle? PendingToggle { get; set; }

        public Element? PointerDownDialog { get; set; }

        /// <summary>The element focused when the dialog opened, focused again
        /// when it closes.</summary>
        public Element? PreviouslyFocused { get; set; }
    }

    private sealed class PendingToggle(string oldState)
    {
        public string OldState { get; } = oldState;

        public bool Cancelled { get; set; }
    }
}
