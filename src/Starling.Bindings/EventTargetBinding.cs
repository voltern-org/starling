using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// B5-1 — Installs the JS-side <c>EventTarget</c> + <c>Event</c> bridge into a
/// realm. Populates <see cref="JsRealm.EventTargetPrototype"/>,
/// <see cref="JsRealm.EventPrototype"/>, and the matching constructor slots.
/// Listener registration on host <see cref="EventTarget"/>s is bridged via
/// a JS-listener → C#-delegate map keyed by the listener's JS object identity
/// so <c>removeEventListener(type, fn)</c> finds the same wrapper it added.
/// </summary>
/// <remarks>
/// <para>The listener wrapper looks up the realm's <see cref="JsRealm.ActiveVm"/>
/// at dispatch time. When the host fires events outside a JS-driven entry
/// (e.g. layout phase synthesizing a <c>resize</c>), a fresh <see cref="JsVm"/>
/// is created on demand. Exceptions thrown inside JS listeners are reported
/// through <see cref="JsRealm.ConsoleSink"/> and never propagate to the host.</para>
/// </remarks>
public static class EventTargetBinding
{

    // Lookup the host EventTarget that backs a JS wrapper.
    private static readonly ConditionalWeakTable<JsObject, EventTarget> WrapperToTarget = new();

    // The wrapper of a host that is not a node. DomWrappers keeps the node
    // wrappers, one per realm.
    private static readonly ConditionalWeakTable<EventTarget, JsObject> TargetToWrapper = new();
    // Per host-EventTarget map of (type, capture) → (JS-listener → delegate).
    private static readonly ConditionalWeakTable<EventTarget, ListenerRegistry> Registries = new();
    // Per-realm legacy `window.event` slot: the event currently being dispatched.
    private static readonly ConditionalWeakTable<JsRealm, MutableJsValueSlot> CurrentEvent = new();
    // Host EventTargets that are the realm's Window object — needed to compute the
    // DOM "default passive value" (touch/wheel listeners on window/document/root/body).
    private static readonly ConditionalWeakTable<EventTarget, object> WindowTargets = new();
    // Host Event → its canonical JS wrapper, so a listener (and window.event) sees
    // the same Event object identity that was passed to dispatchEvent.
    private static readonly ConditionalWeakTable<Event, JsEventWrapper> EventWrappers = new();

    internal static JsEventWrapper Track(JsRealm realm, JsEventWrapper wrapper)
    {
        IdlInterfaces.ApplyUnforgeable(realm, wrapper.HostEvent, wrapper);
        EventWrappers.AddOrUpdate(wrapper.HostEvent, wrapper);
        return wrapper;
    }

    /// <summary>Mark a host <see cref="EventTarget"/> as the realm's Window object,
    /// so the default-passive-value computation can recognize it.</summary>
    public static void MarkWindowTarget(EventTarget host) => WindowTargets.AddOrUpdate(host, BoxedTrue);

    /// <summary>True for the host target of a realm's Window object.</summary>
    internal static bool IsWindowTarget(EventTarget host) => WindowTargets.TryGetValue(host, out _);
    private static readonly object BoxedTrue = new();

    /// <summary>The legacy <c>window.event</c> value for this realm — the event
    /// being dispatched right now, or undefined when no dispatch is active.</summary>
    public static JsValue GetCurrentEvent(JsRealm realm)
        => CurrentEvent.TryGetValue(realm, out var slot) ? slot.Value : JsValue.Undefined;

    /// <summary>Install the EventTarget + Event constructors and prototypes onto the realm.</summary>
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        if (realm.EventTargetPrototype is not null)
        {
            return; // idempotent
        }

        // ----- EventTarget.prototype
        var etProto = new JsObject(realm.ObjectPrototype);
        realm.EventTargetPrototype = etProto;

        DefineMethod(realm, etProto, "addEventListener", (thisV, args) => AddListener(realm, ThisOrGlobal(realm, thisV), args), length: 2);
        DefineMethod(realm, etProto, "removeEventListener", (thisV, args) => RemoveListener(realm, ThisOrGlobal(realm, thisV), args), length: 2);
        DefineMethod(realm, etProto, "dispatchEvent", (thisV, args) => DispatchEvent(realm, ThisOrGlobal(realm, thisV), args), length: 1);

        var etCtor = new JsNativeFunction(realm, "EventTarget", 0, (newTarget, args) =>
        {
            var inst = new JsObject(IdlInterfaces.NewTargetPrototype(realm, newTarget, "EventTarget", etProto));
            // A plain JS-created EventTarget gets a fresh host-side InMemoryEventTarget.
            var host = new InMemoryEventTarget();
            BindWrapper(inst, host);
            return JsValue.Object(inst);
        }, isConstructor: true);
        etCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(etProto), writable: false, enumerable: false, configurable: false));
        etProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(etCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(etProto, "EventTarget");
        realm.EventTargetConstructor = etCtor;
        realm.GlobalObject.DefineOwnProperty("EventTarget",
            PropertyDescriptor.Data(JsValue.Object(etCtor), writable: true, enumerable: false, configurable: true));

        // ----- Event.prototype
        var evProto = new JsObject(realm.ObjectPrototype);
        realm.EventPrototype = evProto;

        DefineAccessor(realm, evProto, "eventPhase", (thisV, _) => HostEventOr(thisV, e => JsValue.Number((int)e.EventPhase), JsValue.Number(0)));
        DefineAccessor(realm, evProto, "timeStamp", (thisV, _) => HostEventOr(thisV, e => JsValue.Number(e.TimeStamp), JsValue.Number(0)));

        DefineMethod(realm, evProto, "composedPath", (thisV, _) =>
        {
            if (!TryGetHostEvent(thisV, out var e) || e.ComposedPath.Count == 0)
            {
                return JsValue.Object(new JsArray(realm));
            }

            var items = new JsValue[e.ComposedPath.Count];
            for (var i = 0; i < e.ComposedPath.Count; i++)
            {
                items[i] = JsValue.Object(DomWrappers.Wrap(realm, e.ComposedPath[i]));
            }

            return JsValue.Object(new JsArray(realm, items));
        }, length: 0);

        // DOM §2.2 — cancelBubble: getter returns stopPropagation state;
        // setter of true calls stopPropagation (false is a no-op per spec).
        DefineAccessor(realm, evProto, "cancelBubble",
            (thisV, _) => TryGetHostEvent(thisV, out var e) ? JsValue.Boolean(e.PropagationStopped) : JsValue.False,
            (thisV, args) =>
            {
                if (args.Length > 0 && JsValue.ToBoolean(args[0]))
                {
                    if (TryGetHostEvent(thisV, out var e))
                    {
                        e.StopPropagation();
                    }
                }

                return JsValue.Undefined;
            });
        // DOM §2.2 — returnValue: legacy alias for !defaultPrevented (setter = preventDefault if false).
        DefineAccessor(realm, evProto, "returnValue",
            (thisV, _) => TryGetHostEvent(thisV, out var e) ? JsValue.Boolean(!e.DefaultPrevented) : JsValue.True,
            (thisV, args) =>
            {
                if (args.Length > 0 && !JsValue.ToBoolean(args[0]))
                {
                    if (TryGetHostEvent(thisV, out var e))
                    {
                        e.PreventDefault();
                    }
                }

                return JsValue.Undefined;
            });
        var evCtor = new JsNativeFunction(realm, "Event", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "Event");
            if (args.Length == 0 || args[0].IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("Event constructor requires a type"));
            }

            var type = IdlMarshal.ToDomString(realm, args[0]);
            var init = default(EventInit);
            if (args.Length > 1 && args[1].IsObject)
            {
                var initObj = args[1].AsObject;
                init = new EventInit(
                    Bubbles: JsValue.ToBoolean(initObj.Get("bubbles")),
                    Cancelable: JsValue.ToBoolean(initObj.Get("cancelable")),
                    Composed: JsValue.ToBoolean(initObj.Get("composed")));
            }
            var host = new Event(type, init);
            return JsValue.Object(Track(realm, new JsEventWrapper(IdlInterfaces.NewTargetPrototype(realm, newTarget, "Event", evProto), host)));
        }, isConstructor: true);
        evCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(evProto), writable: false, enumerable: false, configurable: false));
        evProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(evCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(evProto, "Event");
        // DOM §2.2 — EventPhase constants on both the constructor and prototype.
        foreach (var (name, val) in new[] { ("NONE", 0), ("CAPTURING_PHASE", 1), ("AT_TARGET", 2), ("BUBBLING_PHASE", 3) })
        {
            var desc = PropertyDescriptor.Data(JsValue.Number(val), writable: false, enumerable: true, configurable: false);
            evCtor.DefineOwnProperty(name, desc);
            evProto.DefineOwnProperty(name, desc);
        }
        realm.EventConstructor = evCtor;
        realm.GlobalObject.DefineOwnProperty("Event",
            PropertyDescriptor.Data(JsValue.Object(evCtor), writable: true, enumerable: false, configurable: true));

        // ----- CustomEvent (inherits from Event)
        // DOM §2.2 CustomEvent — adds the `detail` property to Event. The host
        // CustomEvent class stores detail as object? but JS consumers expect it
        // as a JsValue. We stash the detail on the JsEventWrapper itself.
        var customEvProto = new JsObject(evProto);
        realm.CustomEventPrototype = customEvProto;
        DefineAccessor(realm, customEvProto, "detail", (thisV, _) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsCustomEventWrapper cw)
            {
                return cw.Detail;
            }

            return JsValue.Null;
        });
        // Legacy CustomEvent.initCustomEvent (DOM §2.3) — used with createEvent.
        // The `type` argument is mandatory per WebIDL.
        DefineMethod(realm, customEvProto, "initCustomEvent", (thisV, args) =>
        {
            if (args.Length == 0)
            {
                throw new JsThrow(realm.NewTypeError("initCustomEvent requires a type argument"));
            }

            if (TryGetHostEvent(thisV, out var e))
            {
                e.InitEvent(
                    IdlMarshal.ToDomString(realm, args[0]),
                    args.Length > 1 && JsValue.ToBoolean(args[1]),
                    args.Length > 2 && JsValue.ToBoolean(args[2]));
                if (thisV.AsObject is JsCustomEventWrapper cw)
                {
                    cw.Detail = args.Length > 3 ? args[3] : JsValue.Null;
                }
            }
            return JsValue.Undefined;
        }, length: 4);

        var customEvCtor = new JsNativeFunction(realm, "CustomEvent", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "CustomEvent");
            if (args.Length == 0 || args[0].IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("CustomEvent constructor requires a type"));
            }

            var type = IdlMarshal.ToDomString(realm, args[0]);
            var init = default(EventInit);
            var detail = JsValue.Null;
            if (args.Length > 1 && args[1].IsObject)
            {
                var initObj = args[1].AsObject;
                init = new EventInit(
                    Bubbles: JsValue.ToBoolean(initObj.Get("bubbles")),
                    Cancelable: JsValue.ToBoolean(initObj.Get("cancelable")),
                    Composed: JsValue.ToBoolean(initObj.Get("composed")));
                var d = initObj.Get("detail");
                if (!d.IsUndefined)
                {
                    detail = d;
                }
            }
            var host = new CustomEvent(type, init);
            CacheCustomEventDetail(host, detail);
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "CustomEvent", customEvProto);
            return JsValue.Object(Track(realm, new JsCustomEventWrapper(prototype, host, detail)));
        }, isConstructor: true);
        customEvCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(customEvProto), writable: false, enumerable: false, configurable: false));
        customEvProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(customEvCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(customEvProto, "CustomEvent");
        realm.GlobalObject.DefineOwnProperty("CustomEvent",
            PropertyDescriptor.Data(JsValue.Object(customEvCtor), writable: true, enumerable: false, configurable: true));

        ErrorReporting.Install(realm, evProto);
        MessagingBinding.InstallMessageEvent(realm, evProto);

        EventsBindings.Install(realm);
        realm.AnimationEventPrototype = IdlInterfaces.ExistingPrototype(realm, "AnimationEvent");
        realm.TransitionEventPrototype = IdlInterfaces.ExistingPrototype(realm, "TransitionEvent");
        realm.UiEventPrototype = IdlInterfaces.ExistingPrototype(realm, "UIEvent");
        realm.MouseEventPrototype = IdlInterfaces.ExistingPrototype(realm, "MouseEvent");
        realm.KeyboardEventPrototype = IdlInterfaces.ExistingPrototype(realm, "KeyboardEvent");
        realm.FocusEventPrototype = IdlInterfaces.ExistingPrototype(realm, "FocusEvent");
        realm.InputEventPrototype = IdlInterfaces.ExistingPrototype(realm, "InputEvent");

        // NodeList, HTMLCollection, DOMTokenList — expose interface constructor
        // objects on window so `instanceof NodeList` etc. can be checked.
        // These don't need real constructors since no WPT test creates instances
        // directly; they just need to exist as non-null objects.
        CollectionsBindings.Install(realm);
        realm.NamedNodeMapPrototype = IdlInterfaces.ExistingPrototype(realm, "NamedNodeMap");
        realm.NamedNodeMapConstructor = realm.GlobalObject.Get("NamedNodeMap").AsObject;
        foreach (var ifaceName in new[] { "NodeList", "HTMLCollection" })
        {
            var ifaceProto = new JsObject(realm.ObjectPrototype);
            var ifaceCtor = new JsNativeFunction(realm, ifaceName, 0, (_, _) =>
                throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
            ifaceCtor.DefineOwnProperty("prototype",
                PropertyDescriptor.Data(JsValue.Object(ifaceProto), writable: false, enumerable: false, configurable: false));
            ifaceProto.DefineOwnProperty("constructor",
                PropertyDescriptor.Data(JsValue.Object(ifaceCtor), writable: true, enumerable: false, configurable: true));
            realm.GlobalObject.DefineOwnProperty(ifaceName,
                PropertyDescriptor.Data(JsValue.Object(ifaceCtor), writable: true, enumerable: false, configurable: true));
        }
    }

    // ----- helpers for the UIEvents subtype constructors -----
    internal static EventInit ReadInit(JsValue v) => v.IsObject
        ? new EventInit(JsValue.ToBoolean(v.AsObject.Get("bubbles")),
                        JsValue.ToBoolean(v.AsObject.Get("cancelable")),
                        JsValue.ToBoolean(v.AsObject.Get("composed")))
        : default;

    internal static void DefineSubtypeCtor(JsRealm realm, JsObject proto, string name, Func<string, JsValue, Event> build)
    {
        var ctor = new JsNativeFunction(realm, name, 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, name);
            if (args.Length == 0 || args[0].IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError($"{name} constructor requires a type"));
            }

            var init = args.Length > 1 ? args[1] : JsValue.Undefined;
            // UIEvents §3.5 — `view` must be a Window (a Window wrapper) or null.
            // A primitive like a Number is a TypeError per WebIDL interface coercion.
            if (init.IsObject)
            {
                var view = init.AsObject.Get("view");
                if (!view.IsUndefined && !view.IsNull && !view.IsObject)
                {
                    throw new JsThrow(realm.NewTypeError($"{name}: 'view' member is not a Window"));
                }
            }
            var host = build(IdlMarshal.ToDomString(realm, args[0]), init);
            return JsValue.Object(Track(realm, new JsEventWrapper(IdlInterfaces.NewTargetPrototype(realm, newTarget, name, proto), host, init)));
        }, isConstructor: true);
        ctor.DefineOwnProperty("prototype", PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor", PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(proto, name);
        realm.GlobalObject.DefineOwnProperty(name, PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Legacy <c>document.createEvent(interface)</c> (DOM §4.5). Returns
    /// an uninitialized event of the interface that the DOM Standard's table maps
    /// the ASCII case-insensitive name to; dispatching it before an init method
    /// throws InvalidStateError. Other names throw NotSupportedError.</summary>
    public static JsValue CreateLegacyEvent(JsRealm realm, string interfaceName)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(interfaceName);
        Event? host = AsciiLower(interfaceName) switch
        {
            "beforeunloadevent" => new BeforeUnloadEvent(""),
            "compositionevent" => new CompositionEvent(""),
            "customevent" => new CustomEvent(""),
            "event" or "events" or "htmlevents" or "svgevents" => new Event(""),
            "focusevent" => new FocusEvent(""),
            "hashchangeevent" => new HashChangeEvent(""),
            "keyboardevent" => new KeyboardEvent(""),
            "mouseevent" or "mouseevents" => new MouseEvent(""),
            "uievent" or "uievents" => new UiEvent(""),
            "storageevent" => new Starling.Js.Hosting.StorageEvent(""),
            "textevent" => new TextEvent(""),
            "dragevent" => new Starling.Js.Hosting.DragEvent("", default),
            "messageevent" => MessagingBinding.CreateLegacyEvent(realm),
            "devicemotionevent" when IdlInterfaces.IsSecureContext(realm) => new DeviceMotionEvent("", default),
            "deviceorientationevent" when IdlInterfaces.IsSecureContext(realm) => new DeviceOrientationEvent("", default),
            // "touchevent" is in the table only when the legacy touch APIs are
            // exposed, which Starling does not do.
            _ => null,
        };
        if (host is null)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError",
                $"createEvent: unsupported interface '{interfaceName}'");
        }

        host.MarkAsUninitialized();
        if (host is CustomEvent custom)
        {
            return JsValue.Object(Track(realm, new JsCustomEventWrapper(realm.CustomEventPrototype!, custom, JsValue.Null)));
        }

        if (host is MessageEventHost)
        {
            return JsValue.Object(MessagingBinding.Wrap(realm, host));
        }

        return JsValue.Object(WrapHostEvent(realm, host));
    }

    private static string AsciiLower(string value) => string.Create(value.Length, value, static (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            span[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
        }
    });

    /// <summary>Associate an existing host <see cref="EventTarget"/> with a JS
    /// wrapper object so JS-side listener registrations route to the same
    /// host instance. Called by <see cref="DomWrappers"/> when a Node is
    /// wrapped for the first time, and by Window install.</summary>
    public static void BindWrapper(JsObject wrapper, EventTarget host)
    {
        if (WrapperToTarget.TryGetValue(wrapper, out _))
        {
            return;
        }

        WrapperToTarget.Add(wrapper, host);
        if (host is not Node)
        {
            TargetToWrapper.TryAdd(host, wrapper);
        }
    }

    /// <summary>The wrapper bound to a host that is not a node, or null.</summary>
    internal static JsObject? BoundWrapper(EventTarget host) =>
        TargetToWrapper.TryGetValue(host, out var wrapper) ? wrapper : null;

    /// <summary>Resolve the JS wrapper's underlying host EventTarget, or null.</summary>
    // Web IDL operation steps: a null or undefined this value means the realm's
    // global object, so a bare addEventListener(...) in a page script reaches the window.
    private static JsValue ThisOrGlobal(JsRealm realm, JsValue thisV) =>
        thisV.IsNullish ? JsValue.Object(realm.GlobalObject) : thisV;

    internal static EventTarget? ResolveHost(JsValue thisV) =>
        thisV.IsObject && WrapperToTarget.TryGetValue(thisV.AsObject, out var t) ? t : null;

    // ---- addEventListener / removeEventListener / dispatchEvent

    private static JsValue AddListener(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var host = ResolveHost(thisV);
        if (host is null || args.Length < 2)
        {
            return JsValue.Undefined;
        }

        var type = IdlMarshal.ToDomString(realm, args[0]);
        // DOM §addEventListener: flatten the options first (so a `capture` getter
        // runs) even if the callback is null. The listener may be a callable
        // (a function) OR any object with a callable `handleEvent` method; a null
        // or non-object callback adds nothing.
        var (capture, once, passiveOpt, signal) = ParseListenerOptions(realm, args.Length > 2 ? args[2] : JsValue.Undefined);
        if (signal is { Aborted: true } || !args[1].IsObject)
        {
            return JsValue.Undefined;
        }

        var passive = passiveOpt ?? DefaultPassiveValue(host, type);
        var listenerObj = args[1].AsObject;

        var registry = Registries.GetValue(host, _ => new ListenerRegistry());
        var key = (type, capture);
        var byListener = registry.GetOrCreate(key);
        if (byListener.ContainsKey(listenerObj))
        {
            return JsValue.Undefined;
        }

        // Create a delegate that re-enters the JS engine on dispatch. When
        // `once` is set, the host auto-removes its own entry; we clean up the
        // JS-side identity map inside the wrapper so a subsequent
        // addEventListener with the same listener re-registers cleanly.
        EventListener wrapper = null!;
        wrapper = ev =>
        {
            if (once)
            {
                byListener.Remove(listenerObj);
            }

            InvokeJsListener(realm, listenerObj, ev);
        };
        byListener[listenerObj] = wrapper;
        host.AddEventListener(type, wrapper, new AddEventListenerOptions(capture, once, passive));
        signal?.Add(_ =>
        {
            if (byListener.TryGetValue(listenerObj, out var current) && current == wrapper)
            {
                byListener.Remove(listenerObj);
                host.RemoveEventListener(type, wrapper, new RemoveEventListenerOptions(capture));
            }
        });
        return JsValue.Undefined;
    }

    private static JsValue RemoveListener(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var host = ResolveHost(thisV);
        if (host is null || args.Length < 2)
        {
            return JsValue.Undefined;
        }

        var type = IdlMarshal.ToDomString(realm, args[0]);
        // Flatten options (running any `capture` getter) before bailing on a
        // null/non-object callback, matching addEventListener.
        var options = args.Length > 2 ? args[2] : JsValue.Undefined;
        var capture = options.IsObject ? JsValue.ToBoolean(options.AsObject.Get("capture")) : JsValue.ToBoolean(options);
        if (!args[1].IsObject)
        {
            return JsValue.Undefined;
        }

        var listenerObj = args[1].AsObject;

        if (!Registries.TryGetValue(host, out var registry))
        {
            return JsValue.Undefined;
        }

        var key = (type, capture);
        var byListener = registry.TryGet(key);
        if (byListener is null)
        {
            return JsValue.Undefined;
        }

        if (!byListener.TryGetValue(listenerObj, out var wrapper))
        {
            return JsValue.Undefined;
        }

        byListener.Remove(listenerObj);
        host.RemoveEventListener(type, wrapper, new RemoveEventListenerOptions(capture));
        return JsValue.Undefined;
    }

    /// <summary>Dispatch a host-built event on the EventTarget backing a JS
    /// wrapper (e.g. HTMLElement.click()'s synthetic MouseEvent). Runs the same
    /// host listeners — including JS-bridged ones — as dispatchEvent.</summary>
    public static bool DispatchHostEvent(JsValue target, Event ev)
    {
        var host = ResolveHost(target);
        return host is not null && host.DispatchEvent(ev);
    }

    private static JsValue DispatchEvent(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var host = ResolveHost(thisV);
        if (host is null)
        {
            return JsValue.False;
        }

        if (args.Length == 0 || !TryGetHostEvent(args[0], out var ev))
        {
            throw new JsThrow(realm.NewTypeError("dispatchEvent requires an Event instance"));
        }

        // DOM §2.7 step 1: "If event's dispatch flag is set … throw InvalidStateError"
        if (ev.IsBeingDispatched)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError",
                "The event is already being dispatched.");
        }
        // DOM §2.7 step 2: "If event's initialized flag is not set … throw InvalidStateError"
        if (!ev.Initialized)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError",
                "The event has not been initialized (call initEvent first).");
        }

        if (ev is MouseEvent { Type: "click" } mouse)
        {
            mouse.ImageButtonPoint = host is Element { OwnerDocument: { } document } input
                && (mouse.ClientX != 0 || mouse.ClientY != 0) && HtmlImageElements.IsImageButton(input)
                && HtmlImageElements.CurrentImage(input) is not null
                && WindowBinding.LayoutHostForDocument(document) is { } layout
                && layout.TryConvertPoint(document, QuadBox.Border, input, QuadBox.Content, mouse.ClientX, mouse.ClientY, out var point)
                ? ((int)Math.Floor(point.X), (int)Math.Floor(point.Y)) : null;
        }

        try
        {
            return JsValue.Boolean(host.DispatchEvent(ev));
        }
        catch (InvalidOperationException ex)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", ex.Message);
        }
    }

    // ---- Helpers

    /// <summary>Pump a JS listener call. Synthesizes a VM if none is active so
    /// host-driven dispatches still work. Returns what a callable listener
    /// returned, or undefined when it threw or was a handleEvent object.</summary>
    internal static JsValue InvokeJsListener(JsRealm realm, JsObject listener, Event ev)
    {
        var slot = CurrentEvent.GetValue(realm, _ => new MutableJsValueSlot());
        var prevEvent = slot.Value;
        try
        {
            var vm = realm.ActiveVm ?? new JsVm(GetRuntimeForRealm(realm));
            var jsEvent = JsValue.Object(WrapHostEvent(realm, ev));
            // Legacy `window.event` (HTML §window.event): the event being
            // dispatched is exposed on the global for the duration of the call,
            // except to a listener inside a shadow tree [DOM inner invoke].
            if (!ev.InvocationTargetInShadowTree)
            {
                slot.Value = jsEvent;
            }

            // DOM §2.7 invoke: if the listener is callable, call it with `this`
            // set to the current target. Otherwise it must be an object with a
            // `handleEvent` method, which is re-fetched on every dispatch and
            // called with `this` set to the listener object itself.
            if (AbstractOperations.IsCallable(JsValue.Object(listener)))
            {
                JsValue thisVal = ev.CurrentTarget is null
                    ? JsValue.Undefined
                    : JsValue.Object(DomWrappers.Wrap(realm, ev.CurrentTarget));
                return AbstractOperations.Call(vm, JsValue.Object(listener), thisVal, new[] { jsEvent });
            }
            else
            {
                // Use the abstract Get so a `handleEvent` accessor getter actually
                // runs (and re-runs on every dispatch), per the DOM invoke step.
                var handle = AbstractOperations.Get(vm, listener, "handleEvent");
                if (AbstractOperations.IsCallable(handle))
                {
                    AbstractOperations.Call(vm, handle, JsValue.Object(listener), new[] { jsEvent });
                }
            }
        }
        catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
        {
            ev.ListenerThrew = true;
            ErrorReporting.ReportCallbackException(realm, ex, "Uncaught (in event listener)");
        }
        finally
        {
            // DOM §2.9 restores the current event after the callback has
            // returned, including the Web IDL callback's microtask checkpoint.
            try
            {
                if (JsVm.IsExecutionContextStackEmpty)
                {
                    CleanUpAfterRunningCallback(realm);
                }
            }
            finally
            {
                slot.Value = prevEvent;
            }
        }

        return JsValue.Undefined;
    }

    // HTML "clean up after running a callback": a listener the host invoked
    // with no script running gets its own microtask checkpoint. Kept out of
    // InvokeJsListener so the recursive dispatch path does not grow its frame.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CleanUpAfterRunningCallback(JsRealm realm)
    {
        if (WindowBinding.RuntimeForRealm(realm) is { } runtime)
        {
            runtime.WithActiveVm(static () => { });
        }
    }

    /// <summary>HTML "report an exception" for a value thrown by script
    /// outside a JS stack, such as <c>reportError(e)</c>.</summary>
    internal static void ReportException(JsRealm realm, JsValue error, string consolePrefix)
        => ErrorReporting.Report(realm, error, null, consolePrefix);

    /// <summary>Resolve the runtime that owns the given realm. <see cref="JsRuntime"/>
    /// does not expose itself on the realm directly, so we stash it on install.</summary>
    private static JsRuntime GetRuntimeForRealm(JsRealm realm)
        => WindowBinding.RuntimeForRealm(realm) ?? throw new InvalidOperationException(
            "Cannot synthesize a VM: realm has no associated JsRuntime. Was WindowBinding.Install ever called?");

    internal static JsObject WrapHostEvent(JsRealm realm, Event ev)
    {
        // Return the canonical wrapper if this host event already has one (e.g.
        // a JS-constructed event passed to dispatchEvent) so listeners and
        // window.event observe the same object identity.
        if (EventWrappers.TryGetValue(ev, out var existing))
        {
            return existing;
        }

        if (IdlInterfaces.IsBound(realm, ev))
        {
            return IdlInterfaces.Wrap(realm, ev).AsObject;
        }

        // When the host event is a CustomEvent that originated from JS (and
        // was therefore a JsCustomEventWrapper), we need to preserve the JS
        // detail value. The listener wrapper for the JS-created custom event
        // IS itself the JsCustomEventWrapper stored in the runtime.  We walk
        // the realm's custom event registry to find it, but the simplest
        // approach is: wrap a fresh JsCustomEventWrapper when the host event
        // is a CustomEvent so the listener sees `e.detail`.
        if (ev is CustomEvent ce)
        {
            var ceProto = GetCustomEventProto(realm);
            // Try to locate the JS detail value that was stored when the event
            // was constructed. We stash it in CustomEventDetailCache.
            var detail = CustomEventDetailCache.TryGetValue(ce, out var box) ? box.Value : JsValue.Null;
            return Track(realm, new JsCustomEventWrapper(ceProto ?? realm.EventPrototype ?? realm.ObjectPrototype, ce, detail));
        }
        return Track(realm, new JsEventWrapper(realm.EventPrototype ?? realm.ObjectPrototype, ev));
    }

    // Cache: CustomEvent → JsValue detail. Populated when JS constructs new CustomEvent(...).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CustomEvent, JsValueBox>
        CustomEventDetailCache = new();

    internal static void CacheCustomEventDetail(CustomEvent ev, JsValue detail)
    {
        CustomEventDetailCache.GetValue(ev, _ => new JsValueBox(detail));
    }

    private static JsObject? GetCustomEventProto(JsRealm realm)
    {
        // The CustomEvent prototype is stored as the prototype of any
        // JsCustomEventWrapper in this realm — we retrieve it via the
        // global "CustomEvent" constructor's .prototype property.
        var customEvCtor = realm.GlobalObject.Get("CustomEvent");
        if (customEvCtor.IsObject)
        {
            var proto = customEvCtor.AsObject.Get("prototype");
            if (proto.IsObject)
            {
                return proto.AsObject;
            }
        }
        return null;
    }

    internal static bool TryGetHostEvent(JsValue v, out Event ev)
    {
        if (v.IsObject && v.AsObject is JsEventWrapper w) { ev = w.HostEvent; return true; }
        ev = IdlInterfaces.Unwrap<Event>(v)!;
        return ev is not null;
    }

    private static JsValue HostEventOr(JsValue thisV, Func<Event, JsValue> read, JsValue fallback)
        => TryGetHostEvent(thisV, out var e) ? read(e) : fallback;

    // passive is null when the `passive` member was omitted/undefined, so the
    // caller can substitute the DOM default-passive value.
    private static (bool capture, bool once, bool? passive, AbortSignalObject? signal) ParseListenerOptions(JsRealm realm, JsValue opt)
    {
        // DOM §flatten options: an object form reads capture/once/passive; any
        // other value (boolean, number, string, …) is coerced to the capture
        // boolean (e.g. 2.3 → true, "" → false).
        if (opt.IsObject)
        {
            var o = opt.AsObject;
            var capture = JsValue.ToBoolean(o.Get("capture"));
            var once = JsValue.ToBoolean(o.Get("once"));
            var passiveVal = o.Get("passive");
            var signalVal = o.Get("signal");
            AbortSignalObject? signal = signalVal.IsUndefined
                ? null
                : signalVal.IsObject && signalVal.AsObject is AbortSignalObject s
                    ? s
                    : throw new JsThrow(realm.NewTypeError("Failed to read the 'signal' property from 'AddEventListenerOptions': The provided value is not of type 'AbortSignal'."));
            return (capture, once, passiveVal.IsUndefined ? null : JsValue.ToBoolean(passiveVal), signal);
        }
        if (opt.IsUndefined || opt.IsNull)
        {
            return (false, false, null, null);
        }

        return (JsValue.ToBoolean(opt), false, null, null);
    }

    /// <summary>DOM "default passive value": touch/wheel listeners on the Window,
    /// the Document, the document element, or the body element are passive by
    /// default. Everything else defaults to non-passive.</summary>
    private static bool DefaultPassiveValue(EventTarget host, string type)
    {
        if (type is not ("touchstart" or "touchmove" or "wheel" or "mousewheel"))
        {
            return false;
        }

        if (WindowTargets.TryGetValue(host, out _))
        {
            return true;
        }

        if (host is Document)
        {
            return true;
        }

        if (host is Node node)
        {
            var doc = node.OwnerDocument;
            if (doc is not null && (ReferenceEquals(doc.DocumentElement, node) || ReferenceEquals(doc.Body, node)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Defines a Web IDL operation. Unlike ECMAScript built-in methods,
    /// operations are enumerable (Web IDL §3.7.7).</summary>
    internal static void DefineMethod(JsRealm realm, JsObject target, string name,
        Func<JsValue, JsValue[], JsValue> body, int length)
    {
        var fn = new JsNativeFunction(realm, name, length, body, isConstructor: false);
        target.DefineOwnProperty(name, IdlOperationProperty(JsValue.Object(fn)));
    }

    /// <summary>Web IDL §3.7.7: the property that holds a regular or static operation.</summary>
    internal static PropertyDescriptor IdlOperationProperty(JsValue function) =>
        PropertyDescriptor.Data(function, writable: true, enumerable: true, configurable: true);

    internal static void DefineAccessor(JsRealm realm, JsObject target, string name,
        Func<JsValue, JsValue[], JsValue> getter,
        Func<JsValue, JsValue[], JsValue>? setter = null)
    {
        target.DefineNativeAccessor(realm, name, getter, setter);
    }

    // ---- HTML §8.1.8 — IDL event handler attributes (onload, onerror, …)

    internal static void DefineEventHandlerAccessor<T>(JsRealm realm, JsObject prototype, string name, string type)
        where T : EventTarget
    {
        var attribute = "on" + type;
        IdlInterfaces.Accessor(realm, prototype, attribute,
            receiver => EventHandlers.Get(IdlMarshal.Receiver<T>(realm, receiver, name, attribute), type),
            (receiver, value) => EventHandlers.Set(realm, IdlMarshal.Receiver<T>(realm, receiver, name, attribute), type, value, false));
    }

    /// <summary>Define an <c>on&lt;type&gt;</c> event-handler accessor pair on a
    /// wrapper prototype (HTML §8.1.8.2). The value lives in
    /// <see cref="EventHandlers"/>, shared with the content attribute.</summary>
    internal static void DefineEventHandlerAccessor(JsRealm realm, JsObject proto, string type, bool reflectWindow)
    {
        (JsRealm Realm, EventTarget Host, bool OnWindow)? Target(JsValue receiver)
        {
            if (reflectWindow && DomWrappers.UnwrapElement(receiver) is
                { Namespace: Element.HtmlNamespace, LocalName: "body" or "frameset" } element)
            {
                return element.OwnerDocument is { } doc && WindowBinding.ActiveRealm(realm, doc) is { } active
                    && ResolveHost(JsValue.Object(active.GlobalObject)) is { } window
                    ? (active, window, true) : null;
            }

            return ResolveHost(receiver) is { } host
                ? (realm, host, receiver.IsObject && ReferenceEquals(receiver.AsObject, realm.GlobalObject))
                : null;
        }

        DefineAccessor(realm, proto, "on" + type,
            getter: (thisV, _) => Target(thisV) is { } target ? EventHandlers.Get(target.Host, type) : JsValue.Null,
            setter: (thisV, args) =>
            {
                if (Target(thisV) is { } target)
                {
                    EventHandlers.Set(target.Realm, target.Host, type, args.Length > 0 ? args[0] : JsValue.Undefined, target.OnWindow);
                }

                return JsValue.Undefined;
            });
    }
}

/// <summary>JS wrapper for a host <see cref="Event"/>. Identity is the spec
/// [[HostEvent]] slot — accessor methods read directly off it.</summary>
internal class JsEventWrapper : JsObject
{
    public Event HostEvent { get; }
    /// <summary>The raw JS init dictionary the event was constructed with, kept so
    /// subtype accessors (view/buttons/deltaX/isComposing/location/data, …) that
    /// have no host-class slot can read their value back. Undefined when none was
    /// supplied (e.g. legacy createEvent or host-synthesized events).</summary>
    public JsValue InitDict { get; }
    public JsEventWrapper(JsObject proto, Event hostEvent) : base(proto)
    {
        HostEvent = hostEvent;
        InitDict = JsValue.Undefined;
    }
    public JsEventWrapper(JsObject proto, Event hostEvent, JsValue initDict) : base(proto)
    {
        HostEvent = hostEvent;
        InitDict = initDict;
    }
}

/// <summary>Wrapper for <c>CustomEvent</c> that carries a JS-value
/// <c>detail</c> slot alongside the host event object.</summary>
internal sealed class JsCustomEventWrapper : JsEventWrapper
{
    // Settable so legacy initCustomEvent(type, …, detail) can (re)assign it.
    public JsValue Detail { get; set; }
    public JsCustomEventWrapper(JsObject proto, CustomEvent hostEvent, JsValue detail)
        : base(proto, hostEvent) { Detail = detail; }
}

/// <summary>Per-target listener bookkeeping. Listeners are mapped from the
/// JS listener object to its host-side delegate so removeEventListener can
/// find the same wrapper to detach.</summary>
internal sealed class ListenerRegistry
{
    private readonly Dictionary<(string Type, bool Capture), Dictionary<JsObject, EventListener>> _byKey = new();

    public Dictionary<JsObject, EventListener> GetOrCreate((string Type, bool Capture) key)
    {
        if (!_byKey.TryGetValue(key, out var map))
        {
            map = new Dictionary<JsObject, EventListener>(ReferenceEqualityComparer.Instance);
            _byKey[key] = map;
        }
        return map;
    }

    public Dictionary<JsObject, EventListener>? TryGet((string Type, bool Capture) key)
        => _byKey.TryGetValue(key, out var map) ? map : null;
}

/// <summary>A bare host <see cref="EventTarget"/> used when JS constructs
/// <c>new EventTarget()</c> directly (i.e. not attached to a DOM node).</summary>
internal sealed class InMemoryEventTarget : EventTarget { }

/// <summary>Boxing wrapper so <see cref="JsValue"/> (a struct) can be stored
/// in a <see cref="System.Runtime.CompilerServices.ConditionalWeakTable{TKey,TValue}"/>
/// (which requires reference-type values).</summary>
internal sealed class JsValueBox
{
    public JsValue Value { get; }
    public JsValueBox(JsValue v) { Value = v; }
}

/// <summary>A mutable single-value slot for a <see cref="JsValue"/>, used as the
/// per-realm legacy <c>window.event</c> holder.</summary>
internal sealed class MutableJsValueSlot
{
    public JsValue Value { get; set; } = JsValue.Undefined;
}
