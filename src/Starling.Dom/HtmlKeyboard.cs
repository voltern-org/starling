// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Dom.Editing;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>
/// The default actions of user key presses. A host dispatches each trusted <c>keydown</c> and <c>keyup</c> from
/// <see cref="KeyboardKeys.Create(string, string, EventModifiers, EventTarget)"/> at <see cref="KeyTarget"/>,
/// then passes the target and event here. The
/// defaults fire <c>keypress</c>, edit and move the caret in text controls, run Tab focus navigation, activate
/// elements on Enter and Space, submit forms implicitly, send Escape close requests and run Alt+Shift access
/// keys, as Chrome and Firefox both do. A key that none of them uses is left to the host, which scrolls with it.
/// </summary>
public static class HtmlKeyboard
{
    /// <summary>[UI Events] the target of a key event: the focused element, else the body, else the
    /// document.</summary>
    public static EventTarget KeyTarget(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.FocusedElement ?? document.Body ?? (EventTarget)document;
    }

    /// <summary>Runs the default action of <paramref name="keydown"/> after the host dispatched it at
    /// <paramref name="target"/>. A cancelled event runs none. <paramref name="caretLayout"/> lays out the
    /// page for caret moves by line in an editing host or a textarea, and is called only for them.
    /// <paramref name="dispatch"/> fires every event the defaults cause, such as <c>keypress</c>, input, focus,
    /// <c>change</c> and <c>click</c>. Returns false when the event was not cancelled and no default action here
    /// used the key, so the host may run its own, such as scrolling.</summary>
    public static bool KeyDown(Document document, EventTarget target, KeyboardEvent keydown, Func<ICaretLayout?> caretLayout,
        Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(keydown);
        ArgumentNullException.ThrowIfNull(caretLayout);
        ArgumentNullException.ThrowIfNull(dispatch);
        var key = keydown.Key;
        if (key == " " && !keydown.Repeat)
        {
            document.SpacePressed = null;
        }

        var command = keydown.CtrlKey || keydown.AltKey || keydown.MetaKey;
        if (!command && key is not ("Control" or "Alt" or "Meta" or "AltGraph"))
        {
            HtmlFocus.NoteKeyboardInput(document);
        }

        if (key == "Escape" && HtmlFullscreen.HandleEscape(document, keydown))
        {
            return true;
        }
        if (keydown.DefaultPrevented)
        {
            return true;
        }

        var element = target as Element;
        switch (key)
        {
            case "Escape":
                using (new CustomElementReactionScope(document))
                {
                    return HtmlCloseWatcher.Process(document, dispatch);
                }
            case "Tab" when !command:
                // A pointer press on a label may be active without focusing its control.
                document.PointerPressed = null;
                document.SpacePressed = null;
                HtmlFocus.NavigateSequentially(document, backward: keydown.ShiftKey, dispatch);
                return true;
        }

        if (keydown.AltKey && keydown.ShiftKey && !keydown.CtrlKey && !keydown.MetaKey && KeyboardKeys.IsCharacter(key))
        {
            HtmlAccessKeys.Trigger(document, key, dispatch);
            return true;
        }

        if (element is not null && HtmlControlKeys.OpensPicker(element, keydown))
        {
            HtmlSelectPicker.Show(element);
            return true;
        }

        if (element is not null && !command && HtmlControlKeys.Run(element, key, dispatch))
        {
            return true;
        }

        if (element is not null && HtmlFormControls.IsTextControl(element) && RunTextControlKey(element, keydown, command, caretLayout, dispatch))
        {
            return true;
        }

        if (EditingHost.ForInput(document) is { } host && RunEditingHostKey(document, host, keydown, caretLayout, dispatch))
        {
            return true;
        }

        if (command)
        {
            return false;
        }

        if (key == "Enter" && element is { LocalName: "a" or "area" } link && link.HasAttribute("href"))
        {
            HtmlActivation.ClickFromUser(link, dispatch);
            return true;
        }

        var pressed = false;
        if (key == " " && element is not null && IsButtonLike(element)
            && ReferenceEquals(document.FocusedElement, element) && !HtmlFormControls.IsActuallyDisabled(element))
        {
            document.SpacePressed = element;
            pressed = true;
        }

        var typed = (key == "Enter" || KeyboardKeys.IsCharacter(key)) && KeyPress(document, keydown, dispatch);
        return pressed || typed || KeepsNavigationKey(document, element, key);
    }

    // The navigation keys that a focused element keeps from scrolling the page, even where the engine has no action
    // for them, because browsers use them there: to move an editing host's caret, a select's choice and a date or
    // time input's fields, to activate a file or color input, and to play, seek and set the volume of media with
    // controls. A focused frame is not in the list: keys do not reach its document, so they scroll the page as the
    // wheel over a frame does.
    private static bool KeepsNavigationKey(Document document, Element? element, string key)
    {
        var arrow = key is "ArrowUp" or "ArrowDown" or "ArrowLeft" or "ArrowRight";
        var navigation = arrow || key is "PageUp" or "PageDown" or "Home" or "End" or " ";
        if (!navigation)
        {
            return false;
        }

        if (EditingHost.ForInput(document) is not null)
        {
            return true;
        }

        if (element is not { Namespace: Element.HtmlNamespace })
        {
            return false;
        }

        return element.LocalName switch
        {
            "select" => true,
            "input" => HtmlFormControls.InputType(element) switch
            {
                "date" or "time" or "month" or "week" or "datetime-local" => true,
                "file" or "color" => key == " ",
                _ => false,
            },
            "video" or "audio" => element.HasAttribute("controls") && (arrow || key == " "),
            _ => false,
        };
    }

    /// <summary>Runs the default action of <paramref name="keyup"/> after the host dispatched it at
    /// <paramref name="target"/>: Space released at the button, checkbox, radio button or summary that its
    /// uncancelled <c>keydown</c> pressed clicks it, through <paramref name="dispatch"/>.</summary>
    public static void KeyUp(Document document, EventTarget target, KeyboardEvent keyup, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(keyup);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (keyup.Key == "Escape")
        {
            HtmlFullscreen.HandleEscape(document, keyup);
            return;
        }
        if (keyup.Key != " " || document.SpacePressed is not { } pressed)
        {
            return;
        }

        document.SpacePressed = null;
        if (!keyup.DefaultPrevented && ReferenceEquals(target, pressed))
        {
            HtmlActivation.ClickFromUser(pressed, dispatch);
        }
    }

    // Editing and caret keys of a focused text control. Returns true when the key needs no further default.
    // The engine has no platform, so word keys follow the modifier: Control moves and deletes as on Windows
    // and Linux, and Alt as on macOS.
    private static bool RunTextControlKey(Element control, KeyboardEvent keydown, bool command, Func<ICaretLayout?> caretLayout,
        Action<EventTarget, Event> dispatch)
    {
        if ((keydown.CtrlKey || keydown.MetaKey) && !keydown.AltKey && keydown.Key is "a" or "A")
        {
            var all = HtmlTextEditing.EditState(control).SelectAll();
            HtmlFormControls.SetSelectionRange(control, all.Start, all.End, "none");
            return true;
        }

        // Control or Meta with Z undoes; with Shift+Z, or Control+Y, redoes.
        if ((keydown.CtrlKey || keydown.MetaKey) && !keydown.AltKey && (keydown.Key is "z" or "Z" || (keydown.CtrlKey && keydown.Key is "y" or "Y"))
            && control.OwnerDocument is { } document)
        {
            document.Editor.StepHistoryFromUser(control, undo: keydown.Key is "z" or "Z" && !keydown.ShiftKey, dispatch);
            return true;
        }

        var extend = keydown.ShiftKey;
        var ctrl = keydown.CtrlKey && !keydown.AltKey && !keydown.MetaKey;
        var alt = keydown.AltKey && !keydown.CtrlKey && !keydown.MetaKey;
        if (ctrl || alt)
        {
            switch (keydown.Key)
            {
                case "ArrowLeft":
                    HtmlTextEditing.MoveCaret(control, CaretMove.WordStartBackward, extend);
                    return true;
                case "ArrowRight":
                    HtmlTextEditing.MoveCaret(control, ctrl ? CaretMove.WordStartForward : CaretMove.WordEndForward, extend);
                    return true;
                case "Backspace":
                    HtmlTextEditing.Edit(control, TextEdit.DeleteWordBackward, string.Empty, EditOrigin.User, dispatch);
                    return true;
                case "Delete":
                    HtmlTextEditing.Edit(control, ctrl ? TextEdit.DeleteWordForward : TextEdit.DeleteWordForwardToEnd, string.Empty, EditOrigin.User, dispatch);
                    return true;
            }
        }

        if (command)
        {
            return false;
        }

        switch (keydown.Key)
        {
            case "ArrowUp" or "ArrowDown" or "PageUp" or "PageDown":
                HtmlTextEditing.MoveCaretVertically(control, forward: keydown.Key is "ArrowDown" or "PageDown",
                    page: keydown.Key is "PageUp" or "PageDown", extend, TextControlView(control, caretLayout));
                return true;
            case "Backspace":
                HtmlTextEditing.Edit(control, TextEdit.DeleteContentBackward, string.Empty, EditOrigin.User, dispatch);
                return true;
            case "Delete":
                HtmlTextEditing.Edit(control, TextEdit.DeleteContentForward, string.Empty, EditOrigin.User, dispatch);
                return true;
            case "ArrowLeft":
                HtmlTextEditing.MoveCaret(control, CaretMove.Left, extend);
                return true;
            case "ArrowRight":
                HtmlTextEditing.MoveCaret(control, CaretMove.Right, extend);
                return true;
            case "Home":
                HtmlTextEditing.MoveCaretToLineEdge(control, end: false, extend, TextControlView(control, caretLayout));
                return true;
            case "End":
                HtmlTextEditing.MoveCaretToLineEdge(control, end: true, extend, TextControlView(control, caretLayout));
                return true;
            default:
                return false;
        }
    }

    // Only a textarea has more than one line to move between.
    private static TextControlView? TextControlView(Element control, Func<ICaretLayout?> caretLayout)
        => control.LocalName == "textarea" ? caretLayout()?.GetTextControlView(control) : null;

    // Caret, deletion and shortcut keys of an editing host. Typed characters and Enter wait for keypress.
    // Returns true when the key needs no further default.
    private static bool RunEditingHostKey(Document document, Element host, KeyboardEvent keydown, Func<ICaretLayout?> caretLayout,
        Action<EventTarget, Event> dispatch)
    {
        var meaning = EditingKey.Interpret(keydown.Key, keydown.ShiftKey, keydown.CtrlKey, keydown.AltKey, keydown.MetaKey);
        if (meaning is null or EditingKey.Edit { Action: EditAction.InsertText or EditAction.InsertParagraph or EditAction.InsertLineBreak })
        {
            return false;
        }

        var layout = meaning is EditingKey.Move { Granularity: CaretGranularity.Line or CaretGranularity.LineBoundary } ? caretLayout() : null;
        document.Editor.HandleKey(host, meaning, layout, dispatch);
        return true;
    }

    // [UI Events] keypress follows an uncancelled keydown of a character key or Enter, at the element focused
    // now, since a keydown listener may have moved focus. Returns false when the keypress was not cancelled and
    // nothing took its text.
    private static bool KeyPress(Document document, KeyboardEvent keydown, Action<EventTarget, Event> dispatch)
    {
        var target = KeyTarget(document);
        var keypress = KeyboardKeys.Create("keypress", keydown.Key, keydown.Modifiers, keydown.View, keydown.Repeat);
        dispatch(target, keypress);
        if (keypress.DefaultPrevented)
        {
            return true;
        }

        if (KeyTarget(document) is not Element focused)
        {
            return false;
        }

        if (EditingHost.ForInput(document) is { } host)
        {
            EditAction action = keydown.Key != "Enter" ? new EditAction.InsertText(keydown.Key)
                : keydown.ShiftKey ? new EditAction.InsertLineBreak()
                : new EditAction.InsertParagraph();
            document.Editor.Perform(host, action, EditOrigin.User, dispatch);
            return true;
        }

        if (keydown.Key != "Enter")
        {
            HtmlTextEditing.Edit(focused, TextEdit.InsertText, keydown.Key, EditOrigin.User, dispatch);
            return HtmlFormControls.IsTextControl(focused);
        }

        if (focused.LocalName == "textarea")
        {
            HtmlTextEditing.Edit(focused, TextEdit.InsertLineBreak, "\n", EditOrigin.User, dispatch);
        }
        else if (focused.LocalName == "input")
        {
            switch (HtmlInputTypes.OnEnter(focused))
            {
                case HtmlInputTypes.EnterAction.Field:
                    HtmlTextEditing.CommitChange(focused, dispatch);
                    SubmitImplicitly(focused, dispatch);
                    break;
                case HtmlInputTypes.EnterAction.DefaultButton:
                    SubmitImplicitly(focused, dispatch);
                    break;
                case HtmlInputTypes.EnterAction.Activate:
                    HtmlActivation.ClickFromUser(focused, dispatch);
                    break;
            }
        }
        else if (IsButtonLike(focused))
        {
            HtmlActivation.ClickFromUser(focused, dispatch);
        }

        return true;
    }

    private static bool IsButtonLike(Element element) => element.LocalName switch
    {
        "button" or "summary" => true,
        "input" => HtmlFormControls.InputType(element) is "submit" or "reset" or "button" or "image" or "checkbox" or "radio",
        _ => false,
    };

    /// <summary>[HTML] §4.10.22.2 implicit submission from a field of a form.</summary>
    private static void SubmitImplicitly(Element field, Action<EventTarget, Event> dispatch)
    {
        if (HtmlFormControls.FormOwner(field) is not { } form)
        {
            return;
        }

        Element? singleField = null;
        var multipleFields = false;
        foreach (var control in HtmlFormControls.FormControls(form))
        {
            if (HtmlFormControls.IsSubmitButton(control))
            {
                // The default button: its click submits, and a disabled one blocks implicit submission.
                if (!HtmlFormControls.IsActuallyDisabled(control))
                {
                    HtmlActivation.ClickFromUser(control, dispatch);
                }

                return;
            }

            if (control.LocalName == "input" && HtmlInputTypes.OnEnter(control) == HtmlInputTypes.EnterAction.Field)
            {
                multipleFields |= singleField is not null;
                singleField = control;
            }
        }

        if (!multipleFields && ReferenceEquals(singleField, field))
        {
            HtmlActivation.Submit(form, form, submittedFromSubmitMethod: false, userInvolved: true);
        }
    }

}
