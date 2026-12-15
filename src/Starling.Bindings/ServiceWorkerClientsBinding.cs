// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings.Streams;
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Bindings;

/// <summary>Service Workers §4.2 <c>Client</c>: a window or dedicated worker that a service worker sees.</summary>
internal abstract class ServiceWorkerClientHandle
{
    public abstract string Id { get; }

    public abstract string Url { get; }

    /// <summary>The <c>ClientType</c> value: <c>window</c> or <c>worker</c>.</summary>
    public abstract string Type { get; }

    /// <summary>The <c>FrameType</c> value. A worker is <c>none</c>.</summary>
    public abstract string FrameType { get; }
}

/// <summary>Service Workers §4.2.10 <c>WindowClient</c>.</summary>
internal sealed class WindowClientHandle : ServiceWorkerClientHandle
{
    public WindowClientHandle(ServiceWorkerEnvironment window)
    {
        Window = window;
        var document = WindowBinding.AssociatedDocument(window.Realm);
        Hidden = document.Hidden;
        Focused = HtmlFocus.HasFocus(document);
    }

    public ServiceWorkerEnvironment Window { get; }

    public bool Hidden { get; }

    public bool Focused { get; }

    public override string Id => Window.Id;

    public override string Url => Window.CreationUrl.ToString();

    public override string Type => "window";

    public override string FrameType => Window.AncestorOrigins.Count > 0 ? "nested" : "top-level";
}

/// <summary>A dedicated worker as a service worker's <c>Client</c>.</summary>
internal sealed class WorkerClientHandle(DedicatedWorkerServiceWorkers worker) : ServiceWorkerClientHandle
{
    public DedicatedWorkerServiceWorkers Worker { get; } = worker;

    public override string Id => Worker.ClientId;

    public override string Url => Worker.Url.ToString();

    public override string Type => "worker";

    public override string FrameType => "none";
}

/// <summary>Service Workers §4.3 <c>Clients</c>.</summary>
internal sealed class ServiceWorkerClientsHandle;

/// <summary>Service Workers §4.5 <c>FetchEvent</c>.</summary>
internal sealed class FetchEventHost(string type, EventInit init) : ExtendableEventHost(type, init)
{
    public JsValue Request { get; init; } = JsValue.Null;

    public string ClientId { get; init; } = "";

    public string ResultingClientId { get; init; } = "";

    public required string ReplacesClientId { get; init; }

    public required JsPromise Handled { get; init; }

    public required JsPromise PreloadResponse { get; init; }

    public bool RespondWithEntered { get; set; }

    /// <summary>Receives the outcome; null for an event that script constructed.</summary>
    public TaskCompletionSource<ServiceWorkerFetchOutcome>? Outcome { get; init; }
}

/// <summary>Service Workers §4.6 <c>ExtendableMessageEvent</c>.</summary>
internal sealed class ExtendableMessageEventHost(string type, EventInit init) : ExtendableEventHost(type, init)
{
    public JsValue Data { get; init; } = JsValue.Null;

    public string Origin { get; init; } = "";

    public string LastEventId { get; init; } = "";

    public JsValue Source { get; init; } = JsValue.Null;

    public required JsValue Ports { get; init; }
}

internal sealed partial class ServiceWorkerScope
{
    private JsObject? _fetchEventPrototype;
    private JsObject? _messageEventPrototype;

    /// <summary>A message from a window or another service worker: fire an
    /// <c>ExtendableMessageEvent</c> whose source is that window's <c>Client</c>
    /// or that worker's <c>ServiceWorker</c>.</summary>
    public void Receive(SerializedMessage message, ServiceWorkerEnvironment from)
    {
        var realm = Realm;
        var source = from switch
        {
            { DedicatedWorker: { } worker } => IdlInterfaces.Wrap(realm, new WorkerClientHandle(worker)),
            { OwnWorker: { } sender } => IdlInterfaces.Wrap(realm, Environment.Worker(sender)),
            _ => IdlInterfaces.Wrap(realm, new WindowClientHandle(from)),
        };
        var origin = from.Origin.Serialize();
        var ports = MessagingBinding.Adopt(realm, message.Ports);
        ExtendableMessageEventHost ev;
        try
        {
            ev = new ExtendableMessageEventHost("message", default)
            {
                Data = StructuredClone.Deserialize(realm, message.Data, ports),
                Origin = origin,
                Source = source,
                Ports = IdlMarshal.FrozenArray(realm, [.. ports.Select(JsValue.Object)]),
                IsTrusted = true,
            };
        }
        catch (JsThrow)
        {
            ev = new ExtendableMessageEventHost("messageerror", default)
            {
                Origin = origin,
                Source = source,
                Ports = IdlMarshal.FrozenArray(realm, []),
                IsTrusted = true,
            };
        }

        EventTargetBinding.Track(realm, new JsEventWrapper(_messageEventPrototype!, ev));
        _host.DispatchEvent(ev);
    }

    // The queue disposes a discarded task even if the worker never runs it.
    private sealed class PreloadDelivery(NetworkResponse response) : IDisposable
    {
        public NetworkResponse? Response { get; set; } = response;

        public void Dispose()
        {
            if (Response is { } unused)
            {
                _ = unused.DisposeAsync().AsTask();
            }
        }
    }

    private async Task DeliverPreloadAsync(Task<Result<NetworkResponse, FetchFailure>> fetch, JsPromise promise)
    {
        NetworkResponse? network = null;
        try
        {
            var result = await fetch.ConfigureAwait(false);
            if (result.IsOk)
            {
                network = result.Value;
            }
        }
        catch (OperationCanceledException)
        {
            // A canceled navigation is a network error for preloadResponse.
        }

        var delivery = network is null ? null : new PreloadDelivery(network);
        _thread.Post(() =>
        {
            if (delivery?.Response is not { } received)
            {
                PromiseCtor.Reject(Realm, promise, Realm.NewTypeError("Navigation preload failed."));
                return;
            }

            var response = FetchBinding.ResponseFromNetwork(received);
            if (received.Body is { } body)
            {
                FetchBodies.Set(response, FetchBodies.FromNetwork(_runtime, received, body, static () => { }).Body);
                delivery.Response = null;
            }

            PromiseCtor.Resolve(Realm, promise, IdlInterfaces.Wrap(Realm, response));
        }, delivery);
    }

    /// <summary>Service Workers "Handle Fetch" steps that run in the worker:
    /// fire <c>fetch</c> and decide the outcome from the handler's calls.</summary>
    public void FireFetch(ServiceWorkerFetchRequest request, TaskCompletionSource<ServiceWorkerFetchOutcome> done)
    {
        var realm = Realm;
        var copy = CacheItem.CopyOf(request.Request);
        if (request.Body is { } body)
        {
            FetchBodies.Set(copy, FetchBody.FromBytes(body));
        }

        var preload = new JsPromise(realm.PromisePrototype);
        if (request.TakePreload() is { } fetch)
        {
            PromiseCtor.MarkAsHandled(preload);
            _ = DeliverPreloadAsync(fetch, preload);
        }
        else
        {
            PromiseCtor.Resolve(realm, preload, JsValue.Undefined);
        }

        var ev = new FetchEventHost("fetch", new EventInit(Bubbles: false, Cancelable: true))
        {
            Request = WebFetchBindings.WrapRequest(realm, copy, AbortSignalObject.Create(realm)),
            ClientId = request.ClientId,
            ResultingClientId = request.ResultingClientId,
            ReplacesClientId = request.ReplacesClientId,
            Handled = new JsPromise(realm.PromisePrototype),
            PreloadResponse = preload,
            Outcome = done,
            IsTrusted = true,
        };
        PromiseCtor.MarkAsHandled(ev.Handled);
        EventTargetBinding.Track(realm, new JsEventWrapper(_fetchEventPrototype!, ev));
        _host.DispatchEvent(ev);
        if (ev.RespondWithEntered)
        {
            return;
        }

        if (ev.DefaultPrevented)
        {
            Finish(ev, new ServiceWorkerFetchOutcome.NetworkError("The fetch event was canceled."));
        }
        else
        {
            Finish(ev, new ServiceWorkerFetchOutcome.Fallback());
        }
    }

    private void Finish(FetchEventHost ev, ServiceWorkerFetchOutcome outcome)
    {
        if (ev.Outcome is { } done && !done.TrySetResult(outcome))
        {
            (outcome as ServiceWorkerFetchOutcome.Respond)?.Body?.Dispose();
            return;
        }

        var realm = Realm;
        if (outcome is ServiceWorkerFetchOutcome.NetworkError error)
        {
            PromiseCtor.Reject(realm, ev.Handled, DomExceptionBinding.Make(realm, "NetworkError", error.Message));
        }
        else
        {
            PromiseCtor.Resolve(realm, ev.Handled, JsValue.Undefined);
        }
    }

    private void InstallClientInterfaces(JsRealm realm)
    {
        InstallFetchEvent(realm);
        InstallExtendableMessageEvent(realm);

        var clientProto = IdlInterfaces.Define<ServiceWorkerClientHandle>(realm, "Client", null);
        ClientGetter(realm, clientProto, "url", c => JsValue.String(c.Url));
        ClientGetter(realm, clientProto, "frameType", c => JsValue.String(c.FrameType));
        ClientGetter(realm, clientProto, "id", c => JsValue.String(c.Id));
        ClientGetter(realm, clientProto, "type", c => JsValue.String(c.Type));
        IdlInterfaces.Operation(realm, clientProto, "postMessage", 1, (thisValue, args) =>
        {
            var client = ClientOf(realm, thisValue, "postMessage");
            IdlMarshal.RequireArguments(realm, args, 1, "Client", "postMessage");
            var message = MessagingBinding.Serialize(realm, args[0], MessagingBinding.ReadTransfer(realm, IdlMarshal.Argument(args, 1)), source: null, sameAgentCluster: false);
            var container = client switch
            {
                WindowClientHandle window => window.Window.Container,
                WorkerClientHandle worker => worker.Worker.Container,
                _ => null,
            };
            if (container is not null)
            {
                ServiceWorkerJobs.PostToClient(container, _record, message, _origin.Serialize());
            }

            return JsValue.Undefined;
        });

        var windowProto = IdlInterfaces.Define<WindowClientHandle>(realm, "WindowClient", "Client");
        IdlInterfaces.Getter(realm, windowProto, "visibilityState", thisValue =>
            JsValue.String(WindowClientOf(realm, thisValue, "visibilityState").Hidden ? "hidden" : "visible"));
        IdlInterfaces.Getter(realm, windowProto, "focused", thisValue => JsValue.Boolean(WindowClientOf(realm, thisValue, "focused").Focused));
        IdlInterfaces.Getter(realm, windowProto, "ancestorOrigins", IdlInterfaces.SameObject(thisValue =>
        {
            var origins = WindowClientOf(realm, thisValue, "ancestorOrigins").Window.AncestorOrigins;
            return IdlMarshal.FrozenArray(realm, [.. origins.Select(JsValue.String)]);
        }));
        IdlInterfaces.PromiseOperation(realm, windowProto, "focus", 0, (thisValue, _) =>
        {
            WindowClientOf(realm, thisValue, "focus");
            throw DomExceptionBinding.Throw(realm, "InvalidAccessError", "Failed to execute 'focus' on 'WindowClient': the worker has no transient activation.");
        });
        IdlInterfaces.PromiseOperation(realm, windowProto, "navigate", 1, (thisValue, args) =>
        {
            var client = WindowClientOf(realm, thisValue, "navigate");
            IdlMarshal.RequireArguments(realm, args, 1, "WindowClient", "navigate");
            return NavigateClient(client.Window, IdlMarshal.ToUsvString(realm, args[0]));
        });

        var clientsProto = IdlInterfaces.Define<ServiceWorkerClientsHandle>(realm, "Clients", null);
        IdlInterfaces.PromiseOperation(realm, clientsProto, "get", 1, (thisValue, args) =>
        {
            RequireClients(realm, thisValue, "get");
            IdlMarshal.RequireArguments(realm, args, 1, "Clients", "get");
            var id = IdlMarshal.ToDomString(realm, args[0]);
            foreach (var (window, _) in _jobs.Clients(_registration.StorageKey))
            {
                if (window.Id == id)
                {
                    return IdlInterfaces.Wrap(realm, new WindowClientHandle(window));
                }
            }

            foreach (var worker in _jobs.WorkerClients(_registration.StorageKey))
            {
                if (worker.ClientId == id)
                {
                    return IdlInterfaces.Wrap(realm, new WorkerClientHandle(worker));
                }
            }

            return JsValue.Undefined;
        });
        IdlInterfaces.PromiseOperation(realm, clientsProto, "matchAll", 0, (thisValue, args) =>
        {
            RequireClients(realm, thisValue, "matchAll");
            var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ClientQueryOptions");
            var includeUncontrolled = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "includeUncontrolled"));
            var typeValue = IdlMarshal.DictionaryMember(realm, options, "type");
            var type = typeValue.IsUndefined ? "window" : IdlMarshal.ToDomString(realm, typeValue);
            if (type is not ("window" or "worker" or "sharedworker" or "all"))
            {
                throw new JsThrow(realm.NewTypeError($"Failed to execute 'matchAll' on 'Clients': '{type}' is not a valid ClientType."));
            }

            var found = new List<JsValue>();
            if (type is "window" or "all")
            {
                foreach (var (window, controller) in _jobs.Clients(_registration.StorageKey))
                {
                    if (includeUncontrolled || ReferenceEquals(controller, _record))
                    {
                        found.Add(IdlInterfaces.Wrap(realm, new WindowClientHandle(window)));
                    }
                }
            }

            if (type is "worker" or "all")
            {
                foreach (var worker in _jobs.WorkerClients(_registration.StorageKey))
                {
                    if (includeUncontrolled || ReferenceEquals(worker.Controller, _record))
                    {
                        found.Add(IdlInterfaces.Wrap(realm, new WorkerClientHandle(worker)));
                    }
                }
            }

            return IdlMarshal.FrozenArray(realm, found);
        });
        IdlInterfaces.PromiseOperation(realm, clientsProto, "openWindow", 1, (thisValue, _) =>
        {
            RequireClients(realm, thisValue, "openWindow");
            throw DomExceptionBinding.Throw(realm, "InvalidAccessError", "Failed to execute 'openWindow' on 'Clients': the worker has no transient activation.");
        });
        IdlInterfaces.PromiseOperation(realm, clientsProto, "claim", 0, (thisValue, _) =>
        {
            RequireClients(realm, thisValue, "claim");
            lock (_jobs.Registry.Lock)
            {
                if (_record.State is not (ServiceWorkerState.Activating or ServiceWorkerState.Activated))
                {
                    throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'claim' on 'Clients': the service worker is not active.");
                }
            }

            _jobs.Claim(_record);
            return JsValue.Undefined;
        });

        var clients = IdlInterfaces.Wrap(realm, new ServiceWorkerClientsHandle());
        IdlInterfaces.Getter(realm, realm.GlobalObject, "clients", thisValue =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "clients");
            return clients;
        });
    }

    // Service Workers §4.2.11: run navigation on the window's loop and settle on the worker's loop.
    private JsValue NavigateClient(ServiceWorkerEnvironment window, string url)
    {
        var target = Url.UrlParser.Parse(url, _record.ScriptUrl);
        if (target.IsErr || !(target.Value.IsHttp || target.Value.IsHttps))
        {
            throw new JsThrow(Realm.NewTypeError("WindowClient.navigate requires an HTTP or HTTPS URL."));
        }

        if (window.Container is not { Closed: false } container || container.ControllerRecord != _record)
        {
            throw new JsThrow(Realm.NewTypeError("The worker does not control this window."));
        }

        var promise = new JsPromise(Realm.PromisePrototype);
        void Complete(Document? document)
        {
            var client = document is not null && ServiceWorkerBinding.ContainerFor(document) is { Closed: false } next
                && next.Environment.Origin == Environment.Origin && _registration.StorageKey.Equals(next.Environment.StorageKey)
                ? new WindowClientHandle(next.Environment) : null;
            Environment.Post(() =>
            {
                if (document is null)
                {
                    PromiseCtor.Reject(Realm, promise, Realm.NewTypeError("The client navigation did not commit."));
                    return;
                }

                PromiseCtor.Resolve(Realm, promise, client is null ? JsValue.Null : IdlInterfaces.Wrap(Realm, client));
            });
        }

        container.PostNavigation(() =>
        {
            var document = WindowBinding.AssociatedDocument(window.Realm);
            if (!WindowBinding.IsActiveDocument(window.Realm, document) || container.ControllerRecord != _record
                || NavigationBindings.For(document) is not { } navigation)
            {
                Complete(null);
                return;
            }

            var initiator = NavigationContext.InitiatorOf(window.Origin, document, WindowBinding.UrlFor(window.Realm, document), null,
                UserInvolvement.None) with
            { NavigationCompleted = Complete };
            _jobs.KeepAliveForClientNavigation();
            if (navigation.NavigateLocation(target.Value.ToString(), replace: false, initiator) == NavigationOutcome.CrossDocument)
            {
                Complete(null);
            }
        }, () => Complete(null));
        return JsValue.Object(promise);
    }

    private static void ClientGetter(JsRealm realm, JsObject prototype, string name, Func<ServiceWorkerClientHandle, JsValue> read) =>
        IdlInterfaces.Getter(realm, prototype, name, thisValue => read(ClientOf(realm, thisValue, name)));

    private static ServiceWorkerClientHandle ClientOf(JsRealm realm, JsValue thisValue, string member) =>
        IdlInterfaces.Unwrap<ServiceWorkerClientHandle>(thisValue)
        ?? throw new JsThrow(realm.NewTypeError($"Illegal invocation: '{member}' called on an object that is not a Client."));

    private static WindowClientHandle WindowClientOf(JsRealm realm, JsValue thisValue, string member) =>
        IdlMarshal.Receiver<WindowClientHandle>(realm, thisValue, "WindowClient", member);

    private static void RequireClients(JsRealm realm, JsValue thisValue, string member)
    {
        if (IdlInterfaces.Unwrap<ServiceWorkerClientsHandle>(thisValue) is null)
        {
            throw new JsThrow(realm.NewTypeError($"Illegal invocation: '{member}' called on an object that is not a Clients."));
        }
    }

    // Service Workers §4.5 FetchEvent, written here for the same reason as ExtendableEvent.
    private void InstallFetchEvent(JsRealm realm)
    {
        var proto = new JsObject(_extendableEventPrototype);
        EventTargetBinding.DefineSubtypeCtor(realm, proto, "FetchEvent", (type, init) =>
        {
            var request = init.IsObject ? init.AsObject.Get("request") : JsValue.Undefined;
            if (IdlInterfaces.Unwrap<FetchRequest>(request) is null)
            {
                throw new JsThrow(realm.NewTypeError("Failed to construct 'FetchEvent': the 'request' member is not a Request."));
            }

            var clientId = init.AsObject.Get("clientId");
            var replacesClientId = init.AsObject.Get("replacesClientId");
            var resultingClientId = init.AsObject.Get("resultingClientId");
            var handled = new JsPromise(realm.PromisePrototype);
            var preload = new JsPromise(realm.PromisePrototype);
            PromiseCtor.Resolve(realm, preload, JsValue.Undefined);
            return new FetchEventHost(type, EventTargetBinding.ReadInit(init))
            {
                Request = request,
                ClientId = clientId.IsUndefined ? "" : IdlMarshal.ToDomString(realm, clientId),
                ReplacesClientId = replacesClientId.IsUndefined ? "" : IdlMarshal.ToDomString(realm, replacesClientId),
                ResultingClientId = resultingClientId.IsUndefined ? "" : IdlMarshal.ToDomString(realm, resultingClientId),
                Handled = handled,
                PreloadResponse = preload,
            };
        });
        FetchGetter(realm, proto, "request", e => e.Request);
        FetchGetter(realm, proto, "clientId", e => JsValue.String(e.ClientId));
        FetchGetter(realm, proto, "resultingClientId", e => JsValue.String(e.ResultingClientId));
        FetchGetter(realm, proto, "replacesClientId", e => JsValue.String(e.ReplacesClientId));
        FetchGetter(realm, proto, "handled", e => JsValue.Object(e.Handled));
        FetchGetter(realm, proto, "preloadResponse", e => JsValue.Object(e.PreloadResponse));
        EventTargetBinding.DefineMethod(realm, proto, "respondWith", (thisValue, args) =>
        {
            if (!EventTargetBinding.TryGetHostEvent(thisValue, out var host) || host is not FetchEventHost ev)
            {
                throw new JsThrow(realm.NewTypeError("Illegal invocation: receiver is not a FetchEvent"));
            }

            IdlMarshal.RequireArguments(realm, args, 1, "FetchEvent", "respondWith");
            RespondWith(realm, ev, ToPromise(realm, args[0]));
            return JsValue.Undefined;
        }, length: 1);
        _fetchEventPrototype = proto;
    }

    // Service Workers §4.5.7 respondWith(r).
    private void RespondWith(JsRealm realm, FetchEventHost ev, JsPromise response)
    {
        if (!ev.IsBeingDispatched)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'respondWith': the fetch event has already been handled.");
        }

        if (ev.RespondWithEntered)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'respondWith': respondWith() was already called.");
        }

        AddLifetimePromise(realm, ev, response);
        ev.StopImmediatePropagation();
        ev.RespondWithEntered = true;
        PromiseCtor.PerformPromiseThen(realm, response,
            JsValue.Object(new JsNativeFunction(realm, "", 1, (_, args) =>
            {
                Responded(realm, ev, IdlMarshal.Argument(args, 0));
                return JsValue.Undefined;
            })),
            JsValue.Object(new JsNativeFunction(realm, "", 1, (_, _) =>
            {
                Finish(ev, new ServiceWorkerFetchOutcome.NetworkError("The promise passed to respondWith() was rejected."));
                return JsValue.Undefined;
            })));
    }

    private void Responded(JsRealm realm, FetchEventHost ev, JsValue value)
    {
        if (IdlInterfaces.Unwrap<FetchResponse>(value) is not { } response)
        {
            Finish(ev, new ServiceWorkerFetchOutcome.NetworkError("respondWith() was given a value that is not a Response."));
            return;
        }

        var body = FetchBodies.Of(response);
        if (body is { Unusable: true })
        {
            Finish(ev, new ServiceWorkerFetchOutcome.NetworkError("respondWith() was given a Response whose body is already used."));
            return;
        }

        var copy = CacheItem.CopyOf(response);
        if (body is null)
        {
            Finish(ev, new ServiceWorkerFetchOutcome.Respond(copy, null));
            return;
        }

        if (body.Source is null)
        {
            var reader = ReadableStreamOps.AcquireReadableStreamDefaultReader(body.Stream(realm));
            var stream = new ServiceWorkerResponseStream(_thread, reader, WebSocketBinding.Lifetime(_runtime));
            Finish(ev, new ServiceWorkerFetchOutcome.Respond(copy, stream));
            return;
        }

        var read = FetchBodies.Consume(realm, response, bytes =>
        {
            Finish(ev, new ServiceWorkerFetchOutcome.Respond(copy, new MemoryStream(bytes.Span.ToArray(), writable: false)));
            return JsValue.Undefined;
        });
        PromiseCtor.PerformPromiseThen(realm, read, JsValue.Undefined, JsValue.Object(new JsNativeFunction(realm, "", 1, (_, _) =>
        {
            Finish(ev, new ServiceWorkerFetchOutcome.NetworkError("The body of the Response passed to respondWith() failed."));
            return JsValue.Undefined;
        })));
    }

    private static void FetchGetter(JsRealm realm, JsObject proto, string name, Func<FetchEventHost, JsValue> read) =>
        IdlInterfaces.Getter(realm, proto, name, thisValue =>
            EventTargetBinding.TryGetHostEvent(thisValue, out var host) && host is FetchEventHost ev
                ? read(ev)
                : throw new JsThrow(realm.NewTypeError($"Illegal invocation: '{name}' called on an object that is not a FetchEvent.")));

    // Service Workers §4.6 ExtendableMessageEvent.
    private void InstallExtendableMessageEvent(JsRealm realm)
    {
        var proto = new JsObject(_extendableEventPrototype);
        EventTargetBinding.DefineSubtypeCtor(realm, proto, "ExtendableMessageEvent", (type, init) =>
        {
            JsValue Member(string name) => init.IsObject ? init.AsObject.Get(name) : JsValue.Undefined;
            var data = Member("data");
            var origin = Member("origin");
            var lastEventId = Member("lastEventId");
            var source = Member("source");
            var ports = Member("ports");
            return new ExtendableMessageEventHost(type, EventTargetBinding.ReadInit(init))
            {
                Data = data.IsUndefined ? JsValue.Null : data,
                Origin = origin.IsUndefined ? "" : IdlMarshal.ToUsvString(realm, origin),
                LastEventId = lastEventId.IsUndefined ? "" : IdlMarshal.ToDomString(realm, lastEventId),
                Source = source.IsUndefined ? JsValue.Null : source,
                Ports = IdlMarshal.FrozenArray(realm, ports.IsUndefined ? [] : MessagingBinding.Iterate(realm, ports)),
            };
        });
        MessageGetter(realm, proto, "data", e => e.Data);
        MessageGetter(realm, proto, "origin", e => JsValue.String(e.Origin));
        MessageGetter(realm, proto, "lastEventId", e => JsValue.String(e.LastEventId));
        MessageGetter(realm, proto, "source", e => e.Source);
        MessageGetter(realm, proto, "ports", e => e.Ports);
        _messageEventPrototype = proto;
    }

    private static void MessageGetter(JsRealm realm, JsObject proto, string name, Func<ExtendableMessageEventHost, JsValue> read) =>
        IdlInterfaces.Getter(realm, proto, name, thisValue =>
            EventTargetBinding.TryGetHostEvent(thisValue, out var host) && host is ExtendableMessageEventHost ev
                ? read(ev)
                : throw new JsThrow(realm.NewTypeError($"Illegal invocation: '{name}' called on an object that is not an ExtendableMessageEvent.")));
}
