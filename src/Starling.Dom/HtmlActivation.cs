// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>
/// Follows a hyperlink for an activated <c>a</c> or <c>area</c> element. <paramref name="href"/> is the raw
/// attribute value. <paramref name="userInvolved"/> is true when a trusted event caused the activation.
/// Returns true when the handler navigated, queued the navigation or let the page cancel it.
/// </summary>
public delegate bool HyperlinkHandler(Element anchor, string href, bool userInvolved);

/// <summary>Navigates for <paramref name="form"/> after its <c>submit</c> event was not canceled.
/// <paramref name="userInvolved"/> is true when a trusted event caused the submission. Returns true when the
/// handler navigated, queued the navigation or let the page cancel it.</summary>
public delegate bool FormSubmissionHandler(Element form, Element submitter, bool userInvolved);

/// <summary>
/// HTML activation behavior, run by event dispatch for <c>click</c> MouseEvents whether a user or a script
/// dispatched them.
/// </summary>
public static class HtmlActivation
{
    // HTML §6.4.2. The host also dispatches activation-triggering input on
    // pages without a script realm. Their close watchers follow the same rules.
    internal static bool TriggersActivation(Event inputEvent)
        => inputEvent switch
        {
            KeyboardEvent { Type: "keydown" } key => key.Key != "Escape",
            // A host can activate an outline row directly, without a preceding key or pointer event.
            PointerEvent { Type: "click", IsTrusted: true, PointerId: PointerEvent.NonPointerId } => true,
            PointerEvent { Type: "pointerdown", PointerType: "mouse" } => true,
            PointerEvent { Type: "pointerup" } pointer => pointer.PointerType != "mouse",
            { Type: "mousedown" or "touchend" } => true,
            _ => false,
        };

    private static readonly ConditionalWeakTable<Document, HyperlinkHandler> HyperlinkHandlers = [];
    private static readonly ConditionalWeakTable<Document, FormSubmissionHandler> FormSubmissionHandlers = [];
    private static readonly ConditionalWeakTable<Element, object> ClicksInProgress = [];

    /// <summary>The handler that follows hyperlinks in <paramref name="document"/>, or null when none is set.</summary>
    public static HyperlinkHandler? GetHyperlinkHandler(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return HyperlinkHandlers.TryGetValue(document, out var handler) ? handler : null;
    }

    /// <summary>Replaces the handler that follows hyperlinks in <paramref name="document"/>.</summary>
    public static void SetHyperlinkHandler(Document document, HyperlinkHandler handler)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(handler);
        HyperlinkHandlers.AddOrUpdate(document, handler);
    }

    /// <summary>The handler that navigates for submitted forms in <paramref name="document"/>, or null when none is set.</summary>
    public static FormSubmissionHandler? GetFormSubmissionHandler(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return FormSubmissionHandlers.TryGetValue(document, out var handler) ? handler : null;
    }

    /// <summary>Replaces the handler that navigates for submitted forms in <paramref name="document"/>.</summary>
    public static void SetFormSubmissionHandler(Document document, FormSubmissionHandler handler)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(handler);
        FormSubmissionHandlers.AddOrUpdate(document, handler);
    }

    /// <summary>[HTML] <c>HTMLElement.click()</c>.</summary>
    public static void Click(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        FireSyntheticClick(element, trusted: false, EventDispatch.Direct);
    }

    /// <summary>A click the user agent fires for keyboard activation or implicit submission. It is trusted, so a
    /// link or form it activates counts as user-involved. Returns the click, or null when a disabled control or
    /// a click already in progress at <paramref name="element"/> left it unfired.</summary>
    internal static PointerEvent? ClickFromUser(Element element, Action<EventTarget, Event> dispatch) => FireSyntheticClick(element, trusted: true, dispatch);

    // A label forwards the initiating click. Keyboard and script activation
    // have no pointing device, and use the non-pointer sentinel.
    private static PointerEvent? FireSyntheticClick(Element element, bool trusted, Action<EventTarget, Event> dispatch,
        MouseEvent? source = null)
    {
        if (HtmlFormControls.IsFormControl(element) && HtmlFormControls.IsActuallyDisabled(element))
        {
            return null;
        }

        if (ClicksInProgress.TryGetValue(element, out _))
        {
            return null;
        }

        ClicksInProgress.Add(element, element);
        try
        {
            var pointer = source as PointerEvent;
            var click = new PointerEvent("click", new EventInit(Bubbles: true, Cancelable: true, Composed: true))
            {
                PointerId = pointer?.PointerId ?? PointerEvent.NonPointerId,
                PointerType = pointer?.PointerType ?? string.Empty,
                IsPrimary = pointer?.IsPrimary == true,
                Detail = pointer?.Detail ?? 0,
                ClientX = source?.ClientX ?? 0,
                ClientY = source?.ClientY ?? 0,
                ScreenX = source?.ScreenX ?? 0,
                ScreenY = source?.ScreenY ?? 0,
                Modifiers = source?.Modifiers ?? default,
                Buttons = source?.Buttons ?? 0,
                View = element.OwnerDocument?.WindowTarget,
                IsTrusted = trusted,
            };
            dispatch(element, click);
            return click;
        }
        finally
        {
            ClicksInProgress.Remove(element);
        }
    }

    // [DOM] Dispatch step 5: only a MouseEvent named click selects an activation target.
    internal static bool IsActivationEvent(Event @event) => @event is MouseEvent { Type: "click" };

    internal static bool HasActivationBehavior(Element element) => element.LocalName switch
    {
        "input" => HtmlFormControls.InputType(element) != "hidden",
        "button" or "label" or "summary" => true,
        "a" or "area" => element.HasAttribute("href"),
        _ => false,
    };

    internal static PreActivation LegacyPreActivation(Element element)
    {
        if (element.LocalName != "input")
        {
            return PreActivation.None.Instance;
        }

        switch (HtmlFormControls.InputType(element))
        {
            case "checkbox":
                {
                    var wasChecked = HtmlFormControls.Checked(element);
                    var wasIndeterminate = HtmlFormControls.Indeterminate(element);
                    HtmlFormControls.SetChecked(element, !wasChecked);
                    HtmlFormControls.SetIndeterminate(element, false);
                    return new PreActivation.CheckboxToggled(wasChecked, wasIndeterminate);
                }
            case "radio":
                {
                    var wasChecked = HtmlFormControls.Checked(element);
                    Element? previous = null;
                    foreach (var other in HtmlFormControls.OtherRadioGroupMembers(element))
                    {
                        if (HtmlFormControls.Checked(other))
                        {
                            previous = other;
                            break;
                        }
                    }

                    HtmlFormControls.SetChecked(element, true);
                    return new PreActivation.RadioChecked(wasChecked, previous);
                }
            default:
                return PreActivation.None.Instance;
        }
    }

    internal static void LegacyCanceledActivation(Element element, PreActivation pre)
    {
        switch (pre)
        {
            case PreActivation.CheckboxToggled toggled:
                HtmlFormControls.SetChecked(element, toggled.WasChecked);
                HtmlFormControls.SetIndeterminate(element, toggled.WasIndeterminate);
                break;
            case PreActivation.RadioChecked { WasChecked: false } radio:
                // A listener may have changed the type, so restore both radios explicitly rather than rely on
                // group exclusivity.
                HtmlFormControls.SetChecked(element, false);
                if (radio.PreviouslyChecked is { } previous
                    && HtmlFormControls.OtherRadioGroupMembers(element).Contains(previous))
                {
                    HtmlFormControls.SetChecked(previous, true);
                }

                break;
        }
    }

    internal static void Activate(Element element, Event @event, PreActivation pre)
    {
        switch (element.LocalName)
        {
            case "input":
                ActivateInput(element, pre, @event);
                HtmlPopover.TargetActivation(element, @event.Target);
                break;
            case "button":
                ActivateButton(element, @event.IsTrusted);
                if (!HtmlCommands.Activate(element))
                {
                    HtmlPopover.TargetActivation(element, @event.Target);
                }

                break;
            case "a" or "area":
                FollowHyperlink(element, (MouseEvent)@event);
                break;
            case "label":
                ActivateLabel(element, @event);
                break;
            case "summary":
                ActivateSummary(element, @event);
                break;
        }
    }

    private static void ActivateInput(Element input, PreActivation pre, Event activation)
    {
        var type = HtmlFormControls.InputType(input);
        if (type is not ("checkbox" or "radio") && HtmlFormControls.IsActuallyDisabled(input))
        {
            return;
        }

        switch (type)
        {
            case "checkbox" when input.IsConnected:
                FireInputAndChange(input, EventDispatch.Direct);
                break;
            case "radio" when input.IsConnected && pre is PreActivation.RadioChecked { WasChecked: false }:
                FireInputAndChange(input, EventDispatch.Direct);
                break;
            case "submit" or "image":
                if (HtmlFormControls.FormOwner(input) is { } form)
                {
                    if (type == "image" && activation is MouseEvent { ImageButtonPoint: { } point })
                    {
                        input.FormState.ImageCoordinates = point;
                    }

                    Submit(form, input, submittedFromSubmitMethod: false, activation.IsTrusted);
                }

                break;
            case "reset":
                ResetFormOwner(input);
                break;
            default:
                if (HtmlInputTypes.ShowsPickerOnClick(type) && input.OwnerDocument is { } document)
                {
                    document.ConsumePickerActivation?.Invoke(document);
                }

                break;
        }
    }

    private static void ActivateButton(Element button, bool userInvolved)
    {
        if (HtmlFormControls.IsActuallyDisabled(button))
        {
            return;
        }

        switch (HtmlFormControls.InputType(button))
        {
            case "reset":
                ResetFormOwner(button);
                break;
            case "button":
                break;
            default:
                SubmitFormOwner(button, userInvolved);
                break;
        }
    }

    internal static void FireInputAndChange(Element input, Action<EventTarget, Event> dispatch)
    {
        HtmlFormControls.SetUserValidityOf(input, value: true);
        dispatch(input, InputEvent());
        dispatch(input, ChangeEvent());
    }

    internal static Event InputEvent() => new("input", new EventInit(Bubbles: true, Composed: true)) { IsTrusted = true };

    /// <summary>[HTML] <c>change</c>, which bubbles but is not composed.</summary>
    internal static Event ChangeEvent() => new("change", new EventInit(Bubbles: true)) { IsTrusted = true };

    private static void SubmitFormOwner(Element submitter, bool userInvolved)
    {
        if (HtmlFormControls.FormOwner(submitter) is { } form)
        {
            Submit(form, submitter, submittedFromSubmitMethod: false, userInvolved);
        }
    }

    /// <summary>
    /// [HTML] §4.10.22.3 form submission. <paramref name="submitter"/> is a submit button or the form itself.
    /// Unless <paramref name="submittedFromSubmitMethod"/> is set, controls are validated and a cancelable
    /// SubmitEvent fires first. A form that is not connected cannot navigate. <paramref name="userInvolved"/> is
    /// true when a trusted event caused the submission.
    /// </summary>
    public static void Submit(Element form, Element submitter, bool submittedFromSubmitMethod, bool userInvolved)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(submitter);
        if (!CanSubmit(form) || form.FormStateIfAny?.ConstructingEntryList == true)
        {
            return;
        }

        // Step 4: a sandbox without allow-forms stops the submission before the submit event.
        if (form.OwnerDocument?.ActiveSandboxingFlags.Has(SandboxingFlag.Forms) == true)
        {
            return;
        }

        if (!submittedFromSubmitMethod)
        {
            // submit() bypasses this guard. A nested requestSubmit() does not.
            if (form.FormState.FiringSubmissionEvents)
            {
                return;
            }

            form.FormState.FiringSubmissionEvents = true;
            try
            {
                HtmlFormControls.SetUserValidity(form, value: true);
                var noValidate = submitter.HasAttribute("formnovalidate") || form.HasAttribute("novalidate");
                if (!noValidate && HtmlFormControls.StaticallyValidate(form).Count > 0)
                {
                    return;
                }

                var submit = new SubmitEvent("submit", new EventInit(Bubbles: true, Cancelable: true))
                {
                    Submitter = ReferenceEquals(submitter, form) ? null : submitter,
                    IsTrusted = true,
                };
                if (!form.DispatchEvent(submit) || !CanSubmit(form))
                {
                    return;
                }
            }
            finally
            {
                form.FormState.FiringSubmissionEvents = false;
            }
        }

        // formdata listeners may change the destination or the method, or
        // disconnect the form before the navigation is planned.
        var data = HtmlFormControls.PrepareSubmission(form, submitter, submittedFromSubmitMethod);
        if (data is null || !CanSubmit(form) || HtmlDialog.SubmitToDialog(form, submitter))
        {
            return;
        }

        HtmlFormControls.RecordAutocompleteSubmission(form);
        if (form.OwnerDocument is { } document && FormSubmissionHandlers.TryGetValue(document, out var handler))
        {
            var previous = form.FormState.Submission;
            form.FormState.Submission = data;
            try
            {
                handler(form, submitter, userInvolved);
            }
            finally
            {
                form.FormState.Submission = previous;
            }
        }
    }

    private static bool CanSubmit(Element form) => form.IsConnected && form.OwnerDocument is { WindowDiscarded: false };

    private static void ResetFormOwner(Element control)
    {
        if (HtmlFormControls.FormOwner(control) is { IsConnected: true } form)
        {
            ResetCore(form);
        }
    }

    /// <summary>[HTML] §4.10.21.4 resetting a form: fires a cancelable reset event, then resets each control.</summary>
    public static void Reset(Element form)
    {
        ArgumentNullException.ThrowIfNull(form);
        // The reset() IDL method has CEReactions. Button activation leaves
        // custom element callbacks on the agent's backup queue.
        using var reactions = new CustomElementReactionScope(form);
        ResetCore(form);
    }

    private static void ResetCore(Element form)
    {
        if (form.DispatchEvent(new Event("reset", new EventInit(Bubbles: true, Cancelable: true)) { IsTrusted = true }))
        {
            HtmlFormControls.ResetControlValues(form);
        }
    }

    internal static void FollowHyperlink(Element anchor, MouseEvent click)
    {
        if (!anchor.IsConnected || anchor.OwnerDocument is not { } document
            || anchor.GetAttribute("href") is not { } href)
        {
            return;
        }

        if (click.IsTrusted && (click.Button == 1 || click.CtrlKey || click.MetaKey)
            && document.OpenBackgroundLink is { } open)
        {
            open(anchor, href);
        }
        else if (click.Type == "click")
        {
            GetHyperlinkHandler(document)?.Invoke(anchor, href, click.IsTrusted);
        }
    }

    // [HTML] A label does nothing for clicks on its interactive content or on its labeled control; otherwise it
    // runs the control's activation through a synthetic click.
    private static void ActivateLabel(Element label, Event @event)
    {
        var target = @event.Target switch
        {
            Element element => element,
            Node node => node.ParentElement,
            _ => null,
        };
        for (var e = target; e is not null && !ReferenceEquals(e, label); e = e.ParentElement)
        {
            if (IsInteractiveContent(e))
            {
                return;
            }
        }

        if (LabeledControl(label) is not { } control)
        {
            return;
        }

        for (var e = target; e is not null; e = e.ParentElement)
        {
            if (ReferenceEquals(e, control))
            {
                return;
            }
        }

        // Like Chrome and Firefox, a user's click on a label focuses its control before the control gets a click
        // that is as trusted as the label's.
        if (@event.IsTrusted)
        {
            HtmlFocus.FocusFromUser(control, FocusTrigger.Pointer, EventDispatch.Direct);
        }

        FireSyntheticClick(control, @event.IsTrusted, EventDispatch.Direct, @event as MouseEvent);
    }

    private static Element? LabeledControl(Element label) => HtmlFormControls.LabeledControl(label);

    private static bool IsInteractiveContent(Element element) => element.LocalName switch
    {
        "a" => element.HasAttribute("href"),
        "audio" or "video" => element.HasAttribute("controls"),
        "img" => element.HasAttribute("usemap"),
        "input" => HtmlFormControls.InputType(element) != "hidden",
        "button" or "details" or "embed" or "iframe" or "label" or "select" or "textarea" => true,
        _ => false,
    };

    // [HTML] Only the first summary child of a details element toggles it.
    private static void ActivateSummary(Element summary, Event activation)
    {
        if (!ReflectedAttributes.IsSummaryForParentDetails(summary) || summary.ParentElement is not { } details)
        {
            return;
        }

        var target = activation.Target as Node;
        for (var node = target; node is not null && node != summary; node = node.ParentNode)
        {
            if (node is Element element && IsInteractiveContent(element))
            {
                return;
            }
        }
        details.ToggleAttribute("open", !details.HasAttribute("open"));
    }
}

/// <summary>State saved by legacy-pre-activation behavior for the canceled-activation and activation steps.</summary>
internal abstract record PreActivation
{
    private PreActivation()
    {
    }

    internal sealed record None : PreActivation
    {
        public static readonly None Instance = new();
    }

    internal sealed record CheckboxToggled(bool WasChecked, bool WasIndeterminate) : PreActivation;

    internal sealed record RadioChecked(bool WasChecked, Element? PreviouslyChecked) : PreActivation;
}
