// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>What moved focus. It decides whether the newly focused element matches <c>:focus-visible</c> and where
/// a text control's caret goes.</summary>
public enum FocusTrigger
{
    Unknown = 0,

    /// <summary><c>focus()</c>, <c>blur()</c>, autofocus, dialogs and popovers.</summary>
    Script,

    /// <summary>A key press, such as Tab or an access key, or a host focus request.</summary>
    Keyboard,

    /// <summary>A pointer press.</summary>
    Pointer,
}

/// <summary>The options of <c>focus()</c>. A null <paramref name="FocusVisible"/> leaves the choice to the
/// <c>:focus-visible</c> heuristic.</summary>
public readonly record struct FocusOptions(bool PreventScroll, bool? FocusVisible);

/// <summary>HTML §6.6 focus: focusable areas, focus delegates, and the focusing and unfocusing steps that every
/// focus change runs, whether user input, script or the host caused it.</summary>
public static class HtmlFocus
{
    private static readonly ConditionalWeakTable<Document, Action<Element>> Revealers = [];

    /// <summary>True for an element the user or script can focus: not inert,
    /// not actually disabled, and focusable by default, an editing host, a frame showing a document, or given
    /// a valid <c>tabindex</c>. Rendering is not checked here; the host's focus fixup
    /// blurs a focused element that is no longer rendered.</summary>
    public static bool IsFocusable(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (HtmlDialog.IsInert(element) || DelegatesFocus(element))
        {
            return false;
        }

        // SVG and MathML elements take focus through tabindex.
        if (element.Namespace != Element.HtmlNamespace)
        {
            return HasValidTabIndex(element);
        }

        if ((HtmlFormControls.IsSubmittable(element) && HtmlFormControls.IsActuallyDisabled(element))
            || (element.LocalName == "input" && HtmlFormControls.InputType(element) == "hidden"))
        {
            return false;
        }

        return HasValidTabIndex(element) || Editing.EditingHost.IsEditingHost(element) || ContentDocument(element) is not null || element.LocalName switch
        {
            "a" => element.HasAttribute("href"),
            "button" or "input" or "select" or "textarea" => true,
            // Chrome and Firefox: media controls take focus, so their keys reach the element.
            "audio" or "video" => element.HasAttribute("controls"),
            "summary" => ReflectedAttributes.IsSummaryForParentDetails(element),
            _ => false,
        };
    }

    /// <summary>Installs how the user agent scrolls an element into view when script or the keyboard moves focus
    /// to it. Without one, focus never scrolls.</summary>
    public static void SetRevealer(Document document, Action<Element> reveal)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(reveal);
        Revealers.AddOrUpdate(document, reveal);
    }

    /// <summary>The focusing steps of <c>focus()</c>. A disconnected, inert or unfocusable element, or the
    /// element that already has focus, is left alone. Unless <see cref="FocusOptions.PreventScroll"/> is set, the
    /// element scrolls into view. A text control keeps its selection.</summary>
    public static void FocusFromScript(Element element, FocusOptions options)
    {
        ArgumentNullException.ThrowIfNull(element);
        // HTML §4.10.4. A label without its own focusable area delegates
        // to its control. A hidden label may still name a visible control.
        if (element is { Namespace: Element.HtmlNamespace, LocalName: "label" }
            && (!IsFocusable(element) || !LabelFocusRendered(element)))
        {
            if (!element.IsConnectedToDocument || HtmlDialog.IsInert(element)
                || HtmlFormControls.LabeledControl(element) is not { } control || !LabelFocusRendered(control))
            {
                return;
            }
            element = control;
        }
        if (FocusableArea(element) is { } area)
        {
            RunFocusingSteps(area, FocusTrigger.Script, options, CaretPlacement.Keep, EventDispatch.Direct);
        }
    }

    private static bool LabelFocusRendered(Element element)
        => element.OwnerDocument?.IsLabelFocusRendered?.Invoke(element) ?? !element.HasAttribute("hidden");

    /// <summary>The element the focusing steps give focus to for <paramref name="target"/>: the target when it is
    /// focusable, else for a host that delegates focus the focused element inside it or its focus delegate, else
    /// null (HTML "get the focusable area").</summary>
    internal static Element? FocusableArea(Element target)
    {
        if (IsFocusable(target))
        {
            return target;
        }

        if (!DelegatesFocus(target))
        {
            return null;
        }

        if (target.OwnerDocument?.FocusedElement is { } focused && ShadowIncluding.IsInclusiveAncestor(target.ShadowRoot!, focused))
        {
            return focused;
        }

        return FocusDelegate(target);
    }

    private static bool DelegatesFocus(Element element) => element.ShadowRoot is { DelegatesFocus: true };

    /// <summary>The focusing steps that dialogs and popovers run. <paramref name="evenIfNotFocusable"/> focuses a
    /// dialog with nothing focusable inside. <paramref name="dispatch"/> fires the focus events, directly when
    /// null. Returns true when <paramref name="element"/> holds focus afterwards.</summary>
    internal static bool Focus(Element element, bool evenIfNotFocusable = false, Action<EventTarget, Event>? dispatch = null)
    {
        if ((evenIfNotFocusable ? element : FocusableArea(element)) is { } area)
        {
            RunFocusingSteps(area, FocusTrigger.Script, default, CaretPlacement.Keep, dispatch ?? EventDispatch.Direct);
        }

        return element.OwnerDocument is { } document && ReferenceEquals(document.FocusedElement, element);
    }

    /// <summary>Moves focus to <paramref name="target"/> for user input and runs the focus update steps. A text
    /// control gets its caret at the end. Does nothing when <paramref name="target"/> already has focus, is inert,
    /// is disconnected or is an actually disabled form control. <paramref name="dispatch"/> fires the focus events
    /// and any <c>change</c> of the element losing focus.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not keyboard or pointer.</exception>
    public static void FocusFromUser(Element target, FocusTrigger trigger, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(dispatch);
        FocusFromUser(target, trigger, CaretPlacement.End, dispatch);
    }

    private static void FocusFromUser(Element target, FocusTrigger trigger, CaretPlacement caret, Action<EventTarget, Event> dispatch)
    {
        if (trigger is not (FocusTrigger.Keyboard or FocusTrigger.Pointer))
        {
            throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "User focus comes from a keyboard or a pointer.");
        }

        if (target.OwnerDocument is not { } document)
        {
            return;
        }

        document.InputModality = trigger;
        if (HtmlDialog.IsInert(target) || (HtmlFormControls.IsFormControl(target) && HtmlFormControls.IsActuallyDisabled(target)))
        {
            return;
        }

        // A host that delegates focus with nothing focusable inside takes no focus.
        if ((DelegatesFocus(target) ? FocusableArea(target) : target) is { } area)
        {
            RunFocusingSteps(area, trigger, default, caret, dispatch);
        }
    }

    /// <summary>The focus a press of the primary button gives: the nearest flat-tree inclusive ancestor of
    /// <paramref name="hit"/> that is focusable gets focus, or the viewport does when there is none. A null hit
    /// focuses the viewport of <paramref name="document"/>. <paramref name="dispatch"/> fires the focus events and
    /// any <c>change</c> of the element losing focus.</summary>
    public static void FocusFromPointer(Document document, Element? hit, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        document.InputModality = FocusTrigger.Pointer;
        for (Node? node = hit; node is not null; node = FlatParent(node))
        {
            if (node is Element candidate && FocusableArea(candidate) is { } area)
            {
                RunFocusingSteps(area, FocusTrigger.Pointer, default, CaretPlacement.End, dispatch);
                return;
            }
        }

        FocusViewport(document, dispatch);
    }

    /// <summary>The unfocusing steps of <c>blur()</c>: when <paramref name="element"/> has focus, focus moves to
    /// the viewport through the focus update steps.</summary>
    public static void Unfocus(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.OwnerDocument is not { FocusedElement: { } focused } document)
        {
            return;
        }

        // HTML §6.6.4. A delegating shadow host unfocuses its shadow
        // descendant. A light child assigned to a slot is outside the root.
        if ((ReferenceEquals(focused, element)
            || (element.ShadowRoot is { DelegatesFocus: true } root && ShadowIncluding.IsInclusiveAncestor(root, focused)))
            && !HtmlDialog.IsInert(focused))
        {
            FocusViewport(document, EventDispatch.Direct);
        }
    }

    /// <summary>The focus fixup that "update the rendering" runs: when the focused element is no longer connected,
    /// focusable or rendered, the viewport takes focus and <c>blur</c> and <c>focusout</c> fire at the element.
    /// <paramref name="focusedElementIsRendered"/> is whether the host's layout has a box for the focused
    /// element. <paramref name="dispatch"/> fires the events.</summary>
    public static void FixUp(Document document, bool focusedElementIsRendered, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (document.FocusedElement is { } focused
            && (!focusedElementIsRendered || !focused.IsConnectedToDocument || !IsFocusable(focused)))
        {
            FocusViewport(document, dispatch);
        }
    }

    /// <summary>The focusing steps for the document's viewport: the focused element, if any, commits its change
    /// and gets <c>blur</c> and <c>focusout</c> with no related target.</summary>
    internal static void FocusViewport(Document document, Action<EventTarget, Event> dispatch)
    {
        if (document.FocusedElement is { } old)
        {
            LeaveFocus(document, old, related: null, dispatch);
        }
    }

    /// <summary>HTML node removing steps: when the focused element leaves the document with
    /// <paramref name="removed"/>, the viewport takes focus. No blur fires.</summary>
    internal static void Removed(Node removed, Document document)
    {
        for (Node? node = document.FocusedElement; node is not null; node = node.ParentNode ?? (node as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(node, removed))
            {
                document.FocusedElement = null;
                document.FocusVisible = false;
                return;
            }
        }
    }

    /// <summary>Notes a key press for the <c>:focus-visible</c> heuristic: once the user presses a key, the
    /// focused element matches, as in browsers.</summary>
    internal static void NoteKeyboardInput(Document document)
    {
        document.InputModality = FocusTrigger.Keyboard;
        document.FocusVisible = document.FocusedElement is not null;
    }

    /// <summary>Notes a pointer press for the <c>:focus-visible</c> heuristic. Script focus that follows matches
    /// only for a text-entry element or when the element losing focus matched.</summary>
    public static void NotePointerInput(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.InputModality = FocusTrigger.Pointer;
    }

    /// <summary>HTML "flush autofocus candidates" for a document that has finished parsing: when nothing has
    /// focus yet, the first focusable element with <c>autofocus</c> takes focus as script focus would give
    /// it.</summary>
    public static void RunAutofocus(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.FocusedElement is not null || document.AutofocusProcessed)
        {
            return;
        }

        foreach (var node in document.ShadowIncludingDescendants())
        {
            if (node is Element element && element.HasAttribute("autofocus") && FocusableArea(element) is { } area)
            {
                document.AutofocusProcessed = true;
                RunFocusingSteps(area, FocusTrigger.Script, default, CaretPlacement.Keep, EventDispatch.Direct);
                return;
            }
        }
    }

    private enum CaretPlacement
    {
        Unknown = 0,
        Keep,
        End,
        SelectAll,
    }

    // HTML "focusing steps" and "focus update steps". Listeners of the old element's events may move focus or
    // remove the target, so the target is checked again before it takes focus.
    private static void RunFocusingSteps(Element target, FocusTrigger trigger, FocusOptions options, CaretPlacement caret,
        Action<EventTarget, Event> dispatch)
    {
        if (target.OwnerDocument is not { } document || !target.IsConnectedToDocument || HtmlDialog.IsInert(target)
            || ReferenceEquals(document.FocusedElement, target))
        {
            return;
        }

        EnterFrameChain(document, dispatch);
        if (ReferenceEquals(document.FocusedElement, target) || !target.IsConnectedToDocument)
        {
            return;
        }

        var old = document.FocusedElement;
        var oldVisible = old is not null && document.FocusVisible;
        if (old is not null)
        {
            LeaveFocus(document, old, target, dispatch);
            if (document.FocusedElement is not null || !target.IsConnectedToDocument || HtmlDialog.IsInert(target))
            {
                return;
            }
        }

        document.FocusedElement = target;
        document.FocusVisible = options.FocusVisible ?? MatchesFocusVisible(target, trigger, document.InputModality, oldVisible);
        if (caret is not CaretPlacement.Keep && HtmlFormControls.IsTextControl(target))
        {
            var end = HtmlFormControls.EditText(target).Length;
            HtmlFormControls.SetSelectionRange(target, caret is CaretPlacement.SelectAll && target.LocalName == "input" ? 0 : end, end, "none");
        }

        // A pointer press lands on a visible element, so only other focus scrolls.
        if (!options.PreventScroll && trigger is not FocusTrigger.Pointer && Revealers.TryGetValue(document, out var reveal))
        {
            reveal(target);
        }

        Editing.EditingHost.PlaceCaretOnFocus(target);

        dispatch(target, FocusEvent("focus", bubbles: false, old, document));
        dispatch(target, FocusEvent("focusin", bubbles: true, old, document));
    }

    // The old chain of the focus update steps: a text control commits its change, then the element loses focus
    // and gets blur and focusout. The document has no focused element while they fire, as in browsers.
    private static void LeaveFocus(Document document, Element old, Element? related, Action<EventTarget, Event> dispatch)
    {
        HtmlTextEditing.CommitChange(old, dispatch);
        if (old.FormStateIfAny is { UserEditedValue: true })
        {
            HtmlFormControls.SetUserValidityOf(old, value: true);
        }

        if (!ReferenceEquals(document.FocusedElement, old))
        {
            return;
        }

        document.FocusedElement = null;
        document.FocusVisible = false;
        dispatch(old, FocusEvent("blur", bubbles: false, related, document));
        dispatch(old, FocusEvent("focusout", bubbles: true, related, document));
        // Blur listeners still see the editing position. Once focus has
        // moved, a single-line field shows its value from the beginning.
        if (old.LocalName == "input" && HtmlFormControls.IsTextControl(old)
            && !ReferenceEquals(document.FocusedElement, old))
        {
            document.ResetInputScroll?.Invoke(old);
        }
    }

    // [Selectors 4] §6.4 leaves :focus-visible to heuristics. Chrome and Firefox both match keyboard focus and
    // text-entry elements, and script focus unless the user last used a pointer and the element losing focus
    // did not match.
    private static bool MatchesFocusVisible(Element target, FocusTrigger trigger, FocusTrigger modality, bool oldVisible)
        => IsTextEntry(target) || trigger switch
        {
            FocusTrigger.Keyboard => true,
            FocusTrigger.Script => oldVisible || modality is not FocusTrigger.Pointer,
            _ => false,
        };

    private static bool IsTextEntry(Element element)
        => HtmlFormControls.IsTextControl(element) || HtmlElementAttributes.IsContentEditable(element);

    // [UI Events] focus events the user agent dispatches are composed.
    private static FocusEvent FocusEvent(string type, bool bubbles, EventTarget? related, Document document)
        => new(type, new EventInit(Bubbles: bubbles, Composed: true))
        {
            RelatedTarget = related,
            View = document.WindowTarget,
            IsTrusted = true,
        };

    /// <summary>True when <paramref name="document"/> has focus: a top-level document does while the host's view
    /// holds system focus, and a frame's document does while it is the frame's active document and its container
    /// element has focus in a document that has focus.</summary>
    public static bool HasFocus(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        for (var current = document; ;)
        {
            if (!Containers.TryGetValue(current, out var container))
            {
                return !SystemUnfocused.TryGetValue(current, out _);
            }

            // [HTML] "has focus steps" walk from the top-level active document, so a document its frame has
            // navigated away from is not on the path.
            if (container.OwnerDocument is not { } parent || !ReferenceEquals(parent.FocusedElement, container)
                || !ReferenceEquals(ContentDocument(container), current))
            {
                return false;
            }

            current = parent;
        }
    }

    private static readonly ConditionalWeakTable<Document, Element> Containers = [];

    // The content document of each frame element, the reverse of Containers. The reference is weak, so that a
    // frame element kept alive after removal does not keep its document, window and realm alive.
    private static readonly ConditionalWeakTable<Element, WeakReference<Document>> ContentDocuments = [];

    private static Document? ContentDocument(Element container)
        => ContentDocuments.TryGetValue(container, out var reference) && reference.TryGetTarget(out var document) ? document : null;

    // Top-level documents whose host view does not hold system focus. Documents start focused.
    private static readonly ConditionalWeakTable<Document, object> SystemUnfocused = [];

    /// <summary>Sets whether the host view of the top-level <paramref name="document"/> holds system focus,
    /// without events, for a document that loads into an unfocused view.</summary>
    public static void InitializeSystemFocus(Document document, bool focused)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (focused)
        {
            SystemUnfocused.Remove(document);
        }
        else
        {
            SystemUnfocused.AddOrUpdate(document, document);
        }
    }

    /// <summary>The host view of the top-level <paramref name="document"/> gained or lost system focus. A change
    /// fires its events in the focused document: the deepest document reached by following focused frame
    /// elements, which is the top-level document when no frame has focus. On loss, as Chrome and Firefox do,
    /// <c>blur</c> and <c>focusout</c> fire at that document's focused element and then <c>blur</c> at its
    /// window; on gain, <c>focus</c> fires at the window and then <c>focus</c> and <c>focusin</c> at the
    /// focused element. The focused element stays focused, and every document of the chain reports
    /// <see cref="HasFocus"/> accordingly. <paramref name="dispatch"/> fires the events.</summary>
    public static void SetSystemFocus(Document document, bool focused, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (focused == !SystemUnfocused.TryGetValue(document, out _))
        {
            return;
        }

        InitializeSystemFocus(document, focused);
        var chain = Chain(FocusedDocument(document));
        if (focused)
        {
            document.NotifyViewActivated();
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                Enter(chain[i], chain[i].FocusedElement, dispatch);
            }
        }
        else
        {
            foreach (var entry in chain)
            {
                Leave(entry, entry.FocusedElement, dispatch);
            }
        }
    }

    // A document of the focus chain gains focus: focus at its window, then focus and focusin at its focused
    // element.
    private static void Enter(Document document, Element? element, Action<EventTarget, Event> dispatch)
    {
        Fire(dispatch, document.WindowTarget, FocusEvent("focus", bubbles: false, null, document));
        Fire(dispatch, element, FocusEvent("focus", bubbles: false, null, document));
        Fire(dispatch, element, FocusEvent("focusin", bubbles: true, null, document));
    }

    // A document of the focus chain loses focus: blur and focusout at its focused element, then blur at its
    // window.
    private static void Leave(Document document, Element? element, Action<EventTarget, Event> dispatch)
    {
        Fire(dispatch, element, FocusEvent("blur", bubbles: false, null, document));
        Fire(dispatch, element, FocusEvent("focusout", bubbles: true, null, document));
        Fire(dispatch, document.WindowTarget, FocusEvent("blur", bubbles: false, null, document));
    }

    // document and the documents of the frame elements that contain it, innermost first. A frame element that
    // is not connected has no content navigable, so the chain ends below it.
    private static List<Document> Chain(Document document)
    {
        var chain = new List<Document> { document };
        while (Containers.TryGetValue(chain[^1], out var container) && container.IsConnectedToDocument
            && container.OwnerDocument is { } parent && ReferenceEquals(ContentDocument(container), chain[^1]))
        {
            chain.Add(parent);
        }

        return chain;
    }

    private static void Fire(Action<EventTarget, Event> dispatch, EventTarget? target, Event focusEvent)
    {
        if (target is not null)
        {
            dispatch(target, focusEvent);
        }
    }

    // [HTML] focus update steps across frames, before an element of document takes focus. The documents of the
    // old focus chain that the new one leaves lose focus, innermost first. Each frame element of the new chain
    // then takes focus in its document, outermost first, and each document that joins the chain gains focus.
    private static void EnterFrameChain(Document document, Action<EventTarget, Event> dispatch)
    {
        var chain = Chain(document);
        var old = Chain(FocusedDocument(chain[^1]));
        if (chain.Count == 1 && old.Count == 1)
        {
            return;
        }

        foreach (var leaving in old)
        {
            if (chain.Contains(leaving))
            {
                break;
            }

            var element = leaving.FocusedElement;
            if (element is not null)
            {
                LeaveFocus(leaving, element, related: null, dispatch);
            }

            Fire(dispatch, leaving.WindowTarget, FocusEvent("blur", bubbles: false, null, leaving));
        }

        for (var i = chain.Count - 1; i > 0; i--)
        {
            var parent = chain[i];
            var child = chain[i - 1];
            if (!Containers.TryGetValue(child, out var container) || ReferenceEquals(parent.FocusedElement, container))
            {
                continue;
            }

            if (parent.FocusedElement is { } previous)
            {
                LeaveFocus(parent, previous, container, dispatch);
            }

            if (parent.FocusedElement is not null || !container.IsConnectedToDocument)
            {
                return;
            }

            parent.FocusedElement = container;
            dispatch(container, FocusEvent("focus", bubbles: false, null, parent));
            dispatch(container, FocusEvent("focusin", bubbles: true, null, parent));
            Fire(dispatch, child.WindowTarget, FocusEvent("focus", bubbles: false, null, child));
        }
    }

    /// <summary>[HTML] The focusing steps for the navigable of <paramref name="document"/>, as
    /// <c>window.focus()</c> runs them. The focusable area of a navigable is its active document, so each frame
    /// element between the top-level document and <paramref name="document"/> takes focus in its own document,
    /// and the viewport of <paramref name="document"/> takes focus from its focused element. Nothing changes when
    /// the document has focus and no focused element. <paramref name="dispatch"/> fires the focus events.</summary>
    public static void FocusWindow(Document document, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        EnterFrameChain(document, dispatch);
        FocusViewport(document, dispatch);
    }

    /// <summary>Records that <paramref name="document"/> is the content document of the frame element
    /// <paramref name="container"/>.</summary>
    public static void SetContainer(Document document, Element container)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(container);
        Containers.AddOrUpdate(document, container);
        ContentDocuments.AddOrUpdate(container, new WeakReference<Document>(document));
    }

    /// <summary>[HTML] The focused document under <paramref name="top"/>: the deepest document reached by
    /// following focused frame elements, or <paramref name="top"/> when no frame has focus. Keys go to it.</summary>
    public static Document FocusedDocument(Document top)
    {
        ArgumentNullException.ThrowIfNull(top);
        var current = top;
        while (current.FocusedElement is { } focused && ContentDocument(focused) is { } content
            && Containers.TryGetValue(content, out var container) && ReferenceEquals(container, focused))
        {
            current = content;
        }

        return current;
    }

    /// <summary>[HTML] sequential focus navigation for Tab and Shift+Tab. Positive <c>tabindex</c> values come
    /// first in ascending order, then <c>tabindex</c> 0 and focusable-by-default elements in tree order. A radio
    /// group is one stop in either direction, its checked tab stop or the first eligible member. A text
    /// input reached this way has its text selected. The ends wrap because there is no browser chrome to move to.
    /// <paramref name="dispatch"/> fires the focus events.</summary>
    public static void NavigateSequentially(Document document, bool backward, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(dispatch);
        var sorted = new List<Element>();
        FlattenScope(document, sorted);
        sorted.RemoveAll(static element => HtmlDialog.IsInert(element));
        if (sorted.Count == 0)
        {
            return;
        }

        var focused = document.FocusedElement;
        var current = focused is null ? -1 : sorted.IndexOf(focused);
        var step = backward ? sorted.Count - 1 : 1;
        var position = current < 0 ? (backward ? 0 : sorted.Count - 1) : current;
        Dictionary<RadioGroup, Element>? radioStops = null;
        for (var visited = 0; visited < sorted.Count; visited++)
        {
            position = (position + step) % sorted.Count;
            var candidate = sorted[position];
            if (ReferenceEquals(candidate, focused))
            {
                return;
            }

            if (GroupOf(candidate) is { } group
                && !ReferenceEquals((radioStops ??= RadioStops(sorted))[group], candidate))
            {
                continue;
            }

            FocusFromUser(candidate, FocusTrigger.Keyboard, CaretPlacement.SelectAll, dispatch);
            return;
        }
    }

    private readonly record struct RadioGroup(Node Root, Element? Form, string Name);

    private static RadioGroup? GroupOf(Element element)
    {
        if (element is not { Namespace: Element.HtmlNamespace, LocalName: "input" }
            || element.GetAttribute("name") is not { Length: > 0 } name || HtmlFormControls.InputType(element) != "radio")
        {
            return null;
        }

        return new(HtmlFormControls.TreeRoot(element), HtmlFormControls.FormOwner(element), name);
    }

    // Only members in the navigation order can stand for their group. The
    // focused radio can differ from the stop after a script changes checkedness.
    private static Dictionary<RadioGroup, Element> RadioStops(List<Element> sorted)
    {
        var stops = new Dictionary<RadioGroup, Element>();
        foreach (var member in sorted)
        {
            if (GroupOf(member) is not { } group)
            {
                continue;
            }

            if (HtmlFormControls.Checked(member))
            {
                stops[group] = member;
            }
            else
            {
                stops.TryAdd(group, member);
            }
        }

        return stops;
    }

    // The element's place in the sequential focus order, or -1 when it is not in it.
    private static int SequentialTabIndex(Element element)
    {
        if ((HtmlFormControls.IsFormControl(element) && HtmlFormControls.IsActuallyDisabled(element))
            || (element.LocalName == "input" && HtmlFormControls.InputType(element) == "hidden"))
        {
            return -1;
        }

        if (element.GetAttribute("tabindex") is { } attribute
            && int.TryParse(attribute.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
        {
            return index < 0 ? -1 : index;
        }

        return element.LocalName switch
        {
            "a" => element.HasAttribute("href") ? 0 : -1,
            "button" or "input" or "select" or "textarea" => 0,
            "audio" or "video" => element.HasAttribute("controls") ? 0 : -1,
            _ => Editing.EditingHost.IsEditingHost(element) && element.ParentNode is not Document ? 0 : -1,
        };
    }

    /// <summary>HTML "autofocus delegate": the focusable area of the first descendant of
    /// <paramref name="root"/>, or of its shadow root when it is a host, that has an <c>autofocus</c> attribute and
    /// one, or null.</summary>
    internal static Element? AutofocusDelegate(Node root)
    {
        foreach (var descendant in ((root as Element)?.ShadowRoot ?? root).DescendantElements())
        {
            if (descendant.HasAttribute("autofocus") && FocusableArea(descendant) is { } area)
            {
                return area;
            }
        }

        return null;
    }

    /// <summary>HTML "focus delegate": the autofocus delegate of <paramref name="root"/>, else its first
    /// descendant that is focusable (sequentially focusable for a dialog) or is a host whose focus delegate is
    /// found, or null. A host that does not delegate focus has none.</summary>
    internal static Element? FocusDelegate(Element root)
    {
        if (root.ShadowRoot is { DelegatesFocus: false })
        {
            return null;
        }

        if (AutofocusDelegate(root) is { } autofocus)
        {
            return autofocus;
        }

        var dialog = root.LocalName == "dialog" && root.Namespace == Element.HtmlNamespace;
        foreach (var descendant in (root.ShadowRoot ?? (Node)root).DescendantElements())
        {
            if (dialog ? SequentialTabIndex(descendant) >= 0 && IsFocusable(descendant) : IsFocusable(descendant))
            {
                return descendant;
            }

            if (descendant.ShadowRoot is not null && FocusDelegate(descendant) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }

    // HTML "flattened tabindex-ordered focus navigation scope" of a document, shadow host or slot. A scope owner
    // that is not focusable is replaced by its scope; a focusable one is followed by it.
    private static void FlattenScope(Node owner, List<Element> result)
    {
        var members = new List<(Element Element, int Index)>();
        CollectScope(owner, members);

        // A stable sort keeps tree order among equal indexes.
        foreach (var (member, _) in members.OrderBy(static entry => entry.Index == 0 ? int.MaxValue : entry.Index))
        {
            if (!IsScopeOwner(member))
            {
                result.Add(member);
                continue;
            }

            if (IsFocusable(member) && SequentialTabIndex(member) >= 0)
            {
                result.Add(member);
            }

            FlattenScope(member, result);
        }
    }

    // The members of owner's focus navigation scope with their tabindex values: the elements whose associated
    // focus navigation owner is owner and that are sequentially focusable or own a scope of their own.
    private static void CollectScope(Node owner, List<(Element Element, int Index)> members)
    {
        IEnumerable<Node> starts = owner switch
        {
            Element { ShadowRoot: { } shadow } => Children(shadow),
            Element slot => slot.GetRootNode(default) is ShadowRoot root ? root.AssignedNodes(slot) : [],
            _ => Children(owner),
        };
        foreach (var start in starts)
        {
            Collect(start, members);
        }

        static IEnumerable<Node> Children(Node parent)
        {
            for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
            {
                yield return child;
            }
        }

        static void Collect(Node node, List<(Element Element, int Index)> members)
        {
            if (node is not Element element)
            {
                return;
            }

            if (IsScopeOwner(element))
            {
                var index = ScopeOwnerIndex(element);
                if (index >= 0)
                {
                    members.Add((element, index));
                }

                // A host's children belong to its slots, and a slot with assigned nodes shows them instead of its
                // own children.
                if (element.ShadowRoot is not null || element.GetRootNode(default) is not ShadowRoot root
                    || root.AssignedNodes(element).Count > 0)
                {
                    return;
                }
            }
            else if (SequentialTabIndex(element) is var tabIndex and >= 0)
            {
                members.Add((element, tabIndex));
            }

            for (var child = element.FirstChild; child is not null; child = child.NextSibling)
            {
                Collect(child, members);
            }
        }
    }

    // [HTML] a shadow host or a slot in a shadow tree owns a focus navigation scope.
    private static bool IsScopeOwner(Element element)
        => element.ShadowRoot is not null
           || (FlatTree.IsSlotElement(element) && element.GetRootNode(default) is ShadowRoot);

    // A scope owner without a tabindex attribute sits in its parent scope at index 0; a negative tabindex leaves
    // its whole scope out of the order, as in Chrome and Firefox.
    private static int ScopeOwnerIndex(Element owner)
        => owner.GetAttribute("tabindex") is { } attribute
           && int.TryParse(attribute.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index)
            ? index
            : 0;

    private static Node? FlatParent(Node node)
        => (Node?)ShadowIncluding.AssignedSlot(node) ?? (node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode);

    /// <summary>True when the document's focused element is
    /// <paramref name="element"/> or inside it.</summary>
    internal static bool HoldsFocus(Element element)
    {
        for (Node? node = element.OwnerDocument?.FocusedElement; node is not null; node = node.ParentNode ?? (node as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(node, element))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasValidTabIndex(Element element)
        => element.GetAttribute("tabindex") is { } value
            && int.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
}
