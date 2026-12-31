// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>The network client, navigator and storage of the environment starting the worker.</summary>
internal sealed record ServiceWorkerStart(StarlingHttpClient Http, WorkerNavigator Navigator, CacheStorageShed Caches,
    IndexedDbStorage IndexedDb, BroadcastChannelHub BroadcastChannels);

/// <summary>
/// One environment that holds <c>ServiceWorker</c> and
/// <c>ServiceWorkerRegistration</c> objects: a window or a service worker's
/// global. It keeps one object per record (Service Workers "get the service
/// worker object" and "get the service worker registration object"). Every
/// member except <see cref="Post"/> runs on the environment's thread.
/// </summary>
internal sealed class ServiceWorkerEnvironment
{
    private readonly Action<Action> _post;
    private readonly Dictionary<ServiceWorkerRecord, ServiceWorkerHandle> _workers = [];
    private readonly Dictionary<ServiceWorkerRegistrationRecord, ServiceWorkerRegistrationHandle> _registrations = [];

    /// <summary>An environment of <paramref name="realm"/>.</summary>
    /// <param name="realm">The environment's realm.</param>
    /// <param name="jobs">The job queue of the host's registrations.</param>
    /// <param name="post">Queues a task on the environment's event loop from any thread.</param>
    public ServiceWorkerEnvironment(JsRealm realm, ServiceWorkerJobs jobs, Action<Action> post)
    {
        Realm = realm;
        Jobs = jobs;
        _post = post;
    }

    public JsRealm Realm { get; }

    public ServiceWorkerJobs Jobs { get; }

    /// <summary>The storage key of the environment, or null for an opaque origin.</summary>
    public required StorageKey? StorageKey { get; init; }

    public required Origin Origin { get; init; }

    /// <summary>What starts a service worker that this environment needs to run.</summary>
    public required Func<ServiceWorkerStart?> Start { get; init; }

    /// <summary>The policies that the environment's requests follow.</summary>
    public required Func<CspList> Policies { get; init; }

    /// <summary>The service worker whose global this environment is, or null for a window.</summary>
    public ServiceWorkerRecord? OwnWorker { get; init; }

    /// <summary>Service Workers client id: a UUID that names the environment.</summary>
    public required string Id { get; init; }

    /// <summary>HTML environment "creation URL", which <c>Client.url</c> reports and
    /// which selects the registration that controls a window.</summary>
    public required StarlingUrl CreationUrl { get; init; }

    /// <summary>Nearest first. Empty for top-level windows and workers.</summary>
    public required IReadOnlyList<string> AncestorOrigins { get; init; }

    /// <summary>The dedicated worker whose global this environment is, or null.</summary>
    public DedicatedWorkerServiceWorkers? DedicatedWorker { get; init; }

    public bool IsWindow => OwnWorker is null && DedicatedWorker is null;

    public ServiceWorkerContainerHandle? Container { get; set; }

    /// <summary>Queue a task on the environment's event loop. Any thread.</summary>
    public void Post(Action task) => _post(task);

    /// <summary>The object of <paramref name="record"/>. A new object takes the
    /// record's current state.</summary>
    public ServiceWorkerHandle? Worker(ServiceWorkerRecord? record)
    {
        if (record is null)
        {
            return null;
        }

        ServiceWorkerState state;
        lock (Jobs.Registry.Lock)
        {
            state = record.State;
        }

        return Worker(record, state);
    }

    public ServiceWorkerRegistrationHandle Registration(ServiceWorkerRegistrationRecord record) =>
        Registration(record, RegistrationView.Of(Jobs.Registry, record));

    /// <summary>The object of <paramref name="record"/>. A new object takes the
    /// workers and states of <paramref name="view"/>, which a task captured when
    /// it was queued, so the tasks queued after it update the object in order.</summary>
    public ServiceWorkerRegistrationHandle Registration(ServiceWorkerRegistrationRecord record, RegistrationView view)
    {
        if (_registrations.TryGetValue(record, out var handle))
        {
            return handle;
        }

        handle = new ServiceWorkerRegistrationHandle(record, this)
        {
            Installing = view.Installing is var (installing, installingState) ? Worker(installing, installingState) : null,
            Waiting = view.Waiting is var (waiting, waitingState) ? Worker(waiting, waitingState) : null,
            Active = view.Active is var (active, activeState) ? Worker(active, activeState) : null,
        };
        _registrations.Add(record, handle);
        return handle;
    }

    private ServiceWorkerHandle Worker(ServiceWorkerRecord record, ServiceWorkerState state)
    {
        if (!_workers.TryGetValue(record, out var handle))
        {
            handle = new ServiceWorkerHandle(record, this) { State = state };
            _workers.Add(record, handle);
        }

        return handle;
    }

    /// <summary>Service Workers "Update Worker State", for this environment.</summary>
    public void WorkerStateChanged(ServiceWorkerRecord record, ServiceWorkerState state)
    {
        if (_workers.TryGetValue(record, out var handle))
        {
            handle.State = state;
            WebSocketBinding.Fire(WebSocketBinding.Target(Realm, handle), new Event("statechange"));
        }
    }

    /// <summary>Service Workers "Update Registration State", for this environment.</summary>
    public void RegistrationSlotChanged(ServiceWorkerRegistrationRecord record, ServiceWorkerSlot slot, ServiceWorkerRecord? worker)
    {
        if (!_registrations.TryGetValue(record, out var handle))
        {
            return;
        }

        var value = Worker(worker);
        switch (slot)
        {
            case ServiceWorkerSlot.Installing:
                handle.Installing = value;
                break;
            case ServiceWorkerSlot.Waiting:
                handle.Waiting = value;
                break;
            case ServiceWorkerSlot.Active:
                handle.Active = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(slot));
        }
    }

    public void UpdateFound(ServiceWorkerRegistrationRecord record)
    {
        if (_registrations.TryGetValue(record, out var handle))
        {
            WebSocketBinding.Fire(WebSocketBinding.Target(Realm, handle), new Event("updatefound"));
        }
    }
}

/// <summary>The workers of a registration and their states at one moment.</summary>
internal sealed record RegistrationView(
    (ServiceWorkerRecord Worker, ServiceWorkerState State)? Installing,
    (ServiceWorkerRecord Worker, ServiceWorkerState State)? Waiting,
    (ServiceWorkerRecord Worker, ServiceWorkerState State)? Active)
{
    public static RegistrationView Of(ServiceWorkerRegistry registry, ServiceWorkerRegistrationRecord record)
    {
        lock (registry.Lock)
        {
            return new RegistrationView(Pair(record.Installing), Pair(record.Waiting), Pair(record.Active));
        }

        static (ServiceWorkerRecord, ServiceWorkerState)? Pair(ServiceWorkerRecord? worker) => worker is null ? null : (worker, worker.State);
    }
}

/// <summary>Which worker of a registration a change sets.</summary>
internal enum ServiceWorkerSlot
{
    Unknown = 0,
    Installing,
    Waiting,
    Active,
}

/// <summary>Service Workers §3.1: one <c>ServiceWorker</c> object.</summary>
internal sealed class ServiceWorkerHandle(ServiceWorkerRecord record, ServiceWorkerEnvironment environment)
{
    public ServiceWorkerRecord Record { get; } = record;

    public ServiceWorkerEnvironment Environment { get; } = environment;

    public string ScriptURL => Record.ScriptUrl.ToString();

    /// <summary>The state that the last statechange task set.</summary>
    public ServiceWorkerState State { get; set; }
}

/// <summary>Service Workers §3.2: one <c>ServiceWorkerRegistration</c> object.</summary>
internal sealed class ServiceWorkerRegistrationHandle(ServiceWorkerRegistrationRecord record, ServiceWorkerEnvironment environment)
{
    public ServiceWorkerRegistrationRecord Record { get; } = record;

    public ServiceWorkerEnvironment Environment { get; } = environment;

    public ServiceWorkerHandle? Installing { get; set; }

    public ServiceWorkerHandle? Waiting { get; set; }

    public ServiceWorkerHandle? Active { get; set; }

    public NavigationPreloadManagerHandle NavigationPreload { get; } = new(record, environment);

    public string Scope => Record.ScopeUrl.ToString();

    public ServiceWorkerUpdateViaCache UpdateViaCache
    {
        get
        {
            lock (Environment.Jobs.Registry.Lock)
            {
                return Record.UpdateViaCache;
            }
        }
    }
}

/// <summary>Service Workers §3.6 <c>NavigationPreloadManager</c> of one registration.</summary>
internal sealed class NavigationPreloadManagerHandle(ServiceWorkerRegistrationRecord record, ServiceWorkerEnvironment environment)
{
    public ServiceWorkerRegistrationRecord Record { get; } = record;

    public ServiceWorkerEnvironment Environment { get; } = environment;
}

/// <summary>Service Workers §3.4: a window's or a dedicated worker's <c>navigator.serviceWorker</c>.</summary>
internal sealed class ServiceWorkerContainerHandle(ServiceWorkerEnvironment environment, Func<StarlingUrl?> clientUrl, Func<StarlingUrl?> baseUrl)
{
    private JsPromise? _ready;

    public ServiceWorkerEnvironment Environment { get; } = environment;

    /// <summary>The client's creation URL.</summary>
    public StarlingUrl? ClientUrl => clientUrl();

    /// <summary>The client's API base URL.</summary>
    public StarlingUrl? BaseUrl => baseUrl();

    private readonly List<(SerializedMessage Message, ServiceWorkerRecord Sender, string Origin)> _queuedMessages = [];
    private bool _messagesEnabled;

    private readonly CancellationTokenSource _closed = new();

    public bool Closed => _closed.IsCancellationRequested;

    public void Close() => _closed.Cancel();

    // A window discards queued tasks at shutdown. A worker waiting on one needs a rejection instead.
    public void PostNavigation(Action navigate, Action abandoned)
    {
        var registration = _closed.Token.Register(abandoned);
        Environment.Post(() =>
        {
            registration.Dispose();
            if (!Closed)
            {
                navigate();
            }
        });
    }

    /// <summary>The service worker that controls the window, or null. Read on
    /// other threads, so writes hold <see cref="ServiceWorkerRegistry.Lock"/>.</summary>
    public ServiceWorkerRecord? ControllerRecord
    {
        get
        {
            lock (Environment.Jobs.Registry.Lock)
            {
                return field;
            }
        }

        set
        {
            lock (Environment.Jobs.Registry.Lock)
            {
                field = value;
            }
        }
    }

    /// <summary>Service Workers <c>controller</c>.</summary>
    public ServiceWorkerHandle? Controller => Environment.Worker(ControllerRecord);

    /// <summary>Service Workers <c>startMessages()</c>: enable the client message queue.</summary>
    public void StartMessages()
    {
        if (_messagesEnabled)
        {
            return;
        }

        _messagesEnabled = true;
        var queued = _queuedMessages.ToArray();
        _queuedMessages.Clear();
        foreach (var (message, sender, origin) in queued)
        {
            Environment.Post(() => Dispatch(message, sender, origin));
        }
    }

    /// <summary>A message from a service worker: fire <c>message</c> at the container
    /// once the client message queue is enabled.</summary>
    public void DeliverMessage(SerializedMessage message, ServiceWorkerRecord sender, string origin)
    {
        if (_messagesEnabled)
        {
            Dispatch(message, sender, origin);
        }
        else
        {
            _queuedMessages.Add((message, sender, origin));
        }
    }

    /// <summary>Service Workers "Notify Controller Change": set the controller and
    /// fire <c>controllerchange</c>.</summary>
    public void ChangeController(ServiceWorkerRecord worker)
    {
        ControllerRecord = worker;
        WebSocketBinding.Fire(WebSocketBinding.Target(Environment.Realm, this), new Event("controllerchange"));
    }

    private void Dispatch(SerializedMessage message, ServiceWorkerRecord sender, string origin)
    {
        var realm = Environment.Realm;
        MessagingBinding.DispatchSerialized(realm, WebSocketBinding.Target(realm, this), message, origin,
            IdlInterfaces.Wrap(realm, Environment.Worker(sender)));
    }

    /// <summary>Service Workers <c>ready</c>: one promise, resolved once a
    /// registration that matches the window has an active worker.</summary>
    public JsPromise Ready()
    {
        if (_ready is null)
        {
            _ready = new JsPromise(Environment.Realm.PromisePrototype);
            ResolveReady();
        }

        return _ready;
    }

    public void ResolveReady()
    {
        if (_ready is not { State: PromiseState.Pending } ready
            || Environment.StorageKey is not { } key
            || ClientUrl is not { } url
            || Environment.Jobs.Registry.Match(key, url) is not { } registration)
        {
            return;
        }

        lock (Environment.Jobs.Registry.Lock)
        {
            if (registration.Active is null)
            {
                return;
            }
        }

        var realm = Environment.Realm;
        PromiseCtor.Resolve(realm, ready, IdlInterfaces.Wrap(realm, Environment.Registration(registration)));
    }
}

/// <summary>Installs <c>navigator.serviceWorker</c> on a secure window.</summary>
internal static class ServiceWorkerBinding
{
    private static readonly ConditionalWeakTable<JsRealm, ServiceWorkerContainerHandle> Containers = [];
    private static readonly ConditionalWeakTable<Document, ServiceWorkerContainerHandle> DocumentContainers = [];

    /// <summary>Defines the service worker interfaces in a secure realm and
    /// gives the window its container.</summary>
    public static void Install(JsRuntime runtime, Document document, WindowState state, StarlingHttpClient? http)
    {
        var realm = runtime.Realm;
        if (!EnvironmentOrigins.IsSecureContext(realm) || Containers.TryGetValue(realm, out _))
        {
            return;
        }

        InstallInterfaces(realm);
        var jobs = ServiceWorkerJobs.For(state.ServiceWorkers);
        ServiceWorkerContainerHandle? container = null;
        var environment = new ServiceWorkerEnvironment(realm, jobs, task => WindowEventLoop.Post(realm, () =>
        {
            if (container is { Closed: false })
            {
                ErrorReporting.RunWithVm(realm, task);
            }
        }))
        {
            Id = state.ClientId,
            StorageKey = state.StorageKey,
            Origin = state.Origin,
            CreationUrl = UrlParser.Parse(WindowBinding.UrlFor(realm, document)) is { IsOk: true } creation ? creation.Value : document.BaseUrl!,
            AncestorOrigins = state.IsNested ? FrameContext.AncestorOrigins(document) : [],
            Policies = () => EnvironmentPolicies.ForRequest(realm, document),
            Start = () => http is not null && WindowBinding.NavigatorFor(realm) is { } navigator
                ? new ServiceWorkerStart(http, new WorkerNavigator(navigator, navigator.Storage.Shelf),
                    state.Caches, state.IndexedDb, state.BroadcastChannels)
                : null,
        };
        container = new ServiceWorkerContainerHandle(environment,
            () => UrlParser.Parse(WindowBinding.UrlFor(realm, document)) is { IsOk: true } url ? url.Value : null,
            () => document.BaseUrl);
        environment.Container = container;
        Containers.Add(realm, container);
        DocumentContainers.AddOrUpdate(document, container);
        jobs.AddClient(environment);
        jobs.ControlAtCreation(environment);
    }

    /// <summary>Gives a dedicated worker's realm the service worker interfaces
    /// and <c>navigator.serviceWorker</c>, and returns the container. Runs on the
    /// worker's thread after the worker's declarative members.</summary>
    /// <param name="realm">The worker's realm.</param>
    /// <param name="worker">The worker as a service worker client.</param>
    /// <param name="origin">The worker's origin.</param>
    /// <param name="policies">The policies of the worker's requests.</param>
    /// <param name="baseUrl">The worker's URL after redirects.</param>
    /// <param name="post">Queues a task on the worker's event loop from any thread.</param>
    public static ServiceWorkerContainerHandle InstallWorker(JsRealm realm, DedicatedWorkerServiceWorkers worker, Origin origin,
        Func<CspList> policies, Func<StarlingUrl> baseUrl, Action<Action> post)
    {
        ServiceWorkerContainerHandle? container = null;
        var environment = new ServiceWorkerEnvironment(realm, worker.Jobs, task => post(() =>
        {
            if (container is { Closed: false })
            {
                task();
            }
        }))
        {
            Id = worker.ClientId,
            StorageKey = worker.StorageKey,
            Origin = origin,
            CreationUrl = worker.Url,
            AncestorOrigins = [],
            Policies = policies,
            Start = worker.Start,
            DedicatedWorker = worker,
        };
        container = InstallWorkerContainer(environment, baseUrl);
        return container;
    }

    internal static ServiceWorkerContainerHandle InstallWorkerContainer(ServiceWorkerEnvironment environment, Func<StarlingUrl> baseUrl)
    {
        var realm = environment.Realm;
        InstallInterfaces(realm);
        var container = new ServiceWorkerContainerHandle(environment, () => environment.CreationUrl, baseUrl);
        environment.Container = container;
        var wrapper = IdlInterfaces.Wrap(realm, container);
        var navigatorProto = IdlInterfaces.ExistingPrototype(realm, "WorkerNavigator");
        IdlInterfaces.Getter(realm, navigatorProto, "serviceWorker", thisValue =>
        {
            IdlMarshal.Receiver<WorkerNavigator>(realm, thisValue, "WorkerNavigator", "serviceWorker");
            return wrapper;
        });
        return container;
    }

    // The container's message handlers. Setting onmessage enables the client message queue.
    private static void DefineMessageHandlers(JsRealm realm)
    {
        var prototype = IdlInterfaces.ExistingPrototype(realm, "ServiceWorkerContainer");
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "message", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "messageerror", reflectWindow: false);
        var handler = prototype.GetOwnPropertyDescriptor("onmessage")!.Value;
        EventTargetBinding.DefineAccessor(realm, prototype, "onmessage",
            (thisV, args) => AbstractOperations.Call(realm.ActiveVm, JsValue.Object(handler.Getter!), thisV, args),
            (thisV, args) =>
            {
                AbstractOperations.Call(realm.ActiveVm, JsValue.Object(handler.Setter!), thisV, args);
                IdlInterfaces.Unwrap<ServiceWorkerContainerHandle>(thisV)?.StartMessages();
                return JsValue.Undefined;
            });
    }

    /// <summary>The window's document is gone: its container takes no more
    /// tasks, and service workers that no window uses stop.</summary>
    public static void Shutdown(JsRuntime runtime)
    {
        if (Containers.TryGetValue(runtime.Realm, out var container) && !container.Closed)
        {
            container.Close();
            container.Environment.Jobs.RemoveClient(container.Environment);
        }
    }

    internal static ServiceWorkerContainerHandle? ContainerFor(JsRealm realm) =>
        Containers.TryGetValue(realm, out var container) ? container : null;

    internal static ServiceWorkerContainerHandle? ContainerFor(Document document) =>
        DocumentContainers.TryGetValue(document, out var container) ? container : null;

    /// <summary>Defines <c>ServiceWorker</c>, <c>ServiceWorkerRegistration</c>
    /// and <c>ServiceWorkerContainer</c> with their event handlers.</summary>
    private static void InstallInterfaces(JsRealm realm)
    {
        ServiceWorkersBindings.Install(realm);
        RegisterEventTarget<ServiceWorkerHandle>(realm);
        RegisterEventTarget<ServiceWorkerRegistrationHandle>(realm);
        RegisterEventTarget<ServiceWorkerContainerHandle>(realm);
        Generated.DeclarativeMembersGenerated.Install(realm, "ServiceWorker");
        Generated.DeclarativeMembersGenerated.Install(realm, "ServiceWorkerRegistration");
        Generated.DeclarativeMembersGenerated.Install(realm, "ServiceWorkerContainer");
        DefineMessageHandlers(realm);
    }

    private static void RegisterEventTarget<T>(JsRealm realm) where T : class =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, implementation) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        });

    /// <summary>Service Workers "Start Register" checks for a script or scope URL.</summary>
    internal static void RequireHttpPath(JsRealm realm, StarlingUrl url, string what)
    {
        if (!url.IsHttp && !url.IsHttps)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to register a ServiceWorker: the {what} URL '{url}' is not http or https."));
        }

        if (url.Path.Contains("%2f", StringComparison.OrdinalIgnoreCase) || url.Path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to register a ServiceWorker: the {what} URL '{url}' has an escaped slash in its path."));
        }
    }

    internal static JsValue Error(JsRealm realm, ServiceWorkerJobError error) =>
        error.Name == "TypeError" ? realm.NewTypeError(error.Message) : DomExceptionBinding.Make(realm, error.Name, error.Message);
}

internal static partial class ServiceWorkersBindings
{
    // Service Workers §3.4.3 register(scriptURL, options).
    private static partial JsValue ServiceWorkerContainerRegister(JsRealm realm, ServiceWorkerContainerHandle self, JsValue[] args)
    {
        var text = TrustedTypeSinks.ScriptUrl(realm, args[0], "ServiceWorkerContainer register");
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "RegistrationOptions");
        var scopeValue = IdlMarshal.DictionaryMember(realm, options, "scope");
        var scopeText = scopeValue.IsUndefined ? null : IdlMarshal.ToUsvString(realm, scopeValue);
        var isModule = Enum(realm, options, "type", "classic", "classic", "module") == "module";
        var updateViaCache = Enum(realm, options, "updateViaCache", "imports", "imports", "all", "none") switch
        {
            "all" => ServiceWorkerUpdateViaCache.All,
            "none" => ServiceWorkerUpdateViaCache.None,
            _ => ServiceWorkerUpdateViaCache.Imports,
        };

        var baseUrl = self.BaseUrl;
        var script = Parse(realm, text, baseUrl);
        StarlingUrl? scope = scopeText is null ? null : Parse(realm, scopeText, baseUrl);

        // Start Register.
        ServiceWorkerBinding.RequireHttpPath(realm, script, "script");
        scope ??= UrlParser.Parse("./", script).Value;
        ServiceWorkerBinding.RequireHttpPath(realm, scope, "scope");
        scope = scope with { Fragment = null };
        var environment = self.Environment;
        if (environment.StorageKey is not { } storageKey)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "Failed to register a ServiceWorker: the document has no storage key.");
        }

        // Register: the script and the scope must be potentially trustworthy and same-origin with the client.
        var scriptOrigin = Origin.Of(script);
        if (!scriptOrigin.IsPotentiallyTrustworthy || scriptOrigin != environment.Origin || Origin.Of(scope) != environment.Origin)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError",
                $"Failed to register a ServiceWorker: the script '{script}' and the scope '{scope}' must be same-origin with {environment.Origin}.");
        }

        var promise = new JsPromise(realm.PromisePrototype);
        environment.Jobs.Schedule(new ServiceWorkerJob
        {
            Requester = new ServiceWorkerJobRequester(environment, promise),
            Start = environment.Start(),
            Kind = ServiceWorkerJobKind.Register,
            StorageKey = storageKey,
            ScopeUrl = scope,
            ScriptUrl = script,
            IsModule = isModule,
            UpdateViaCache = updateViaCache,
            Policies = environment.Policies(),
        });

        return JsValue.Object(promise);
    }

    // Service Workers §3.4.4 getRegistration(clientURL).
    private static partial JsValue ServiceWorkerContainerGetRegistration(JsRealm realm, ServiceWorkerContainerHandle self, JsObject wrapper, string clientURL)
    {
        var url = Parse(realm, clientURL, self.BaseUrl) with { Fragment = null };
        var environment = self.Environment;
        if (Origin.Of(url) != environment.Origin)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", $"Failed to get a ServiceWorkerRegistration: '{url}' is not same-origin with {environment.Origin}.");
        }

        return environment.StorageKey is { } key && environment.Jobs.Registry.Match(key, url) is { } registration
            ? IdlInterfaces.Wrap(realm, environment.Registration(registration))
            : JsValue.Undefined;
    }

    // Service Workers §3.4.5 getRegistrations().
    private static partial JsValue ServiceWorkerContainerGetRegistrations(JsRealm realm, ServiceWorkerContainerHandle self, JsObject wrapper)
    {
        var environment = self.Environment;
        var registrations = environment.StorageKey is { } key ? environment.Jobs.Registry.All(key) : [];
        return IdlMarshal.FrozenArray(realm, [.. registrations.Select(r => IdlInterfaces.Wrap(realm, environment.Registration(r)))]);
    }

    private static partial JsValue ServiceWorkerContainerReady(JsRealm realm, ServiceWorkerContainerHandle self, JsObject wrapper) =>
        JsValue.Object(self.Ready());

    // Service Workers §3.2.7 update().
    private static partial JsValue ServiceWorkerRegistrationUpdate(JsRealm realm, ServiceWorkerRegistrationHandle self, JsObject wrapper)
    {
        var environment = self.Environment;
        ServiceWorkerRecord? newest;
        lock (environment.Jobs.Registry.Lock)
        {
            newest = self.Record.NewestWorker;
            if (newest is null || environment.OwnWorker?.State == ServiceWorkerState.Installing)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to update a ServiceWorkerRegistration: there is no worker to update.");
            }
        }

        var promise = new JsPromise(realm.PromisePrototype);
        environment.Jobs.Schedule(new ServiceWorkerJob
        {
            Requester = new ServiceWorkerJobRequester(environment, promise),
            Start = environment.Start(),
            Kind = ServiceWorkerJobKind.Update,
            StorageKey = self.Record.StorageKey,
            ScopeUrl = self.Record.ScopeUrl,
            ScriptUrl = newest.ScriptUrl,
            IsModule = newest.IsModule,
            UpdateViaCache = self.UpdateViaCache,
            Policies = environment.Policies(),
        });

        return JsValue.Object(promise);
    }

    // Service Workers §3.2.8 unregister().
    private static partial JsValue ServiceWorkerRegistrationUnregister(JsRealm realm, ServiceWorkerRegistrationHandle self, JsObject wrapper)
    {
        var environment = self.Environment;
        if (Origin.Of(self.Record.ScopeUrl) != environment.Origin)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "Failed to unregister a ServiceWorkerRegistration: the scope is not same-origin.");
        }

        var promise = new JsPromise(realm.PromisePrototype);
        environment.Jobs.Schedule(new ServiceWorkerJob
        {
            Requester = new ServiceWorkerJobRequester(environment, promise),
            Start = environment.Start(),
            Kind = ServiceWorkerJobKind.Unregister,
            StorageKey = self.Record.StorageKey,
            ScopeUrl = self.Record.ScopeUrl,
            ScriptUrl = null,
            IsModule = false,
            UpdateViaCache = ServiceWorkerUpdateViaCache.Imports,
            Policies = environment.Policies(),
        });

        return JsValue.Object(promise);
    }

    // Service Workers §3.1.3 postMessage(message, options).
    private static partial JsValue ServiceWorkerPostMessage(JsRealm realm, ServiceWorkerHandle self, JsValue[] args)
    {
        var message = MessagingBinding.Serialize(realm, args[0], MessagingBinding.ReadTransfer(realm, IdlMarshal.Argument(args, 1)), source: null, sameAgentCluster: false);
        self.Environment.Jobs.PostMessage(self.Environment, self.Record, message);
        return JsValue.Undefined;
    }

    private static StarlingUrl Parse(JsRealm realm, string text, StarlingUrl? baseUrl)
    {
        var parsed = baseUrl is null ? UrlParser.Parse(text) : UrlParser.Parse(text, baseUrl);
        return parsed.IsOk ? parsed.Value : throw new JsThrow(realm.NewTypeError($"'{text}' is not a valid URL."));
    }

    private static string Enum(JsRealm realm, JsObject? options, string member, string fallback, params string[] values)
    {
        var value = IdlMarshal.DictionaryMember(realm, options, member);
        if (value.IsUndefined)
        {
            return fallback;
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return Array.IndexOf(values, text) >= 0
            ? text
            : throw new JsThrow(realm.NewTypeError($"Failed to register a ServiceWorker: '{text}' is not a valid value for {member}."));
    }
}

internal static partial class ServiceWorkersBindings
{
    // Service Workers §3.6.1 enable().
    private static partial JsValue NavigationPreloadManagerEnable(JsRealm realm, NavigationPreloadManagerHandle self, JsObject wrapper) =>
        UpdateNavigationPreload(realm, self, "enable", record => record.NavigationPreloadEnabled = true);

    // Service Workers §3.6.2 disable().
    private static partial JsValue NavigationPreloadManagerDisable(JsRealm realm, NavigationPreloadManagerHandle self, JsObject wrapper) =>
        UpdateNavigationPreload(realm, self, "disable", record => record.NavigationPreloadEnabled = false);

    // Service Workers §3.6.3 setHeaderValue(value).
    private static partial JsValue NavigationPreloadManagerSetHeaderValue(JsRealm realm, NavigationPreloadManagerHandle self, JsObject wrapper, string value) =>
        UpdateNavigationPreload(realm, self, "setHeaderValue", record => record.NavigationPreloadHeaderValue = value);

    // Service Workers §3.6.4 getState().
    private static partial JsValue NavigationPreloadManagerGetState(JsRealm realm, NavigationPreloadManagerHandle self, JsObject wrapper)
    {
        bool enabled;
        string headerValue;
        lock (self.Environment.Jobs.Registry.Lock)
        {
            enabled = self.Record.NavigationPreloadEnabled;
            headerValue = self.Record.NavigationPreloadHeaderValue;
        }

        var state = new JsObject(realm.ObjectPrototype);
        state.Set("enabled", JsValue.Boolean(enabled));
        state.Set("headerValue", JsValue.String(headerValue));
        var promise = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Resolve(realm, promise, JsValue.Object(state));
        return JsValue.Object(promise);
    }

    // The three setters reject with InvalidStateError while the registration has no active
    // worker. A registry on disk saves the new state.
    private static JsValue UpdateNavigationPreload(JsRealm realm, NavigationPreloadManagerHandle self, string member,
        Action<ServiceWorkerRegistrationRecord> update)
    {
        lock (self.Environment.Jobs.Registry.Lock)
        {
            if (self.Record.Active is null)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError",
                    $"Failed to execute '{member}' on 'NavigationPreloadManager': the registration has no active worker.");
            }

            update(self.Record);
        }

        self.Environment.Jobs.Registry.Save();
        var promise = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
        return JsValue.Object(promise);
    }
}

internal static partial class WindowServicesBindings
{
    private static partial JsValue NavigatorServiceWorker(JsRealm realm, WindowNavigator self, JsObject wrapper) =>
        ServiceWorkerBinding.ContainerFor(realm) is { } container
            ? IdlInterfaces.Wrap(realm, container)
            : throw new JsThrow(realm.NewTypeError("navigator.serviceWorker is not available in this window."));
}
