// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;

namespace Starling.Engine;

public sealed partial class PageInput
{
    private enum Gesture
    {
        Tap = 0,
        Prevented,
        Drag,
        Panning,
    }

    private sealed class Contact(Element target, PointerInput start)
    {
        public Element Target { get; } = target;
        public PointerInput Last { get; set; } = start;
        public Gesture Gesture { get; set; }
    }

    private Contact? _contact;

    /// <summary>Starts one direct contact in place of the mouse. A new contact cancels an unfinished one.</summary>
    public void StartTouch(PointerInput pointer)
    {
        Leave();
        var document = _page().Document;
        if (OutsideInert(InPageDocument(_hitTest(pointer.X, pointer.Y))) is not { } target)
        {
            return;
        }

        var contact = _contact = new Contact(target, pointer);
        ChangeHover(pointer.X, pointer.Y, target);
        ActiveElement = target;
        HtmlFocus.NotePointerInput(document);
        _heldButtons = 1;
        document.PointerCapture.SetButtonsActive(true);
        if (target.IsConnected)
        {
            target.SetPointerCapture(PointerEvent.MousePointerId);
        }

        Dispatch(target, PointerOf(target, pointer, "pointerdown", 0, 1, BoundaryInit, null, 0, NoMovement));
        if (DispatchTouch(target, pointer, "touchstart"))
        {
            contact.Gesture = Gesture.Prevented;
        }
    }

    /// <summary>Touch events stay on the original target even when pointer capture changes.</summary>
    public void MoveTouch(PointerInput pointer)
    {
        if (_contact is not { } contact || (contact.Last.X, contact.Last.Y) == (pointer.X, pointer.Y))
        {
            return;
        }

        var movement = (X: pointer.X - contact.Last.X, Y: pointer.Y - contact.Last.Y);
        contact.Last = pointer;
        if (contact.Gesture != Gesture.Panning)
        {
            ProcessPendingPointerCapture();
            var target = _page().Document.PointerCapture.CaptureTarget ?? InPageDocument(_hitTest(pointer.X, pointer.Y));
            if (target is not null)
            {
                DispatchPointerMove(target, pointer, -1, movement, mouse: false);
            }
        }

        var prevented = DispatchTouch(contact.Target, pointer, "touchmove");
        if (contact.Gesture == Gesture.Prevented || (contact.Gesture != Gesture.Panning && prevented))
        {
            contact.Gesture = Gesture.Prevented;
            return;
        }

        var page = _laidOut();
        var store = page.ScrollState;
        var before = store.OffsetVersion;
        ScrollChain.Scroll(store, BoxOfNearest(page, contact.Target), -movement.X, -movement.Y);
        if (contact.Gesture != Gesture.Panning)
        {
            // Pointer Events: once the browser takes over panning, only the touch stream continues.
            contact.Gesture = before == store.OffsetVersion ? Gesture.Drag : Gesture.Panning;
            if (contact.Gesture == Gesture.Panning)
            {
                FinishTouchPointer(contact, pointer, cancelled: true);
            }
        }
    }

    /// <summary>Returns the activation click for an uncancelled tap, otherwise null.</summary>
    public PointerEvent? EndTouch(PointerInput pointer)
    {
        MoveTouch(pointer);
        return _contact is { } contact ? FinishTouch(contact, pointer, cancelled: false) : null;
    }

    private Element FinishTouchPointer(Contact contact, PointerInput pointer, bool cancelled)
    {
        var document = _page().Document;
        var capture = document.PointerCapture;
        ProcessPendingPointerCapture();
        var target = capture.CaptureTarget ?? InPageDocument(_hitTest(pointer.X, pointer.Y)) ?? contact.Target;
        _heldButtons = 0;
        ActiveElement = null;
        var up = cancelled
            ? PointerOf(target, pointer, "pointercancel", -1, 0, new EventInit(Bubbles: true, Composed: true), null, 0, NoMovement)
            : PointerOf(target, pointer, "pointerup", 0, 0, BoundaryInit, null, 0, NoMovement);
        Dispatch(target, up);
        capture.SetButtonsActive(false);
        capture.ReleaseImplicitly();
        ProcessPendingPointerCapture();
        ChangeHover(pointer.X, pointer.Y, null);
        return target;
    }

    private PointerEvent? FinishTouch(Contact contact, PointerInput pointer, bool cancelled)
    {
        var target = contact.Gesture == Gesture.Panning ? null : FinishTouchPointer(contact, pointer, cancelled);
        var prevented = DispatchTouch(contact.Target, pointer, cancelled ? "touchcancel" : "touchend");
        PointerEvent? click = null;
        if (!cancelled && !prevented && contact.Gesture == Gesture.Tap && target is { IsConnected: true } && !target.HasAttribute("disabled"))
        {
            HtmlFocus.FocusFromPointer(_page().Document, target, Dispatch);
            click = PointerOf(target, pointer, "click", 0, 0, BoundaryInit, null, 1, NoMovement);
            Dispatch(target, click);
        }

        _contact = null;
        return click;
    }

    /// <summary>The element of the page's document that holds <paramref name="element"/>: the element itself, or the
    /// frame element whose document holds it. Touch input stays in the page's document, which pans.</summary>
    internal Element? InPageDocument(Element? element)
    {
        var document = _page().Document;
        for (var depth = 0; element is not null && !ReferenceEquals(element.OwnerDocument, document); depth++)
        {
            element = depth < MaxFrameDepth && element.OwnerDocument is { } owner ? FrameContext.FrameOf(owner) : null;
        }

        return element;
    }

    private bool DispatchTouch(Element target, PointerInput pointer, string type)
    {
        var page = _page();
        var scroll = page.ScrollState.Root;
        var touch = new Touch(PointerEvent.MousePointerId, target)
        {
            ClientX = pointer.X,
            ClientY = pointer.Y,
            ScreenX = pointer.X,
            ScreenY = pointer.Y,
            PageX = pointer.X + scroll.OffsetX,
            PageY = pointer.Y + scroll.OffsetY,
        };
        var changed = new TouchList([touch]);
        var active = type is "touchstart" or "touchmove" ? changed : new TouchList([]);
        var evt = new TouchEvent(type, new EventInit(Bubbles: true, Cancelable: type != "touchcancel", Composed: true))
        {
            View = page.Document.WindowTarget,
            Modifiers = pointer.Modifiers,
            ChangedTouches = changed,
            Touches = active,
            TargetTouches = active,
        };
        Dispatch(target, evt);
        return evt.DefaultPrevented;
    }
}
