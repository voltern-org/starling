// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.ServerSentEvents;
using Starling.Net.WebSockets;

namespace Starling.Bindings;

/// <summary>
/// Installs <c>WebSocket</c>, <c>CloseEvent</c> and <c>EventSource</c> against
/// the page's <see cref="StarlingHttpClient"/>. Network results arrive on the
/// thread pool and reach script as tasks on the session's task queue, in order.
/// </summary>
/// <remarks>
/// Idle rule: a page counts as busy (<see cref="FetchBinding.HasPendingFetches"/>)
/// only during bounded network phases: a WebSocket opening or closing
/// handshake, and an EventSource request until its response headers arrive.
/// An open socket or stream, and the wait before an EventSource reconnects,
/// do not hold the page busy. They can stay open for the life of the page, so
/// counting them would keep a session that waits for idle from ever settling.
/// Messages that arrive later are still delivered when the host pumps the
/// session.
/// </remarks>
public static class WebSocketBinding
{
    internal sealed class PageNetwork(ScriptTaskHost host, Document document)
    {
        public ScriptTaskHost Host { get; } = host;
        public Document Document { get; } = document;
    }

    private static readonly ConditionalWeakTable<JsRealm, PageNetwork> Pages = [];
    private static readonly ConditionalWeakTable<JsRuntime, CancellationTokenSource> Lifetimes = [];

    public static void Install(JsRuntime runtime, StarlingHttpClient client, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(document);

        var realm = runtime.Realm;
        if (Pages.TryGetValue(realm, out _))
        {
            return;
        }

        var lifetime = Lifetimes.GetValue(runtime, static _ => new CancellationTokenSource()).Token;
        var host = new ScriptTaskHost(client, task => PostTask(realm, lifetime, task), () => FetchBinding.TrackFetch(runtime), lifetime);
        Pages.Add(realm, new PageNetwork(host, document));

        WebSocketsBindings.Install(realm);
        ServerSentEventsBindings.Install(realm);
        IdlInterfaces.RegisterWrapper<ScriptWebSocket>(realm, NewEventTargetWrapper);
        IdlInterfaces.RegisterWrapper<ScriptEventSource>(realm, NewEventTargetWrapper);
        Generated.DeclarativeMembersGenerated.Install(realm, "WebSocket");
        Generated.DeclarativeMembersGenerated.Install(realm, "EventSource");

        // The generator leaves onmessage to code on non-HTML interfaces because
        // the name is also a Window-reflecting body handler.
        EventTargetBinding.DefineEventHandlerAccessor(realm, IdlInterfaces.ExistingPrototype(realm, "WebSocket"), "message", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, IdlInterfaces.ExistingPrototype(realm, "EventSource"), "message", reflectWindow: false);

        IdlInterfaces.PlatformObject NewEventTargetWrapper(JsObject prototype, object implementation)
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        }
    }

    /// <summary>Stops every socket and event source of the runtime's page.
    /// They post no further tasks.</summary>
    public static void Shutdown(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (Lifetimes.TryGetValue(runtime, out var lifetime))
        {
            lifetime.Cancel();
        }
    }

    /// <summary>Canceled when <see cref="Shutdown"/> stops the runtime's page.</summary>
    internal static CancellationToken Lifetime(JsRuntime runtime) =>
        Lifetimes.GetValue(runtime, static _ => new CancellationTokenSource()).Token;

    internal static PageNetwork Page(JsRealm realm) =>
        Pages.TryGetValue(realm, out var page) ? page : throw new InvalidOperationException("WebSocket is not installed in this realm.");

    private static void PostTask(JsRealm realm, CancellationToken lifetime, Action task) =>
        WindowEventLoop.Post(realm, () =>
        {
            if (!lifetime.IsCancellationRequested)
            {
                task();
            }
        });


    internal static EventTarget Target(JsRealm realm, object implementation) =>
        EventTargetBinding.ResolveHost(IdlInterfaces.Wrap(realm, implementation))
            ?? throw new InvalidOperationException("The wrapper has no event target.");

    internal static void Fire(EventTarget target, Event ev)
    {
        ev.IsTrusted = true;
        target.DispatchEvent(ev);
    }
}

internal static partial class WebSocketsBindings
{
    private static partial Func<CloseEvent> ConstructCloseEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "CloseEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "CloseEventInit");
        var initValue = init is null ? JsValue.Undefined : JsValue.Object(init);
        var eventInit = EventTargetBinding.ReadInit(initValue);
        var code = IdlMarshal.DictionaryMember(realm, init, "code");
        var reason = IdlMarshal.DictionaryMember(realm, init, "reason");
        var wasClean = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "wasClean"));
        var codeValue = code.IsUndefined ? 0 : IdlMarshal.ToUnsignedShort(realm, code);
        var reasonValue = reason.IsUndefined ? "" : IdlMarshal.ToUsvString(realm, reason);
        return () => new CloseEvent(type, eventInit)
        {
            WasClean = wasClean,
            Code = (ushort)codeValue,
            Reason = reasonValue,
        };
    }

    private static partial Func<ScriptWebSocket> ConstructWebSocket(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "WebSocket", "constructor");
        var url = IdlMarshal.ToUsvString(realm, args[0]);
        var protocols = ToProtocols(realm, IdlMarshal.Argument(args, 1));
        return () =>
        {
            var page = WebSocketBinding.Page(realm);
            var target = WebSocketTarget.Parse(url, page.Document.BaseUrl, protocols);
            if (target.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", target.Error);
            }

            ScriptWebSocket? socket = null;
            socket = ScriptWebSocket.Open(target.Value, EnvironmentOrigins.Of(realm, page.Document).Serialize(), EnvironmentPolicies.ForRequest(realm, page.Document), page.Host,
                ev => Dispatch(realm, socket!, ev));
            return socket;
        };
    }

    private static partial JsValue WebSocketSend(JsRealm realm, ScriptWebSocket self, JsValue[] args)
    {
        var data = args[0];
        bool sent;
        if (IdlInterfaces.Unwrap<WebBlob>(data) is { } blob)
        {
            sent = self.TrySend(blob.Bytes);
        }
        else if (data.IsObject && data.AsObject is JsArrayBuffer { IsShared: false } or JsDataView { Buffer.IsShared: false } or JsTypedArray { Buffer.IsShared: false })
        {
            sent = self.TrySend(IdlMarshal.ToBufferSource(realm, data).ReadBytes.ToArray());
        }
        else
        {
            sent = self.TrySend(IdlMarshal.ToUsvString(realm, data));
        }

        return sent ? JsValue.Undefined : throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'send' on 'WebSocket': Still in CONNECTING state.");
    }

    private static partial JsValue WebSocketClose(JsRealm realm, ScriptWebSocket self, JsObject wrapper, int? code, string? reason) =>
        self.Close(code, reason) switch
        {
            WebSocketCloseRejection.InvalidCode => throw DomExceptionBinding.Throw(realm, "InvalidAccessError",
                $"Failed to execute 'close' on 'WebSocket': The close code must be either 1000, or between 3000 and 4999. {code} is neither."),
            WebSocketCloseRejection.ReasonTooLong => throw DomExceptionBinding.Throw(realm, "SyntaxError",
                "Failed to execute 'close' on 'WebSocket': The close reason must not be greater than 123 UTF-8 bytes."),
            _ => JsValue.Undefined,
        };

    // Web IDL union conversion for (DOMString or sequence<DOMString>): an
    // object with an iterator is a sequence, anything else is a string.
    private static List<string> ToProtocols(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return [];
        }

        if (value.IsObject)
        {
            var vm = realm.ActiveVm;
            var method = AbstractOperations.GetMethod(vm, value, Js.Intrinsics.SymbolCtor.Iterator);
            if (!method.IsNullish)
            {
                var list = new List<string>();
                var iterator = AbstractOperations.GetIterator(realm, vm, value);
                while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
                {
                    list.Add(IdlMarshal.ToDomString(realm, AbstractOperations.IteratorValue(vm, step)));
                }

                return list;
            }
        }

        return [IdlMarshal.ToDomString(realm, value)];
    }

    private static void Dispatch(JsRealm realm, ScriptWebSocket socket, WebSocketEvent ev)
    {
        var target = WebSocketBinding.Target(realm, socket);
        switch (ev)
        {
            case WebSocketEvent.Opened:
                WebSocketBinding.Fire(target, new Event("open"));
                break;
            case WebSocketEvent.TextMessage text:
                MessagingBinding.DispatchMessage(realm, target, "message", JsValue.String(text.Data), socket.Origin, "");
                break;
            case WebSocketEvent.BinaryMessage binary:
                var data = socket.BinaryType == BinaryType.Blob
                    ? IdlInterfaces.Wrap(realm, new WebBlob(binary.Data, ""))
                    : JsValue.Object(Js.Intrinsics.ArrayBufferCtor.FromBytes(realm, binary.Data));
                MessagingBinding.DispatchMessage(realm, target, "message", data, socket.Origin, "");
                break;
            case WebSocketEvent.Failed:
                WebSocketBinding.Fire(target, new Event("error"));
                WebSocketBinding.Fire(target, new CloseEvent("close") { WasClean = false, Code = 1006 });
                break;
            case WebSocketEvent.Closed closed:
                WebSocketBinding.Fire(target, new CloseEvent("close") { WasClean = closed.WasClean, Code = closed.Code, Reason = closed.Reason });
                break;
        }
    }
}

internal static partial class ServerSentEventsBindings
{
    private static partial Func<ScriptEventSource> ConstructEventSource(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "EventSource", "constructor");
        var url = IdlMarshal.ToUsvString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "EventSourceInit");
        var withCredentials = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "withCredentials"));
        return () =>
        {
            var page = WebSocketBinding.Page(realm);
            var created = ScriptEventSource.Create(url, page.Document.BaseUrl, withCredentials);
            if (created.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", created.Error);
            }

            var source = created.Value;
            var referrer = WindowBinding.ReferrerSource(realm, page.Document);
            source.Connect(page.Host, EnvironmentOrigins.Of(realm, page.Document), EnvironmentPolicies.ForRequest(realm, page.Document),
                EnvironmentLocalFiles.Of(realm, page.Document), new Net.Fetch.FetchReferrer(referrer, Js.Hosting.DocumentReferrers.PolicyOf(page.Document)),
                ServiceWorkerFetch.ForRealm(realm), ev => Dispatch(realm, source, ev));
            return source;
        };
    }

    private static void Dispatch(JsRealm realm, ScriptEventSource source, EventSourceEvent ev)
    {
        var target = WebSocketBinding.Target(realm, source);
        switch (ev)
        {
            case EventSourceEvent.Opened:
                WebSocketBinding.Fire(target, new Event("open"));
                break;
            case EventSourceEvent.Errored:
                WebSocketBinding.Fire(target, new Event("error"));
                break;
            case EventSourceEvent.Message message:
                MessagingBinding.DispatchMessage(realm, target, message.Type, JsValue.String(message.Data), message.Origin, message.LastEventId);
                break;
        }
    }
}
