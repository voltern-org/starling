namespace Starling.Dom.Events;

/// <summary>The modifier keys of <c>EventModifierInit</c>, as
/// [UI Events](https://w3c.github.io/uievents/#dictdef-eventmodifierinit) names them.</summary>
[Flags]
public enum EventModifiers
{
    None = 0,
    Control = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
    Meta = 1 << 3,
    AltGraph = 1 << 4,
    CapsLock = 1 << 5,
    Fn = 1 << 6,
    FnLock = 1 << 7,
    Hyper = 1 << 8,
    NumLock = 1 << 9,
    ScrollLock = 1 << 10,
    Super = 1 << 11,
    Symbol = 1 << 12,
    SymbolLock = 1 << 13,
}

public static class EventModifierKeys
{
    /// <summary>[UI Events] <c>getModifierState(keyArg)</c>: true when
    /// <paramref name="key"/> names a modifier key value that is active. Key values
    /// are case-sensitive, so <c>"shift"</c> is not a modifier.</summary>
    public static bool IsActive(EventModifiers modifiers, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var flag = key switch
        {
            "Alt" => EventModifiers.Alt,
            "AltGraph" => EventModifiers.AltGraph,
            "CapsLock" => EventModifiers.CapsLock,
            "Control" => EventModifiers.Control,
            "Fn" => EventModifiers.Fn,
            "FnLock" => EventModifiers.FnLock,
            "Hyper" => EventModifiers.Hyper,
            "Meta" => EventModifiers.Meta,
            "NumLock" => EventModifiers.NumLock,
            "ScrollLock" => EventModifiers.ScrollLock,
            "Shift" => EventModifiers.Shift,
            "Super" => EventModifiers.Super,
            "Symbol" => EventModifiers.Symbol,
            "SymbolLock" => EventModifiers.SymbolLock,
            _ => EventModifiers.None,
        };
        return flag != EventModifiers.None && (modifiers & flag) != 0;
    }

    internal static EventModifiers With(EventModifiers modifiers, EventModifiers flag, bool on) =>
        on ? modifiers | flag : modifiers & ~flag;

    internal static EventModifiers FromKeys(bool ctrl, bool alt, bool shift, bool meta) =>
        (ctrl ? EventModifiers.Control : 0) | (alt ? EventModifiers.Alt : 0)
        | (shift ? EventModifiers.Shift : 0) | (meta ? EventModifiers.Meta : 0);
}

/// <summary>UIEvent — see [UI Events §3.5](https://w3c.github.io/uievents/#interface-UIEvent).</summary>
public class UiEvent : Event
{
    private EventTarget? _view;
    private int _detail;

    public UiEvent(string type, EventInit init = default) : base(type, init) { }

    /// <summary>The host target of the Window the event belongs to, or null.</summary>
    public EventTarget? View { get => _view; init => _view = value; }

    public int Detail { get => _detail; init => _detail = value; }

    /// <summary>The legacy <c>unsigned long which</c>, holding all 32 bits.</summary>
    public int Which { get; init; }

    /// <summary>[UI Events] <c>initUIEvent</c>. Does nothing while the event is dispatched.</summary>
    public void InitUiEvent(string type, bool bubbles, bool cancelable, EventTarget? view, int detail)
    {
        if (DispatchFlag)
        {
            return;
        }

        InitEvent(type, bubbles, cancelable);
        _view = view;
        _detail = detail;
    }
}

/// <summary>MouseEvent — [UI Events §3.6](https://w3c.github.io/uievents/#interface-mouseevent) with the
/// CSSOM View coordinates.</summary>
public class MouseEvent : UiEvent
{
    private double _clientX;
    private double _clientY;
    private double _screenX;
    private double _screenY;
    private short _button;
    private EventModifiers _modifiers;

    public MouseEvent(string type, EventInit init = default) : base(type, init) { }

    public double ClientX { get => _clientX; init => _clientX = value; }
    public double ClientY { get => _clientY; init => _clientY = value; }
    // Captured at dispatch time. A canceled click does not commit the coordinates.
    internal (int X, int Y)? ImageButtonPoint { get; set; }
    public double ScreenX { get => _screenX; init => _screenX = value; }
    public double ScreenY { get => _screenY; init => _screenY = value; }
    public short Button { get => _button; init => _button = value; }

    /// <summary>[Pointer Lock] The change in <see cref="ScreenX"/> since the previous <c>mousemove</c>, in CSS
    /// pixels. Zero for other event types and for the first move.</summary>
    public double MovementX { get; init; }

    /// <summary>[Pointer Lock] The change in <see cref="ScreenY"/> since the previous <c>mousemove</c>.</summary>
    public double MovementY { get; init; }

    /// <summary>Bit mask of held buttons: 1 primary, 2 secondary, 4 auxiliary.</summary>
    public ushort Buttons { get; init; }

    public EventModifiers Modifiers { get => _modifiers; init => _modifiers = value; }
    public bool CtrlKey { get => (_modifiers & EventModifiers.Control) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Control, value); }
    public bool ShiftKey { get => (_modifiers & EventModifiers.Shift) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Shift, value); }
    public bool AltKey { get => (_modifiers & EventModifiers.Alt) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Alt, value); }
    public bool MetaKey { get => (_modifiers & EventModifiers.Meta) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Meta, value); }
    public EventTarget? RelatedTarget { get => RelatedTargetValue; init => RelatedTargetValue = value; }

    public bool GetModifierState(string keyArg) => EventModifierKeys.IsActive(_modifiers, keyArg);

    /// <summary>[UI Events] <c>initMouseEvent</c>. Does nothing while the event is dispatched.</summary>
    public void InitMouseEvent(string type, bool bubbles, bool cancelable, EventTarget? view, int detail,
        int screenX, int screenY, int clientX, int clientY, bool ctrlKey, bool altKey, bool shiftKey, bool metaKey,
        short button, EventTarget? relatedTarget)
    {
        if (DispatchFlag)
        {
            return;
        }

        InitUiEvent(type, bubbles, cancelable, view, detail);
        _screenX = screenX;
        _screenY = screenY;
        _clientX = clientX;
        _clientY = clientY;
        _modifiers = EventModifierKeys.FromKeys(ctrlKey, altKey, shiftKey, metaKey);
        _button = button;
        RelatedTargetValue = relatedTarget;
    }
}

/// <summary>WheelEvent — [UI Events §3.7](https://w3c.github.io/uievents/#interface-wheelevent).</summary>
public class WheelEvent : MouseEvent
{
    public WheelEvent(string type, EventInit init = default) : base(type, init) { }

    public double DeltaX { get; init; }
    public double DeltaY { get; init; }
    public double DeltaZ { get; init; }

    /// <summary>0 pixels, 1 lines, 2 pages. The value is any <c>unsigned long</c>.</summary>
    public int DeltaMode { get; init; }
}

/// <summary>KeyboardEvent — `keydown`, `keypress` and `keyup`, [UI Events §3.8](https://w3c.github.io/uievents/#interface-keyboardevent).</summary>
public class KeyboardEvent : UiEvent
{
    private string _key = string.Empty;
    private int _location;
    private EventModifiers _modifiers;

    public KeyboardEvent(string type, EventInit init = default) : base(type, init) { }

    public string Key { get => _key; init => _key = value; }
    public string Code { get; init; } = string.Empty;

    /// <summary>The <c>unsigned long</c> location, holding all 32 bits.</summary>
    public int Location { get => _location; init => _location = value; }
    public bool Repeat { get; init; }
    public bool IsComposing { get; init; }
    public int CharCode { get; init; }
    public int KeyCode { get; init; }

    public EventModifiers Modifiers { get => _modifiers; init => _modifiers = value; }
    public bool CtrlKey { get => (_modifiers & EventModifiers.Control) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Control, value); }
    public bool ShiftKey { get => (_modifiers & EventModifiers.Shift) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Shift, value); }
    public bool AltKey { get => (_modifiers & EventModifiers.Alt) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Alt, value); }
    public bool MetaKey { get => (_modifiers & EventModifiers.Meta) != 0; init => _modifiers = EventModifierKeys.With(_modifiers, EventModifiers.Meta, value); }

    public bool GetModifierState(string keyArg) => EventModifierKeys.IsActive(_modifiers, keyArg);

    /// <summary>[UI Events] <c>initKeyboardEvent</c>. Does nothing while the event is dispatched.</summary>
    public void InitKeyboardEvent(string type, bool bubbles, bool cancelable, EventTarget? view, string key,
        int location, bool ctrlKey, bool altKey, bool shiftKey, bool metaKey)
    {
        if (DispatchFlag)
        {
            return;
        }

        InitUiEvent(type, bubbles, cancelable, view, 0);
        _key = key;
        _location = location;
        _modifiers = EventModifierKeys.FromKeys(ctrlKey, altKey, shiftKey, metaKey);
    }
}

/// <summary>InputEvent — `input` / `beforeinput` with optional data payload.</summary>
public class InputEvent : UiEvent
{
    public InputEvent(string type, EventInit init = default) : base(type, init) { }
    public string? Data { get; init; }
    public bool IsComposing { get; init; }
    public string InputType { get; init; } = string.Empty;

    /// <summary>Input Events §3.1: the ranges the default action will change. Empty for
    /// <c>input</c> events and for <c>beforeinput</c> events that change no range.</summary>
    public IReadOnlyList<StaticRange> TargetRanges { get; init; } = [];

    /// <summary>Input Events §3.1 <c>getTargetRanges()</c>.</summary>
    public IReadOnlyList<StaticRange> GetTargetRanges() => TargetRanges;

    /// <summary>Input Events §3.1: the content an <c>insertFromPaste</c>, <c>insertFromDrop</c> or
    /// <c>insertReplacementText</c> edit of an editing host inserts, or null.</summary>
    public DataTransferStore? DataTransfer { get; init; }
}

/// <summary>HTML drag data store mode. A store that script creates is read/write.</summary>
public enum DataTransferMode
{
    /// <summary>Items may be read and changed.</summary>
    ReadWrite = 0,

    /// <summary>Items may be read, not changed: a paste event's store.</summary>
    ReadOnly = 1,

    /// <summary>The store has no associated data any more: its event has finished dispatching. Reads
    /// find nothing and changes do nothing.</summary>
    Disabled = 2,
}

/// <summary>An HTML drag data store, as events hold it: its mode and its string items. The script-facing
/// <c>DataTransfer</c>, which adds file items, implements it above the DOM.</summary>
public abstract class DataTransferStore
{
    public abstract DataTransferMode Mode { get; }

    /// <summary>The string items in order, or none once the store is disabled.</summary>
    public abstract IReadOnlyList<(string Format, string Data)> TextItems();
}

/// <summary>CompositionEvent — [UI Events §3.9](https://w3c.github.io/uievents/#interface-compositionevent).</summary>
public class CompositionEvent : UiEvent
{
    private string _data = string.Empty;

    public CompositionEvent(string type, EventInit init = default) : base(type, init) { }

    public string Data { get => _data; init => _data = value; }

    /// <summary>[UI Events] <c>initCompositionEvent</c>. Does nothing while the event is dispatched.</summary>
    public void InitCompositionEvent(string type, bool bubbles, bool cancelable, EventTarget? view, string data)
    {
        if (DispatchFlag)
        {
            return;
        }

        InitUiEvent(type, bubbles, cancelable, view, 0);
        _data = data;
    }
}

/// <summary>FocusEvent — `focus` / `blur` / `focusin` / `focusout`.</summary>
public class FocusEvent : UiEvent
{
    public FocusEvent(string type, EventInit init = default) : base(type, init) { }
    public EventTarget? RelatedTarget { get => RelatedTargetValue; init => RelatedTargetValue = value; }
}

/// <summary>SubmitEvent (HTML §4.10.21.3). <see cref="Submitter"/> is null when the form
/// itself started the submission.</summary>
public class SubmitEvent : Event
{
    public SubmitEvent(string type, EventInit init = default) : base(type, init) { }
    public Element? Submitter { get; init; }
}

/// <summary>CustomEvent — user-defined event with arbitrary detail payload.</summary>
public class CustomEvent : Event
{
    public CustomEvent(string type, EventInit init = default) : base(type, init) { }
    public object? Detail { get; init; }
}
