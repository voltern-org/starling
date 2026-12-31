// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Layout.Box;

namespace Starling.Engine;

public sealed partial class PageSession
{
    private (LaidOutPage Page, Element Element, bool Rendered)? _focusRendered;

    public Task<PageState> FocusAsync(string selector, CancellationToken ct = default)
        => StateAsync(() =>
        {
            _input.Focus(First(selector), FocusTrigger.Keyboard);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Types <paramref name="text"/> one character at a time, a surrogate pair counting as one. Each character is
    /// a <see cref="PressKeyAsync"/>, with Shift held where a US keyboard needs it. Empty text fires nothing.
    /// </summary>
    /// <exception cref="NoTextControlFocusedException">
    /// A character found no focused text control or editing host taking input, or the text is empty and none has focus. The key events of
    /// every character have fired by then.
    /// </exception>
    public Task<PageState> TypeTextAsync(string text, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(text);
            var document = HtmlFocus.FocusedDocument(RequirePage().Document);
            var missing = text.Length == 0 ? NoTextControl(document, document.FocusedElement) : null;
            for (var index = 0; index < text.Length;)
            {
                var length = char.IsSurrogatePair(text, index) ? 2 : 1;
                var character = text.Substring(index, length);
                index += length;
                var shift = KeyboardKeys.Physical(character).Shifted ? EventModifiers.Shift : EventModifiers.None;
                var receiver = _input.PressKey(character, shift);
                missing ??= NoTextControl(document, receiver);
            }

            // Key handlers may have changed the page, so lay out before reporting the failure.
            RelayoutIfNeeded();
            return missing is null ? State() : throw missing;
        }, ct);

    /// <summary>
    /// Presses and releases <paramref name="key"/>, a UI Events <c>key</c> value such as <c>a</c>, <c>Enter</c> or
    /// <c>ArrowLeft</c>, with the given modifiers held. <c>keydown</c> and <c>keyup</c> target the focused element,
    /// or the body when none has focus. They carry the <c>code</c>, <c>keyCode</c> and <c>location</c> of the US
    /// keyboard key. Unless the page cancels them, the key runs the browser default actions that
    /// <see cref="HtmlKeyboard"/> lists. Control or Meta with C, X or V copies, cuts or pastes through
    /// <see cref="Clipboard"/>. Without Control, Alt or Meta, a key that no default used scrolls: the arrows by 40
    /// CSS pixels, PageUp, PageDown, Space and Shift+Space by 87.5% of the scrollport, and Home and End to the
    /// start and end. It scrolls the innermost scroll container around the focused element that can move that
    /// way, then the page, as <see cref="ScrollAsync"/> chains a wheel delta. The <c>scroll</c> events fire on the
    /// next <see cref="AdvanceAsync"/>. A navigation the key starts, such as Enter on a focused link, has committed
    /// its document when the call returns.
    /// </summary>
    public Task<PageState> PressKeyAsync(string key, bool shift = false, bool ctrl = false,
        bool alt = false, bool meta = false, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            _ = _input.PressKey(key, Modifiers(shift, ctrl, alt, meta));
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>Presses a key and keeps it down. Pass <paramref name="repeat"/> for an auto-repeat.
    /// Call <see cref="KeyUpAsync"/> to release it.</summary>
    public Task<PageState> KeyDownAsync(string key, bool shift = false, bool ctrl = false,
        bool alt = false, bool meta = false, bool repeat = false, CancellationToken ct = default)
        => StateAsync(() =>
        {
            _ = _input.KeyDown(key, Modifiers(shift, ctrl, alt, meta), repeat);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>Releases a key at the current focus. A Space release can activate a pressed control.</summary>
    public Task<PageState> KeyUpAsync(string key, bool shift = false, bool ctrl = false,
        bool alt = false, bool meta = false, CancellationToken ct = default)
        => StateAsync(() =>
        {
            _input.KeyUp(key, Modifiers(shift, ctrl, alt, meta));
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>The session's clipboard, which copy, cut, paste and <c>navigator.clipboard</c> use. It lives in
    /// memory and is never the operating system clipboard. A host may seed or read it.</summary>
    public SessionClipboard Clipboard => _engine.Clipboard;

    private static NoTextControlFocusedException? NoTextControl(Document document, Element? focused) => focused switch
    {
        _ when Starling.Dom.Editing.EditingHost.ForInput(document) is not null => null,
        null => new NoTextControlFocusedException("No element is focused."),
        _ when HtmlFormControls.IsTextControl(focused) => null,
        _ => new NoTextControlFocusedException("The focused element is not a text control."),
    };

    // [HTML] "update the rendering": a focused element that is no longer focusable or rendered loses focus.
    private void FixUpFocus()
    {
        _input.FixUpPicker();
        var page = RequirePage();
        if (page.Document.FocusedElement is not { } focused)
        {
            return;
        }

        // Only a relayout, which replaces the page, can change whether the element has a box.
        if (_focusRendered is not { } known || !ReferenceEquals(known.Page, page) || !ReferenceEquals(known.Element, focused))
        {
            _focusRendered = known = (page, focused, HasBox(page.Root, focused));
        }

        _input.FixUpFocus(known.Rendered);

        static bool HasBox(Box box, Element element)
        {
            if (ReferenceEquals(box.Element, element))
            {
                return true;
            }

            foreach (var child in box.Children)
            {
                if (HasBox(child, element))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void Dispatch(EventTarget target, Event evt) => _input.Dispatch(target, evt);

    // xName and yName name the caller's arguments that hold the coordinates.
    private static void ValidatePoint(double x, double y, string xName, string yName)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(xName, x, "Coordinates must be finite.");
        }

        if (!double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(yName, y, "Coordinates must be finite.");
        }
    }
}
