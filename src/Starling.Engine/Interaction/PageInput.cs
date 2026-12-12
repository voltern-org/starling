// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Layout.Box;

namespace Starling.Engine;

/// <summary>
/// The mouse and keyboard of one page. Every event these fire is trusted, and it and every event its default
/// actions fire go through the page's script session, which grants user activation and runs the microtask
/// checkpoint after each listener. The mouse is pointer 1 of type <c>mouse</c>. Coordinates are viewport-relative,
/// and screen coordinates equal client coordinates because there is no window chrome.
/// </summary>
public sealed partial class PageInput
{
    // Like the default double-click settings of Windows and GNOME: a press within this many milliseconds of page
    // time and this many CSS pixels on each axis of the last press of the same button extends its click run.
    private const long MultiClickIntervalMs = 500;
    private const double MultiClickSlop = 4;

    private static readonly EventInit BoundaryInit = new(Bubbles: true, Cancelable: true, Composed: true);
    private static readonly (double X, double Y) NoMovement = (0, 0);

    private readonly Func<LaidOutPage> _page;
    private readonly Func<double, double, Element?> _hitTest;
    private readonly Func<Box, ComputedStyle?> _paintStyle;
    private readonly Func<LaidOutPage> _laidOut;
    private readonly Func<long> _pageTimeMs;
    private readonly Action<Element?> _hoverChanged;
    private readonly Func<Element, double> _controlScrollX;
    private readonly SessionClipboard _clipboard;
    private readonly Dictionary<MouseButton, Element> _pressTargets = [];
    private ushort _heldButtons;

    // [Pointer Events] the PREVENT MOUSE EVENT flag: a cancelled pointerdown
    // suppresses mousedown, mousemove and mouseup until the last button is released.
    private bool _preventMouseEvents;

    /// <summary>The last viewport point of the mouse, or null outside the page.</summary>
    public (double X, double Y)? MousePosition => _pointerPosition;

    private (double X, double Y)? _pointerPosition;
    private ClickRun? _clickRun;

    private readonly record struct ClickRun(MouseButton Button, double X, double Y, long TimeMs, int Count);

    /// <summary>Creates the input of the page that <paramref name="page"/> returns.</summary>
    /// <param name="page">The page as it is laid out now.</param>
    /// <param name="hitTest">The element under a viewport point, or null.</param>
    /// <param name="paintStyle">The style each box paints with now, which places the overlay scrollbars that a
    /// primary press drags or pages instead of reaching the page.</param>
    /// <param name="laidOut">The page laid out again to match its document, for hit tests after listeners ran and
    /// for caret geometry.</param>
    /// <param name="pageTimeMs">The page's time in milliseconds, which times click runs.</param>
    /// <param name="hoverChanged">Called with the element the pointer entered, after its boundary events and
    /// before the move that entered it.</param>
    /// <param name="controlScrollX">How far the last frame scrolled a text control's value to the left, in CSS
    /// pixels.</param>
    /// <param name="clipboard">The clipboard that copy, cut and paste keys use.</param>
    public PageInput(Func<LaidOutPage> page, Func<double, double, Element?> hitTest,
        Func<Box, ComputedStyle?> paintStyle, Func<LaidOutPage> laidOut,
        Func<long> pageTimeMs, Action<Element?> hoverChanged, Func<Element, double> controlScrollX,
        SessionClipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(hitTest);
        ArgumentNullException.ThrowIfNull(paintStyle);
        ArgumentNullException.ThrowIfNull(laidOut);
        ArgumentNullException.ThrowIfNull(pageTimeMs);
        ArgumentNullException.ThrowIfNull(hoverChanged);
        ArgumentNullException.ThrowIfNull(controlScrollX);
        ArgumentNullException.ThrowIfNull(clipboard);
        _page = page;

        // The picker covers the page under it.
        _hitTest = (x, y) => Picker() is { } picker && picker.Contains(x, y) ? null : hitTest(x, y);
        _paintStyle = paintStyle;
        _laidOut = laidOut;
        _pageTimeMs = pageTimeMs;
        _hoverChanged = hoverChanged;
        _controlScrollX = controlScrollX;
        _clipboard = clipboard;
    }

    /// <summary>The element under the pointer, or null.</summary>
    public Element? Hovered { get; private set; }

    // The flat-tree ancestors of Hovered when it was hovered, nearest first, to find where a removed one sat.
    private List<Element> _hoveredAncestors = [];

    /// <summary>[HTML] The element being actively pointed at: the target of a primary press until its release, or
    /// null.</summary>
    public Element? ActiveElement { get; private set; }

    /// <summary>The buttons held now, as the DOM <c>MouseEvent.buttons</c> value.</summary>
    public ushort HeldButtons => _heldButtons;

    /// <summary>Dispatches <paramref name="evt"/> as trusted user input through the page's script session, or
    /// straight to the target on a page without scripting.</summary>
    public void Dispatch(EventTarget target, Event evt)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evt);
        evt.IsTrusted = true;
        if (_page().Scripting is { } scripting)
        {
            scripting.DispatchEvent(target, evt);
        }
        else
        {
            target.DispatchEvent(evt);
        }
    }

    /// <summary>Forgets the pointer state of the outgoing page.</summary>
    public void Reset()
    {
        _pressTargets.Clear();
        _contact = null;
        _pointerPosition = null;
        _clickRun = null;
        ActiveElement = null;
        Hovered = null;
        _hoveredAncestors = [];
        _drag = null;
        _scrollbarGesture = null;
        _pickerPress = PickerPress.None;
        _typeAhead = null;
        _listBoxAnchor = null;
    }

    /// <summary>Moves focus to <paramref name="target"/> as the user's keyboard or pointer would.</summary>
    public void Focus(Element target, FocusTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(target);
        HtmlFocus.FocusFromUser(target, trigger, Dispatch);
    }

    /// <summary>The focus fixup of "update the rendering". <paramref name="focusedElementIsRendered"/> is whether
    /// the layout has a box for the focused element.</summary>
    public void FixUpFocus(bool focusedElementIsRendered)
        => HtmlFocus.FixUp(_page().Document, focusedElementIsRendered, Dispatch);

    /// <summary>A trusted click that no pointing device caused, as keyboard activation fires. Returns it, or null
    /// when a disabled control left it unfired.</summary>
    public PointerEvent? Activate(Element target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return HtmlActivation.ClickFromUser(target, Dispatch);
    }

    /// <summary>Moves the pointer. Boundary events (<c>over</c>, <c>out</c>, <c>enter</c>, <c>leave</c>) fire when
    /// the element under it changes, then <c>pointermove</c> and <c>mousemove</c>, whose <c>movementX</c> and
    /// <c>movementY</c> hold the distance from the previous move.</summary>
    public void Move(PointerInput pointer)
    {
        if (MoveScrollbar(pointer))
        {
            return;
        }

        var previous = _pointerPosition;
        _pointerPosition = (pointer.X, pointer.Y);
        ProcessPendingPointerCapture();
        Rehover(pointer.X, pointer.Y);
        if ((_page().Document.PointerCapture.CaptureTarget ?? Hovered) is { } target)
        {
            var movement = previous is { } from ? (pointer.X - from.X, pointer.Y - from.Y) : (0d, 0d);
            DispatchPointerMove(target, pointer, button: -1, movement, mouse: true);
        }

        if (Picker() is { } picker)
        {
            HighlightAt(picker, pointer.X, pointer.Y);
        }

        ExtendDrag(pointer.X, pointer.Y);
    }

    /// <summary>Runs <see cref="Rehover"/> at the last pointer position. Returns false when the pointer has not
    /// been on the page or the element under it is unchanged.</summary>
    public bool RehoverAtPointer() => _pointerPosition is { } position && Rehover(position.X, position.Y);

    /// <summary>Hit tests a still pointer again, as after content moved under it, and fires the boundary events
    /// when the element under it changed. Returns true when it changed. Does nothing during a scrollbar drag or
    /// track press.</summary>
    public bool Rehover(double x, double y)
    {
        // A scrollbar gesture holds the pointer, so content that scrolls under it is not entered.
        if (_scrollbarGesture is not null)
        {
            return false;
        }

        return ChangeHover(x, y, _hitTest(x, y));
    }

    /// <summary>Ends an interrupted gesture and fires boundary events when the pointer leaves the viewport.</summary>
    public void Leave()
    {
        if (_contact is { } contact)
        {
            FinishTouch(contact, contact.Last, cancelled: true);
            return;
        }

        CancelPointer();
        if (_pointerPosition is { } at)
        {
            _pointerPosition = null;
            ChangeHover(at.X, at.Y, null);
        }
    }

    private bool ChangeHover(double x, double y, Element? target)
    {
        var previous = Hovered;
        if (target == previous)
        {
            return false;
        }

        // [Pointer Events] a hovered element removed from the document gets no out or leave events and is no
        // relatedTarget. Its nearest ancestor still in the document stands in for it when working out which
        // elements the pointer left and entered, as in Chrome and Firefox.
        var removed = previous is { IsConnected: false };
        var origin = removed ? _hoveredAncestors.Find(static element => element.IsConnected) : previous;
        var related = removed ? null : previous;

        // [Pointer Events] boundary events: each pointer event comes before the matching compatibility mouse
        // event. enter and leave go to every element the pointer entered or left, outermost first for enter.
        var pointer = new PointerInput(x, y, MouseButton.Primary, EventModifiers.None);
        var left = origin is null ? [] : ExclusiveAncestors(origin, target);
        var entered = target is null ? [] : ExclusiveAncestors(target, origin);
        entered.Reverse();
        if (!removed && previous is not null)
        {
            Dispatch(previous, PointerOf(pointer, "pointerout", -1, _heldButtons, BoundaryInit, target, 0, NoMovement));
        }

        foreach (var element in left)
        {
            Dispatch(element, PointerOf(pointer, "pointerleave", -1, _heldButtons, default, target, 0, NoMovement));
        }

        if (_contact is null)
        {
            if (!removed && previous is not null)
            {
                Dispatch(previous, MouseOf(pointer, "mouseout", 0, _heldButtons, BoundaryInit, target, 0, NoMovement));
            }

            foreach (var element in left)
            {
                Dispatch(element, MouseOf(pointer, "mouseleave", 0, _heldButtons, default, target, 0, NoMovement));
            }
        }

        if (target is not null)
        {
            Dispatch(target, PointerOf(pointer, "pointerover", -1, _heldButtons, BoundaryInit, related, 0, NoMovement));
            foreach (var element in entered)
            {
                Dispatch(element, PointerOf(pointer, "pointerenter", -1, _heldButtons, default, related, 0, NoMovement));
            }

            if (_contact is null)
            {
                Dispatch(target, MouseOf(pointer, "mouseover", 0, _heldButtons, BoundaryInit, related, 0, NoMovement));
                foreach (var element in entered)
                {
                    Dispatch(element, MouseOf(pointer, "mouseenter", 0, _heldButtons, default, related, 0, NoMovement));
                }
            }
        }

        Hovered = target;
        _hoveredAncestors = target is null ? [] : ExclusiveAncestors(target, null);
        _hoverChanged(target);
        return true;
    }

    /// <summary>Turns the wheel: the pointer moves to the point if it is elsewhere, then a cancelable
    /// <c>wheel</c> fires at the element under it. Returns true when the page cancelled it, so that nothing
    /// scrolls.</summary>
    public bool Wheel(PointerInput pointer, double deltaX, double deltaY)
    {
        MoveIfElsewhere(pointer);
        if (WheelPicker(pointer.X, pointer.Y, deltaY))
        {
            return true;
        }

        if (OutsideInert(_page().Document, _hitTest(pointer.X, pointer.Y)) is not { } target)
        {
            return false;
        }

        var wheel = new WheelEvent("wheel", BoundaryInit)
        {
            ClientX = pointer.X,
            ClientY = pointer.Y,
            ScreenX = pointer.X,
            ScreenY = pointer.Y,
            Buttons = _heldButtons,
            Modifiers = pointer.Modifiers,
            View = _page().Document.WindowTarget,
            DeltaX = deltaX,
            DeltaY = deltaY,
        };
        Dispatch(target, wheel);
        return wheel.DefaultPrevented;
    }

    /// <summary>Presses and releases the primary button at the pointer's point, moving the pointer there first
    /// when it is elsewhere. Returns the <c>click</c>, or null when none fired.</summary>
    public PointerEvent? Click(PointerInput pointer)
    {
        var primary = pointer with { Button = MouseButton.Primary };
        Press(primary);

        // A mousedown listener can change what is under the pointer.
        _laidOut();
        return Release(primary);
    }

    /// <summary>Presses a button, moving the pointer there first when it is elsewhere: <c>pointerdown</c> and
    /// <c>mousedown</c>, or <c>pointermove</c> and <c>mousedown</c> when another button is already held.
    /// <c>detail</c> counts the presses of a click run. An uncancelled primary press moves focus and selects by the
    /// click count, and a secondary press fires <c>contextmenu</c>.</summary>
    public void Press(PointerInput pointer)
    {
        if (_scrollbarGesture is not null)
        {
            // Only a primary release ends a gesture, so a new primary press means the host lost that release.
            if (pointer.Button != MouseButton.Primary)
            {
                Move(pointer);
                return;
            }

            EndScrollbarGesture();
        }

        MoveIfElsewhere(pointer);
        if (PressPicker(pointer) || PressScrollbar(pointer))
        {
            return;
        }

        var document = _page().Document;
        var rawHit = PressTarget(pointer.X, pointer.Y);
        var hit = OutsideInert(document, rawHit);
        var first = _heldButtons == 0;
        _heldButtons |= ButtonMask(pointer.Button);
        document.PointerCapture.SetButtonsActive(true);
        ProcessPendingPointerCapture();
        var now = _pageTimeMs();
        var count = _clickRun is { } run && run.Button == pointer.Button && now - run.TimeMs <= MultiClickIntervalMs
            && Math.Abs(pointer.X - run.X) <= MultiClickSlop && Math.Abs(pointer.Y - run.Y) <= MultiClickSlop
            ? run.Count + 1
            : 1;
        _clickRun = new ClickRun(pointer.Button, pointer.X, pointer.Y, now, count);
        if ((document.PointerCapture.CaptureTarget ?? hit) is not { } target)
        {
            return;
        }

        _pressTargets[pointer.Button] = target;
        HtmlFocus.NotePointerInput(document);
        if (pointer.Button == MouseButton.Primary)
        {
            ActiveElement = target;
        }

        if (first)
        {
            var down = PointerOf(pointer, "pointerdown", (short)pointer.Button, _heldButtons, BoundaryInit, null, 0, NoMovement);
            Dispatch(target, down);
            _preventMouseEvents = down.DefaultPrevented;
            HtmlPopover.LightDismiss(document, target, pointerDown: true, Dispatch);
            HtmlDialog.LightDismiss(document, DialogPressTarget(rawHit, pointer), pointerDown: true, Dispatch);
        }
        else
        {
            DispatchPointerMove(target, pointer, (short)pointer.Button, NoMovement, mouse: false);
        }

        var mouseDown = MouseOf(pointer, "mousedown", (short)pointer.Button, _heldButtons, BoundaryInit, null, count, NoMovement);
        if (!_preventMouseEvents)
        {
            Dispatch(target, mouseDown);
        }

        if (!mouseDown.DefaultPrevented && pointer.Button == MouseButton.Primary)
        {
            HtmlFocus.FocusFromPointer(document, target, Dispatch);
            if (!PressSelect(target, pointer.Modifiers))
            {
                SelectFromPress(target, pointer.X, pointer.Y, count, (pointer.Modifiers & EventModifiers.Shift) != 0);
            }
        }

        // The macOS and Linux order: contextmenu after the press.
        if (pointer.Button == MouseButton.Secondary)
        {
            Dispatch(target, PointerOf(pointer, "contextmenu", (short)pointer.Button, _heldButtons, BoundaryInit, null, 0, NoMovement));
        }
    }

    /// <summary>Releases a button, moving the pointer there first when it is elsewhere: <c>pointerup</c> and
    /// <c>mouseup</c>, or <c>pointermove</c> and <c>mouseup</c> while another button stays held. The release then
    /// fires <c>click</c> for the primary button or <c>auxclick</c> for another at the nearest common ancestor of
    /// the pressed and released elements, and returns it. The second click of a primary run also fires
    /// <c>dblclick</c>. Returns null when no click fired.</summary>
    public PointerEvent? Release(PointerInput pointer)
    {
        if (ReleaseScrollbar(pointer))
        {
            return null;
        }

        MoveIfElsewhere(pointer);
        var picker = _pickerPress;
        _pickerPress = PickerPress.None;
        if (picker is PickerPress.Inside or PickerPress.Outside)
        {
            if (picker == PickerPress.Inside)
            {
                ChooseAt(pointer.X, pointer.Y);
            }

            return null;
        }

        var click = ReleaseOnPage(pointer);
        if (picker == PickerPress.Opening)
        {
            ChooseAt(pointer.X, pointer.Y);
        }

        return click;
    }

    internal void CancelPointer()
    {
        _pickerPress = PickerPress.None;
        _scrollbarGesture = null;
        if (_heldButtons == 0)
        {
            return;
        }

        var capture = _page().Document.PointerCapture;
        ProcessPendingPointerCapture();
        var target = capture.CaptureTarget ?? Hovered;
        if (target is not null && _pointerPosition is { } at)
        {
            var pointer = new PointerInput(at.X, at.Y, MouseButton.Primary, EventModifiers.None);
            var init = new EventInit(Bubbles: true, Composed: true);
            Dispatch(target, PointerOf(pointer, "pointercancel", -1, 0, init, null, 0, NoMovement, pressure: 0.5f));
            Dispatch(target, PointerOf(pointer, "pointerout", -1, 0, BoundaryInit, null, 0, NoMovement));
            foreach (var element in ExclusiveAncestors(target, null))
            {
                Dispatch(element, PointerOf(pointer, "pointerleave", -1, 0, default, null, 0, NoMovement));
            }
        }

        _heldButtons = 0;
        _preventMouseEvents = false;
        _drag = null;
        _pressTargets.Clear();
        _clickRun = null;
        ActiveElement = null;
        capture.SetButtonsActive(false);
        capture.ReleaseImplicitly();
        ProcessPendingPointerCapture();
        _pointerPosition = null;
        Hovered = null;
        _hoveredAncestors.Clear();
        _hoverChanged(null);
    }

    private PointerEvent? ReleaseOnPage(PointerInput pointer)
    {
        var document = _page().Document;
        var rawHit = PressTarget(pointer.X, pointer.Y);
        var hit = OutsideInert(document, rawHit);
        _heldButtons &= (ushort)~ButtonMask(pointer.Button);
        var last = _heldButtons == 0;
        _pressTargets.Remove(pointer.Button, out var pressed);
        DragSelection.InListBox? listBox = null;
        if (pointer.Button == MouseButton.Primary)
        {
            ActiveElement = null;
            listBox = _drag as DragSelection.InListBox;
            _drag = null;
        }

        var count = _clickRun is { } run && run.Button == pointer.Button ? run.Count : 1;
        ProcessPendingPointerCapture();
        var captured = document.PointerCapture.CaptureTarget;
        Element? clickTarget = null;
        if ((captured ?? hit) is { } target)
        {
            if (last)
            {
                Dispatch(target, PointerOf(pointer, "pointerup", (short)pointer.Button, 0, BoundaryInit, null, 0, NoMovement));
                HtmlPopover.LightDismiss(document, target, pointerDown: false, Dispatch);
                HtmlDialog.LightDismiss(document, DialogPressTarget(rawHit, pointer), pointerDown: false, Dispatch);
            }
            else
            {
                DispatchPointerMove(target, pointer, (short)pointer.Button, NoMovement, mouse: false);
            }

            if (!_preventMouseEvents)
            {
                Dispatch(target, MouseOf(pointer, "mouseup", (short)pointer.Button, _heldButtons, BoundaryInit, null, count, NoMovement));
            }

            clickTarget = captured ?? (pressed is { IsConnectedToDocument: true } ? CommonAncestor(pressed, target) : null);
        }

        if (last)
        {
            // [Pointer Events] implicit release of pointer capture after pointerup.
            document.PointerCapture.SetButtonsActive(false);
            document.PointerCapture.ReleaseImplicitly();
            ProcessPendingPointerCapture();
            _preventMouseEvents = false;
        }

        if (listBox is not null)
        {
            ReleaseListBox(listBox);
        }

        if (clickTarget is null)
        {
            return null;
        }

        var type = pointer.Button == MouseButton.Primary ? "click" : "auxclick";
        var click = PointerOf(pointer, type, (short)pointer.Button, _heldButtons, BoundaryInit, null, count, NoMovement);
        // auxclick has no DOM activation target. Remember the link before listeners can move the hit node.
        var link = pointer.Button == MouseButton.Auxiliary ? clickTarget : null;
        while (link is not null && !(link.LocalName is "a" or "area" && link.HasAttribute("href")))
        {
            link = FlatParent(link) as Element;
        }

        Dispatch(clickTarget, click);
        if (link is not null && !click.DefaultPrevented)
        {
            HtmlActivation.FollowHyperlink(link, click);
        }

        // [UI Events] dblclick follows the second click of a primary-button run.
        if (pointer.Button == MouseButton.Primary && count == 2 && clickTarget.IsConnectedToDocument)
        {
            Dispatch(clickTarget, MouseOf(pointer, "dblclick", (short)pointer.Button, _heldButtons, BoundaryInit, null, count, NoMovement));
        }

        return click;
    }

    /// <summary>Presses and releases <paramref name="key"/>, a UI Events <c>key</c> value, and runs the default
    /// actions <see cref="HtmlKeyboard"/> lists. A navigation key that none of them used scrolls the scroll chain
    /// of the focused element, as a wheel turn does. <c>keydown</c> and <c>keyup</c> each target the element
    /// focused when it fires, since listeners and defaults can move focus. Returns the element focused after
    /// <c>keydown</c>'s listeners, which receives a typed character.</summary>
    public Element? PressKey(string key, EventModifiers modifiers)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var document = _page().Document;

        // Any key that types nothing ends a type-ahead run.
        if (!KeyboardKeys.IsCharacter(key))
        {
            _typeAhead = null;
        }

        if (PickerKey(key, modifiers))
        {
            return document.FocusedElement;
        }

        var down = KeyboardKeys.Create("keydown", key, modifiers, document.WindowTarget);
        var downTarget = HtmlKeyboard.KeyTarget(document);
        Dispatch(downTarget, down);
        var receiver = document.FocusedElement;
        var caret = TextControlCaretState(document);
        if (!down.DefaultPrevented && ClipboardShortcut(down) is { } clipboard)
        {
            EditingClipboard.Run(document, clipboard, _clipboard, EditOrigin.User, Dispatch);
        }
        else
        {
            var used = HtmlKeyboard.KeyDown(document, downTarget, down, CaretLayout, Dispatch);
            if (!down.DefaultPrevented)
            {
                TypeAheadClosed(document.FocusedElement, key, modifiers);
            }

            if (!used)
            {
                ScrollByKey(key, modifiers);
            }
        }

        RevealTextControlCaretAfter(caret);
        var up = KeyboardKeys.Create("keyup", key, modifiers, document.WindowTarget);
        var upTarget = HtmlKeyboard.KeyTarget(document);
        Dispatch(upTarget, up);
        HtmlKeyboard.KeyUp(document, upTarget, up, Dispatch);
        return receiver;
    }

    // Control or Meta with C, X or V copies, cuts or pastes.
    private static ClipboardAction? ClipboardShortcut(KeyboardEvent keydown)
    {
        if (!(keydown.CtrlKey || keydown.MetaKey) || keydown.AltKey || keydown.ShiftKey)
        {
            return null;
        }

        return keydown.Key switch
        {
            "c" or "C" => ClipboardAction.Copy,
            "x" or "X" => ClipboardAction.Cut,
            "v" or "V" => ClipboardAction.Paste,
            _ => null,
        };
    }

    // A real pointer reaches a point before it presses there, so a press, release or wheel turn at a new point
    // first moves the pointer, with its hover changes and move events.
    private void MoveIfElsewhere(PointerInput pointer)
    {
        if (_pointerPosition != (pointer.X, pointer.Y))
        {
            Move(pointer);
            _laidOut();
        }
    }

    private CaretGeometry CaretLayout() => CaretGeometry.Of(_laidOut());

    private Element? PressTarget(double x, double y)
        => _hitTest(x, y) is { } target && !target.HasAttribute("disabled") ? target : null;

    // HTML §6.3: inert nodes outside a modal dialog take no pointer events. The
    // dialog's backdrop covers them, and its events target the dialog.
    // [HTML] "nearest clicked dialog": a press on a modal dialog outside its border box is on its ::backdrop, which
    // is outside the dialog for light dismiss.
    private Element? DialogPressTarget(Element? hit, PointerInput pointer)
    {
        if (hit is null || !HtmlDialog.IsModal(hit))
        {
            return hit;
        }

        var page = _laidOut();
        var scroll = page.ScrollState.Root;
        if (BoxHitTester.Locate(page.Root, hit, scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup,
                page.StickyShiftLookup, static box => box.Style) is not { } placement)
        {
            return null;
        }

        var box = placement.BorderBox;
        var x = pointer.X + scroll.OffsetX;
        var y = pointer.Y + scroll.OffsetY;
        return x >= box.X && x < box.X + box.Width && y >= box.Y && y < box.Y + box.Height ? hit : null;
    }

    private static Element? OutsideInert(Document document, Element? hit) =>
        hit is not null && HtmlDialog.IsInert(hit) ? HtmlDialog.BlockingDialog(document) : hit;

    // [UI Events] A click whose press and release targets differ goes to their nearest common inclusive ancestor in
    // the flat tree, as in Chrome and Firefox.
    private static Element? CommonAncestor(Element pressed, Element released)
    {
        for (Node? node = pressed; node is not null; node = FlatParent(node))
        {
            if (node is Element candidate && IsFlatInclusiveAncestor(candidate, released))
            {
                return candidate;
            }
        }

        return null;
    }

    private static Node? FlatParent(Node node)
        => (Node?)ShadowIncluding.AssignedSlot(node) ?? (node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode);

    private static bool IsFlatInclusiveAncestor(Element ancestor, Node node)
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

    // A trusted pointermove carries itself as its one coalesced event.
    private void DispatchPointerMove(Element target, PointerInput pointer, short button, (double X, double Y) movement, bool mouse)
    {
        var coalesced = PointerOf(pointer, "pointermove", button, _heldButtons, BoundaryInit, null, 0, movement);
        coalesced.IsTrusted = true;
        coalesced.Target = target;
        Dispatch(target, PointerOf(pointer, "pointermove", button, _heldButtons, BoundaryInit, null, 0, movement, [coalesced]));
        if (mouse && !_preventMouseEvents)
        {
            Dispatch(target, MouseOf(pointer, "mousemove", 0, _heldButtons, BoundaryInit, null, 0, movement));
        }
    }

    // [Pointer Events] "process pending pointer capture" for the mouse.
    private void ProcessPendingPointerCapture()
    {
        var document = _page().Document;
        foreach (var (target, type) in document.PointerCapture.ProcessPending(document))
        {
            Dispatch(target, new PointerEvent(type, new EventInit(Bubbles: true, Composed: true))
            {
                PointerId = PointerEvent.MousePointerId,
                PointerType = _contact is null ? "mouse" : "touch",
                IsPrimary = true,
                Buttons = _heldButtons,
                View = document.WindowTarget,
            });
        }
    }

    private MouseEvent MouseOf(PointerInput pointer, string type, short button, int buttons, EventInit init,
        EventTarget? related, int detail, (double X, double Y) movement) => new(type, init)
        {
            ClientX = pointer.X,
            ClientY = pointer.Y,
            ScreenX = pointer.X,
            ScreenY = pointer.Y,
            MovementX = movement.X,
            MovementY = movement.Y,
            Button = button,
            Buttons = (ushort)buttons,
            Modifiers = pointer.Modifiers,
            RelatedTarget = related,
            Detail = detail,
            View = _page().Document.WindowTarget,
        };

    // [Pointer Events] the mouse is pointer 1. Without pressure hardware, pressure
    // is 0.5 while a button is held.
    private PointerEvent PointerOf(PointerInput pointer, string type, short button, int buttons, EventInit init,
        EventTarget? related, int detail, (double X, double Y) movement, IReadOnlyList<PointerEvent>? coalesced = null, float? pressure = null)
        => new(type, init)
        {
            ClientX = pointer.X,
            ClientY = pointer.Y,
            ScreenX = pointer.X,
            ScreenY = pointer.Y,
            MovementX = movement.X,
            MovementY = movement.Y,
            Button = button,
            Buttons = (ushort)buttons,
            Modifiers = pointer.Modifiers,
            RelatedTarget = related,
            Detail = detail,
            View = _page().Document.WindowTarget,
            PointerId = PointerEvent.MousePointerId,
            PointerType = _contact is null ? "mouse" : "touch",
            IsPrimary = true,
            Pressure = pressure ?? (buttons == 0 ? 0 : 0.5f),
            CoalescedEvents = coalesced ?? [],
        };

    // The element and its flat-tree ancestors up to, not including, the first one that contains other, so enter
    // and leave reach the slots and hosts the pointer crossed, as in Chrome and Firefox.
    private static List<Element> ExclusiveAncestors(Element element, Element? other)
    {
        var list = new List<Element>();
        for (Node? node = element; node is Element current; node = FlatParent(current))
        {
            if (other is not null && IsFlatInclusiveAncestor(current, other))
            {
                break;
            }

            list.Add(current);
        }

        return list;
    }

    // [UI Events] buttons numbers the secondary and auxiliary bits the other way round from button.
    private static ushort ButtonMask(MouseButton button) => button switch
    {
        MouseButton.Primary => 1,
        MouseButton.Auxiliary => 4,
        MouseButton.Secondary => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(button), button, "Unknown mouse button."),
    };
}

/// <summary>A mouse position in viewport coordinates, the button it concerns and the modifier keys held.</summary>
public readonly record struct PointerInput(double X, double Y, MouseButton Button, EventModifiers Modifiers);
