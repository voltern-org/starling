// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using ConsoleLevel = Starling.Js.Runtime.ConsoleLevel;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>Host <see cref="EventTarget"/> behind a service worker's global object.</summary>
internal sealed class ServiceWorkerGlobalScopeHost : WorkerGlobalScopeHost;

/// <summary>Service Workers §4.4 <c>ExtendableEvent</c>: the event and its extend lifetime promises.</summary>
internal class ExtendableEventHost(string type, EventInit init) : Event(type, init)
{
    /// <summary>The number of lifetime promises that have not settled.</summary>
    public int PendingPromises { get; set; }

    public bool AnyRejected { get; set; }

    /// <summary>Runs once dispatch has ended and every lifetime promise has settled.</summary>
    public Action? Settled { get; set; }

    /// <summary>Service Workers "active": dispatching, or waiting on a lifetime promise.</summary>
    public bool IsActive => IsBeingDispatched || PendingPromises > 0;
}

/// <summary>
/// One running service worker (Service Workers "Run Service Worker"): its
/// thread and its realm. <see cref="ServiceWorkerJobs"/> starts it and reaches
/// it only through the members below, from any thread.
/// </summary>
internal sealed class ServiceWorkerInstance
{
    private readonly WorkerThread _thread;
    private readonly TaskCompletionSource<bool> _evaluated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile ServiceWorkerScope? _scope;

    private ServiceWorkerInstance(ServiceWorkerJobs jobs, ServiceWorkerRecord record, ServiceWorkerRegistrationRecord registration, ServiceWorkerStart start)
    {
        Record = record;
        _thread = new WorkerThread(thread =>
        {
            var (scope, steps) = ServiceWorkerScope.Create(thread, jobs, record, registration, start);
            _scope = scope;
            return steps;
        }, ex =>
        {
            _evaluated.TrySetResult(false);
            jobs.Console(ConsoleLevel.Error, $"Service worker stopped: {ex.Message}");
        }, () =>
        {
            _evaluated.TrySetResult(false);
            _scope?.Exit();
            jobs.Ended(this);
        }, CancellationToken.None);
    }

    public ServiceWorkerRecord Record { get; }

    /// <summary>The worker's own environment once its realm exists.</summary>
    public ServiceWorkerEnvironment? Environment => _scope?.Environment;

    /// <summary>Completes with true when the script ran without an exception.</summary>
    public Task<bool> Evaluated => _evaluated.Task;

    public static ServiceWorkerInstance Start(ServiceWorkerJobs jobs, ServiceWorkerRecord record, ServiceWorkerRegistrationRecord registration, ServiceWorkerStart start)
    {
        var instance = new ServiceWorkerInstance(jobs, record, registration, start);
        instance._thread.Post(() => instance._evaluated.TrySetResult(instance._scope!.Boot()), null);
        instance._thread.Start();
        return instance;
    }

    /// <summary>Fires an <c>ExtendableEvent</c> at the global and completes
    /// once its lifetime promises settle: true when none rejected.</summary>
    public Task<bool> FireLifecycleEvent(string type)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = _thread.Termination.Register(() => done.TrySetResult(false));
        done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        if (!_thread.Post(() => _scope!.FireLifecycle(type, done), null))
        {
            done.TrySetResult(false);
        }

        return done.Task;
    }

    public void PostMessage(SerializedMessage message, ServiceWorkerEnvironment source) =>
        _thread.Post(() => _scope!.Receive(message, source), null);

    /// <summary>Service Workers "Handle Fetch": fire <c>fetch</c> at the global and
    /// complete with the handler's decision. A worker that ends first falls back to the network.</summary>
    public Task<ServiceWorkerFetchOutcome> DispatchFetch(ServiceWorkerFetchRequest request)
    {
        var done = new TaskCompletionSource<ServiceWorkerFetchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = _thread.Termination.Register(() => done.TrySetResult(new ServiceWorkerFetchOutcome.Fallback()));
        done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        if (!_thread.Post(() => _scope!.FireFetch(request, done), null))
        {
            done.TrySetResult(new ServiceWorkerFetchOutcome.Fallback());
        }

        return done.Task;
    }

    public void Terminate() => _thread.Terminate();

    public bool Join(TimeSpan timeout) => _thread.Join(timeout);
}

/// <summary>
/// One service worker's realm (Service Workers §4.1 <c>ServiceWorkerGlobalScope</c>).
/// Every member runs on the worker's thread.
/// </summary>
internal sealed partial class ServiceWorkerScope
{
    private readonly JsRuntime _runtime;
    private readonly WorkerThread _thread;
    private readonly ServiceWorkerJobs _jobs;
    private readonly ServiceWorkerRecord _record;
    private readonly ServiceWorkerRegistrationRecord _registration;
    private readonly ServiceWorkerStart _start;
    private readonly ServiceWorkerGlobalScopeHost _host = new();
    private readonly Document _clientDocument = new();
    private readonly Origin _origin;
    private readonly StarlingUrl _url;
    private readonly TrustedTypePolicyFactory _trustedTypes;
    private JsObject? _extendableEventPrototype;

    private ServiceWorkerScope(WorkerThread thread, ServiceWorkerJobs jobs, ServiceWorkerRecord record, ServiceWorkerRegistrationRecord registration,
        ServiceWorkerStart start)
    {
        _thread = thread;
        _jobs = jobs;
        _record = record;
        _registration = registration;
        _start = start;
        _url = record.ScriptUrl;
        _origin = Origin.Of(_url);
        _runtime = new JsRuntime { AbortToken = thread.Termination };
        Realm = _runtime.Realm;
        DocumentCsp.Set(_clientDocument, new CspList(CspSelfOrigin.Of(_origin, _url), record.Policies));
        _trustedTypes = new TrustedTypePolicyFactory(() => Policies, static _ => { });
        Environment = new ServiceWorkerEnvironment(Realm, jobs, task => thread.Post(task, null))
        {
            Id = Guid.NewGuid().ToString(),
            StorageKey = registration.StorageKey,
            Origin = _origin,
            Policies = () => Policies.Snapshot(),
            Start = () => start,
            OwnWorker = record,
            CreationUrl = _url,
            AncestorOrigins = [],
        };
    }

    public JsRealm Realm { get; }

    public ServiceWorkerEnvironment Environment { get; }

    private CspList Policies => DocumentCsp.For(_clientDocument) ?? throw new InvalidOperationException("The service worker has no policies.");

    public static (ServiceWorkerScope Scope, WorkerThreadSteps Steps) Create(WorkerThread thread, ServiceWorkerJobs jobs, ServiceWorkerRecord record,
        ServiceWorkerRegistrationRecord registration, ServiceWorkerStart start)
    {
        var scope = new ServiceWorkerScope(thread, jobs, record, registration, start);
        scope.Install();
        jobs.Attach(scope.Environment);
        var realm = scope.Realm;
        var runtime = scope._runtime;
        return (scope, new WorkerThreadSteps(
            RunTask: task => runtime.WithActiveVm(() => scope.Guard(task)),
            HasPendingJobs: () => realm.Microtasks.PendingCount > 0 || MessagingBinding.HasPendingTasks(realm),
            RunPendingJobs: () =>
            {
                runtime.WithActiveVm(static () => { });
                MessagingBinding.RunPendingTasks(runtime);
            }));
    }

    /// <summary>Runs the worker's script. False when it did not parse or threw.</summary>
    public bool Boot() => WorkerRealms.RunClassic(_runtime, _record.Source, _url.ToString(), rethrow: false, compile: null);

    public void Exit()
    {
        WebSocketBinding.Shutdown(_runtime);
        FileApiBinding.Shutdown(_runtime);
    }

    /// <summary>Service Workers "Fire Functional Event" for <c>install</c> and <c>activate</c>.</summary>
    public void FireLifecycle(string type, TaskCompletionSource<bool> done)
    {
        var ev = new ExtendableEventHost(type, default) { IsTrusted = true };
        EventTargetBinding.Track(Realm, new JsEventWrapper(_extendableEventPrototype!, ev));
        _host.DispatchEvent(ev);
        if (ev.PendingPromises == 0)
        {
            done.TrySetResult(!ev.AnyRejected);
            return;
        }

        ev.Settled = () => done.TrySetResult(!ev.AnyRejected);
    }


    private void Guard(Action task)
    {
        try
        {
            task();
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(Realm, ex.Value, ex, "Uncaught");
        }
    }

    private void Install()
    {
        WorkerRealms.Install(new WorkerRealmSetup
        {
            Runtime = _runtime,
            Thread = _thread,
            Http = _start.Http,
            ClientDocument = _clientDocument,
            Origin = _origin,
            Url = _url.ToString(),
            IsSecureContext = true,
            Policies = () => Policies,
            TrustedTypes = _trustedTypes,
            Console = _jobs.Console,
            ForwardError = info => _jobs.Console(ConsoleLevel.Error, $"Uncaught {info.Message} ({info.Filename}:{info.Lineno})"),
            HoldOwner = static () => NoHold.Instance,
        });
        var realm = Realm;
        var global = realm.GlobalObject;
        var scopeProto = IdlInterfaces.Define<WorkerGlobalScopeHost>(realm, "WorkerGlobalScope", "EventTarget");
        var serviceProto = IdlInterfaces.Define<ServiceWorkerGlobalScopeHost>(realm, "ServiceWorkerGlobalScope", "WorkerGlobalScope");
        global.SetPrototypeOf(serviceProto);
        EventTargetBinding.BindWrapper(global, _host);
        var location = new WorkerLocation(_url);
        WorkerRealms.DefineScopeMembers(realm, scopeProto, () => location, _start.Navigator, isSecureContext: true, _trustedTypes,
            _start.Caches.ForKey(_registration.StorageKey), ImportScripts);
        ServiceWorkerBinding.InstallInterfaces(realm);
        InstallExtendableEvent(realm);
        InstallClientInterfaces(realm);

        // ServiceWorkerGlobalScope is [Global], so its members are on the global object.
        IdlInterfaces.Getter(realm, global, "registration", thisValue =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "registration");
            return IdlInterfaces.Wrap(realm, Environment.Registration(_registration));
        });
        IdlInterfaces.Getter(realm, global, "serviceWorker", thisValue =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "serviceWorker");
            return IdlInterfaces.Wrap(realm, Environment.Worker(_record));
        });
        IdlInterfaces.PromiseOperation(realm, global, "skipWaiting", 0, (thisValue, _) =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "skipWaiting");
            _jobs.SkipWaiting(_record);
            return JsValue.Undefined;
        });
        foreach (var type in (ReadOnlySpan<string>)["install", "activate", "fetch", "message", "messageerror"])
        {
            EventTargetBinding.DefineEventHandlerAccessor(realm, global, type, reflectWindow: false);
        }

        WorkerRealms.RemoveWindowOnlyInterfaces(realm);
        Generated.DeclarativeMembersGenerated.InstallDedicatedWorker(realm);
    }

    // Service Workers §4.4 ExtendableEvent. The generator binds only Window and
    // dedicated worker surfaces, so this interface is written here.
    private void InstallExtendableEvent(JsRealm realm)
    {
        var proto = new JsObject(realm.EventPrototype);
        EventTargetBinding.DefineSubtypeCtor(realm, proto, "ExtendableEvent",
            (type, init) => new ExtendableEventHost(type, EventTargetBinding.ReadInit(init)));
        EventTargetBinding.DefineMethod(realm, proto, "waitUntil", (thisValue, args) =>
        {
            if (!EventTargetBinding.TryGetHostEvent(thisValue, out var host) || host is not ExtendableEventHost ev)
            {
                throw new JsThrow(realm.NewTypeError("Illegal invocation: receiver is not an ExtendableEvent"));
            }

            IdlMarshal.RequireArguments(realm, args, 1, "ExtendableEvent", "waitUntil");
            AddLifetimePromise(realm, ev, ToPromise(realm, args[0]));
            return JsValue.Undefined;
        }, length: 1);
        _extendableEventPrototype = proto;
    }

    // Service Workers "add lifetime promise".
    private static void AddLifetimePromise(JsRealm realm, ExtendableEventHost ev, JsPromise promise)
    {
        if (!ev.IsTrusted)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'waitUntil': the event is not trusted.");
        }

        if (!ev.IsActive)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'waitUntil': the event handler has already finished.");
        }

        ev.PendingPromises++;
        void Settle(bool rejected)
        {
            // The count drops in a later microtask, so a handler can extend the
            // lifetime again from a reaction to this promise.
            realm.Microtasks.Enqueue(() =>
            {
                ev.AnyRejected |= rejected;
                ev.PendingPromises--;
                if (ev.PendingPromises == 0 && !ev.IsBeingDispatched)
                {
                    ev.Settled?.Invoke();
                }
            });
        }

        PromiseCtor.PerformPromiseThen(realm, promise,
            JsValue.Object(new JsNativeFunction(realm, "", 1, (_, _) =>
            {
                Settle(rejected: false);
                return JsValue.Undefined;
            })),
            JsValue.Object(new JsNativeFunction(realm, "", 1, (_, _) =>
            {
                Settle(rejected: true);
                return JsValue.Undefined;
            })));
    }

    // Web IDL conversion to Promise<any>: a native promise stays itself; any
    // other value becomes a promise resolved with it.
    private static JsPromise ToPromise(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is JsPromise promise)
        {
            return promise;
        }

        var resolved = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Resolve(realm, resolved, value);
        return resolved;
    }

    /// <summary>Service Workers §4.6 importScripts: while the worker installs, each
    /// script is fetched and stored in its script resource map. Later, only a
    /// stored script runs.</summary>
    private void ImportScripts(JsValue[] args)
    {
        var realm = Realm;
        var urls = new List<StarlingUrl>(args.Length);
        foreach (var arg in args)
        {
            var text = TrustedTypeSinks.ScriptUrl(realm, arg, "WorkerGlobalScope importScripts");
            var parsed = UrlParser.Parse(text, _url);
            if (parsed.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", $"Failed to execute 'importScripts': The URL '{text}' is invalid.");
            }

            urls.Add(parsed.Value);
        }

        bool installing;
        lock (_jobs.Registry.Lock)
        {
            installing = _record.State is ServiceWorkerState.Parsed or ServiceWorkerState.Installing;
        }

        foreach (var url in urls)
        {
            var key = url.ToString();
            if (!_record.ImportedScripts.TryGetValue(key, out var source))
            {
                if (!installing)
                {
                    throw DomExceptionBinding.Throw(realm, "NetworkError",
                        $"Failed to execute 'importScripts': {key} was not imported while the service worker installed.");
                }

                var client = new FetchClient(_url, _origin, Policies, EnvironmentLocalFiles.Of(realm, _clientDocument), new LiveReferrerPolicy(ReferrerPolicy.Unset))
                {
                    ServiceWorker = null,
                };
                var fetched = WorkerScriptFetch.FetchAsync(_start.Http, url, null, client, WorkerScriptKind.ImportedScript, _thread.Termination)
                    .GetAwaiter().GetResult();
                if (fetched.IsErr)
                {
                    throw DomExceptionBinding.Throw(realm, "NetworkError", $"Failed to execute 'importScripts': {fetched.Error}");
                }

                source = fetched.Value.Source;
                _record.ImportedScripts.TryAdd(key, source);
            }

            WorkerRealms.RunClassic(_runtime, source, key, rethrow: true, compile: null);
        }
    }

    private sealed class NoHold : IDisposable
    {
        public static readonly NoHold Instance = new();

        public void Dispose()
        {
        }
    }
}
