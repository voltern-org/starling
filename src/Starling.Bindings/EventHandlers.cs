// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// HTML §8.1.8.1 event handlers. Each (event target, event name) pair has one
/// handler, shared by the <c>on*</c> IDL attribute and the content attribute.
/// The content attribute stores a raw uncompiled handler, which compiles when
/// the handler is first read or dispatched.
/// </summary>
internal static class EventHandlers
{
    private const string WindowErrorParameters = "event, source, lineno, colno, error";

    // HTML §8.1.8.2 "Window-reflecting body element event handler set". The
    // WindowEventHandlers names come from HTMLBodyElement.prototype.
    private static readonly string[] WindowReflectingGlobalHandlers = ["blur", "error", "focus", "load", "resize", "scroll"];

    private sealed class Handler
    {
        public required JsRealm Realm;
        public required bool OnWindow;
        // Exactly one of Callback and RawBody holds the value. Both empty means null.
        public JsValue Callback = JsValue.Null;
        public string? RawBody;
        // The element whose content attribute set RawBody; null for a body
        // attribute that sets a Window handler.
        public Element? RawElement;
        public Document? RawDocument;
        public EventListener? Listener;
    }

    private sealed class HandlerNames
    {
        public required HashSet<string> Html;
        // EME §7.1 requires the encrypted media handlers as content attributes of media elements.
        public required HashSet<string> Media;
        public required HashSet<string> WindowReflecting;
        public required HashSet<string> Svg;
        public required HashSet<string> MathMl;
        public string[]? ContentAttributes;
    }

    private static readonly ConditionalWeakTable<EventTarget, Dictionary<string, Handler>> Handlers = new();
    private static readonly ConditionalWeakTable<JsRealm, HandlerNames> Names = new();

    /// <summary>Makes <paramref name="realm"/> handle the event handler content
    /// attributes of <paramref name="document"/>: those set before this call
    /// and every later change.</summary>
    public static void Attach(JsRealm realm, Document document)
    {
        var names = new HandlerNames
        {
            Html = HandlerTypes(realm, "HTMLElement"),
            Media = HandlerTypes(realm, "HTMLMediaElement"),
            WindowReflecting = [.. WindowReflectingGlobalHandlers, .. HandlerTypes(realm, "HTMLBodyElement")],
            Svg = HandlerTypes(realm, "SVGElement"),
            MathMl = HandlerTypes(realm, "MathMLElement"),
        };
        Names.AddOrUpdate(realm, names);
        var pending = document.AttachEventHandlerAttributes((element, name) => AttributeChanged(realm, element, name));
        foreach (var (element, name) in pending)
        {
            if (ReferenceEquals(element.OwnerDocument, document))
            {
                AttributeChanged(realm, element, name);
            }
        }
    }

    /// <summary>True when <paramref name="localName"/> is an event handler content
    /// attribute of elements in <paramref name="elementNamespace"/>.</summary>
    internal static bool IsContentAttribute(JsRealm realm, string elementNamespace, string localName)
    {
        if (!localName.StartsWith("on", StringComparison.Ordinal) || !Names.TryGetValue(realm, out var names))
        {
            return false;
        }

        var type = localName[2..];
        var known = elementNamespace switch
        {
            Element.HtmlNamespace => names.Html,
            "http://www.w3.org/2000/svg" => names.Svg,
            "http://www.w3.org/1998/Math/MathML" => names.MathMl,
            _ => null,
        };
        return known?.Contains(type) == true || (elementNamespace == Element.HtmlNamespace && names.Media.Contains(type));
    }

    /// <summary>The local name of every event handler content attribute of
    /// <paramref name="realm"/>, in any namespace.</summary>
    internal static IReadOnlyCollection<string> ContentAttributeNames(JsRealm realm)
    {
        if (!Names.TryGetValue(realm, out var names))
        {
            return [];
        }

        return names.ContentAttributes ??=
        [
            .. new[] { names.Html, names.Media, names.WindowReflecting, names.Svg, names.MathMl }
                .SelectMany(static types => types).Distinct(StringComparer.Ordinal).Select(static type => "on" + type),
        ];
    }

    private static HashSet<string> HandlerTypes(JsRealm realm, string interfaceName)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (realm.GlobalObject.GetOwnPropertyDescriptor(interfaceName)?.Value is not { IsObject: true } ctor
            || ctor.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is not { IsObject: true } proto)
        {
            return types;
        }

        foreach (var key in proto.AsObject.OwnPropertyKeys)
        {
            if (key.IsString && key.AsString is { } name && name.StartsWith("on", StringComparison.Ordinal)
                && proto.AsObject.GetOwnPropertyDescriptor(name) is { IsAccessor: true })
            {
                types.Add(name[2..]);
            }
        }

        return types;
    }

    /// <summary>HTML §8.1.8.1 attribute change steps for an event handler
    /// content attribute: set the handler to a raw uncompiled handler, or to
    /// null when the attribute was removed.</summary>
    private static void AttributeChanged(JsRealm realm, Element element, string localName)
    {
        if (!Names.TryGetValue(realm, out var names))
        {
            return;
        }

        var type = localName[2..];
        var known = element.Namespace switch
        {
            Element.HtmlNamespace => names.Html,
            "http://www.w3.org/2000/svg" => names.Svg,
            "http://www.w3.org/1998/Math/MathML" => names.MathMl,
            _ => null,
        };
        var onWindow = element is { Namespace: Element.HtmlNamespace, LocalName: "body" or "frameset" }
            && names.WindowReflecting.Contains(type);
        var media = element is { Namespace: Element.HtmlNamespace, LocalName: "audio" or "video" } && names.Media.Contains(type);
        if (!onWindow && !media && known?.Contains(type) != true)
        {
            return;
        }

        EventTarget? host = element;
        if (onWindow)
        {
            // HTML §8.1.8.1 "determine the target of an event handler".
            host = element.OwnerDocument is { } doc && WindowBinding.ActiveRealm(realm, doc) is { } active
                ? EventTargetBinding.ResolveHost(JsValue.Object(active.GlobalObject))
                : null;
            if (host is null)
            {
                return;
            }

            realm = WindowBinding.ActiveRealm(realm, element.OwnerDocument!)!;
        }

        var value = element.GetAttributeNS(null, localName);
        if (value is null)
        {
            Deactivate(host, type);
            return;
        }

        var handler = Slot(host, type, realm, onWindow);
        handler.Callback = JsValue.Null;
        handler.RawBody = value;
        handler.RawElement = onWindow ? null : element;
        handler.RawDocument = element.OwnerDocument;
        Activate(host, type, handler);
    }

    /// <summary>The IDL attribute getter: HTML §8.1.8.1 "getting the current
    /// value of the event handler".</summary>
    public static JsValue Get(EventTarget host, string type)
        => Handlers.TryGetValue(host, out var map) && map.TryGetValue(type, out var handler)
            ? CurrentValue(type, handler)
            : JsValue.Null;

    /// <summary>Web IDL [LegacyTreatNonObjectAsNull] preserves objects even when they are not callable.</summary>
    public static void Set(JsRealm realm, EventTarget host, string type, JsValue value, bool onWindow)
    {
        if (!value.IsObject)
        {
            Deactivate(host, type);
            return;
        }

        var handler = Slot(host, type, realm, onWindow);
        handler.Realm = realm;
        handler.Callback = value;
        handler.RawBody = null;
        handler.RawElement = null;
        handler.RawDocument = null;
        Activate(host, type, handler);
    }

    private static Handler Slot(EventTarget host, string type, JsRealm realm, bool onWindow)
    {
        var map = Handlers.GetValue(host, _ => new Dictionary<string, Handler>(StringComparer.Ordinal));
        if (!map.TryGetValue(type, out var handler))
        {
            handler = new Handler { Realm = realm, OnWindow = onWindow };
            map[type] = handler;
        }

        return handler;
    }

    // HTML §8.1.8.1 "activate an event handler": the listener is added once, the
    // first time the handler becomes non-null, so it keeps that position.
    private static void Activate(EventTarget host, string type, Handler handler)
    {
        if (handler.Listener is not null)
        {
            return;
        }

        handler.Listener = ev => Process(host, type, ev);
        host.AddEventListener(type, handler.Listener, new AddEventListenerOptions(Capture: false, Once: false, Passive: false));
    }

    /// <summary>HTML §8.1.8.1 "erase all event listeners and handlers": every
    /// handler of <paramref name="target"/> becomes null and every listener is
    /// removed.</summary>
    public static void Erase(EventTarget target)
    {
        Handlers.Remove(target);
        target.RemoveAllEventListeners();
    }

    // HTML §8.1.8.1 "deactivate an event handler".
    private static void Deactivate(EventTarget host, string type)
    {
        if (!Handlers.TryGetValue(host, out var map) || !map.Remove(type, out var handler))
        {
            return;
        }

        if (handler.Listener is { } listener)
        {
            host.RemoveEventListener(type, listener, new RemoveEventListenerOptions(Capture: false));
        }
    }

    private static JsValue CurrentValue(string type, Handler handler)
    {
        if (handler.RawBody is not { } body)
        {
            return handler.Callback;
        }

        // Scripting is disabled for a document without a browsing context or
        // whose sandbox blocks scripts, so its handlers stay raw and do not run.
        var document = handler.RawElement?.OwnerDocument ?? handler.RawDocument;
        var realm = handler.RawElement is null
            ? handler.Realm
            : document is null ? null : WindowBinding.ActiveRealm(handler.Realm, document);
        if (realm is null || document is null || DocumentSandboxing.ScriptingDisabled(document))
        {
            return JsValue.Null;
        }

        // HTML "getting the current value of the event handler" step 1.3: CSP may block the attribute.
        if (handler.RawElement is { } attributeOwner && !InlineCsp.AllowsEventHandler(attributeOwner, body))
        {
            handler.Callback = JsValue.Null;
            handler.RawBody = null;
            handler.RawElement = null;
            handler.RawDocument = null;
            return JsValue.Null;
        }

        // The scope chain is the global environment, then the document, the
        // form owner of a form-associated element, and the element.
        JsObject[] scopes = [];
        if (handler.RawElement is { } element)
        {
            var form = element.Namespace == Element.HtmlNamespace
                && (HtmlFormControls.IsFormControl(element) || element.LocalName == "img")
                ? HtmlFormControls.FormOwner(element)
                : null;
            scopes = form is null
                ? [DomWrappers.Wrap(realm, document), DomWrappers.Wrap(realm, element)]
                : [DomWrappers.Wrap(realm, document), DomWrappers.Wrap(realm, form), DomWrappers.Wrap(realm, element)];
        }

        var parameters = handler.OnWindow && type == "error" ? WindowErrorParameters : "event";
        try
        {
            handler.Callback = JsValue.Object(FunctionCtor.CreateScopedFunction(
                realm, "on" + type, parameters, body, scopes, WindowBinding.UrlFor(realm, document)));
        }
        catch (JsThrow ex)
        {
            handler.Callback = JsValue.Null;
            handler.RawBody = null;
            handler.RawElement = null;
            EventTargetBinding.ReportException(realm, ex.Value, "Uncaught");
            return JsValue.Null;
        }

        handler.Realm = realm;
        handler.RawBody = null;
        handler.RawElement = null;
        handler.RawDocument = null;
        return handler.Callback;
    }

    // HTML §8.1.8.1 "the event handler processing algorithm".
    private static void Process(EventTarget host, string type, Event ev)
    {
        if (!Handlers.TryGetValue(host, out var map) || !map.TryGetValue(type, out var handler))
        {
            return;
        }

        var callback = CurrentValue(type, handler);
        if (!AbstractOperations.IsCallable(callback))
        {
            return;
        }

        // An ErrorEvent at a global calls onerror with five arguments, and a
        // true result cancels it.
        if (handler.OnWindow
            && ErrorReporting.TryInvokeGlobalOnError(handler.Realm, handler.Realm.GlobalObject, type, callback, ev))
        {
            return;
        }

        var returned = EventTargetBinding.InvokeJsListener(handler.Realm, callback.AsObject, ev);
        var cancel = handler.OnWindow && type == "beforeunload"
            ? !returned.IsNullish
            : returned.Kind == JsValueKind.Boolean && !JsValue.ToBoolean(returned);
        if (cancel)
        {
            ev.PreventDefault();
        }

        // [HTML] "process an event handler": a beforeunload result also becomes
        // the event's returnValue unless a listener already set one.
        if (cancel && ev is BeforeUnloadEvent { ReturnValue.Length: 0 } beforeUnload && handler.OnWindow)
        {
            try
            {
                beforeUnload.ReturnValue = IdlMarshal.ToDomString(handler.Realm, returned);
            }
            catch (JsThrow ex)
            {
                ErrorReporting.Report(handler.Realm, ex.Value, ex, "Uncaught");
            }
        }
    }
}
