// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;
using ConsoleLevel = Starling.Js.Runtime.ConsoleLevel;

namespace Starling.Bindings;

/// <summary>Service Workers §2.4 job type.</summary>
internal enum ServiceWorkerJobKind
{
    Unknown = 0,
    Register,
    Update,
    Unregister,
}

/// <summary>The error a job promise rejects with: <c>TypeError</c> or a <c>DOMException</c> name.</summary>
internal sealed record ServiceWorkerJobError(string Name, string Message);

/// <summary>The environment that scheduled a job, and the job promise of its realm.
/// Only the environment's thread settles the promise.</summary>
internal sealed record ServiceWorkerJobRequester(ServiceWorkerEnvironment Client, JsPromise Promise);

/// <summary>Service Workers §2.4: one job.</summary>
internal sealed class ServiceWorkerJob
{
    public required ServiceWorkerJobKind Kind { get; init; }

    /// <summary>Null for a Soft Update, which has no client and no promise.</summary>
    public required ServiceWorkerJobRequester? Requester { get; init; }

    /// <summary>What starts the job's worker, or null when nothing can fetch its script.</summary>
    public required ServiceWorkerStart? Start { get; init; }

    public required StorageKey StorageKey { get; init; }

    public required StarlingUrl ScopeUrl { get; init; }

    /// <summary>The script URL of a register or update job; null for unregister.</summary>
    public required StarlingUrl? ScriptUrl { get; init; }

    public required bool IsModule { get; init; }

    public required ServiceWorkerUpdateViaCache UpdateViaCache { get; init; }

    /// <summary>The client's policies when it scheduled the job.</summary>
    public required CspList Policies { get; init; }
}

/// <summary>
/// The job queue and the running service workers of one
/// <see cref="ServiceWorkerRegistry"/> (Service Workers §2.4 and §3.6). Jobs
/// run one at a time on the thread pool. Each change of state queues a task on
/// every environment, which updates its objects and fires their events.
/// </summary>
internal sealed class ServiceWorkerJobs
{
    private static readonly ConditionalWeakTable<ServiceWorkerRegistry, ServiceWorkerJobs> All = [];
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);

    // Service Workers "stale": the last update check is older than this.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    private Task _queueTail = Task.CompletedTask;
    private readonly Lock _lock = new();
    private readonly List<ServiceWorkerEnvironment> _environments = [];
    private readonly Dictionary<ServiceWorkerRecord, ServiceWorkerRegistrationRecord> _containing = [];
    private readonly Dictionary<ServiceWorkerRecord, ServiceWorkerInstance> _running = [];

    // Service Workers "service worker client" active service worker: each controlled window and its worker.
    private readonly Dictionary<ServiceWorkerEnvironment, ServiceWorkerRecord> _controllers = [];

    // Completes when the worker becomes activated or redundant.
    private readonly Dictionary<ServiceWorkerRecord, TaskCompletionSource> _activated = [];

    // Running dedicated workers, which clients.matchAll() lists as worker clients.
    private readonly List<DedicatedWorkerServiceWorkers> _workerClients = [];

    // Registrations removed from the map that a client still uses.
    private readonly HashSet<ServiceWorkerRegistrationRecord> _uninstalling = [];
    private int _clients;
    private object? _navigation;

    private ServiceWorkerJobs(ServiceWorkerRegistry registry)
    {
        Registry = registry;

        // A registry read from a directory already holds active workers that no update job made.
        foreach (var registration in registry.All())
        {
            if (registration.Active is { } active)
            {
                _containing[active] = registration;
            }
        }
    }

    public ServiceWorkerRegistry Registry { get; }

    /// <summary>How a worker starts while no window of the host is open; null sends such a
    /// navigation to the network. <see cref="ServiceWorkerHosting.UseHost"/> sets it.</summary>
    internal ServiceWorkerHost? Host { get; set; }

    // A worker that a navigation started with host resources stops this long after the
    // navigation's fetch ends, unless a client has appeared. Chromium's idle timeout is 30 seconds.
    internal static readonly TimeSpan UnclaimedGrace = TimeSpan.FromSeconds(30);

    public static ServiceWorkerJobs For(ServiceWorkerRegistry registry) => All.GetValue(registry, static r => new ServiceWorkerJobs(r));

    /// <summary>The number of service workers whose threads run.</summary>
    internal int RunningCount
    {
        get
        {
            lock (_lock)
            {
                return _running.Count;
            }
        }
    }

    public void AddClient(ServiceWorkerEnvironment window)
    {
        lock (_lock)
        {
            _environments.Add(window);
            _clients++;
            _navigation = null;
        }
    }

    /// <summary>Service Workers "create the environment" for a window: the
    /// window is controlled when its URL matches a registration with an active
    /// worker. Runs on the window's thread before its scripts run.</summary>
    public void ControlAtCreation(ServiceWorkerEnvironment window)
    {
        if (window.StorageKey is not { } key || window.Container is not { } container
            || Registry.Match(key, window.CreationUrl) is not { } registration)
        {
            return;
        }

        lock (Registry.Lock)
        {
            if (registration.Active is not { State: ServiceWorkerState.Activating or ServiceWorkerState.Activated } active)
            {
                return;
            }

            lock (_lock)
            {
                _controllers[window] = active;
            }

            container.ControllerRecord = active;
        }
    }

    /// <summary>A window is gone. Its registration may now activate a waiting
    /// worker or finish unregistering. When no window is left, every service
    /// worker stops. A later client starts the active worker again.</summary>
    public void RemoveClient(ServiceWorkerEnvironment window)
    {
        ServiceWorkerRegistrationRecord? released = null;
        lock (_lock)
        {
            _environments.Remove(window);
            if (_controllers.Remove(window, out var controller))
            {
                _containing.TryGetValue(controller, out released);
            }

            _clients--;
        }

        if (released is not null)
        {
            _ = ReleasedAsync(released);
        }

        StopIdleWorkers();
    }

    /// <summary>Service Workers "Schedule Job": append before the thread pool can reorder jobs.</summary>
    public void Schedule(ServiceWorkerJob job)
    {
        lock (_lock)
        {
            _queueTail = _queueTail.ContinueWith(async _ =>
            {
                try
                {
                    await RunAsync(job).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Reject(job, new ServiceWorkerJobError("TypeError", ex.Message));
                }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>Service Workers <c>ServiceWorker.postMessage()</c>: run the
    /// worker if it is stopped, then fire <c>message</c> at its global with
    /// <paramref name="source"/> as the event's source.</summary>
    public void PostMessage(ServiceWorkerEnvironment source, ServiceWorkerRecord worker, SerializedMessage message)
    {
        lock (Registry.Lock)
        {
            if (worker.State == ServiceWorkerState.Redundant)
            {
                return;
            }
        }

        if (Run(worker, source.Start()) is { } instance)
        {
            instance.PostMessage(message, source);
        }
    }

    /// <summary>Service Workers <c>skipWaiting()</c>.</summary>
    public void SkipWaiting(ServiceWorkerRecord worker)
    {
        ServiceWorkerRegistrationRecord? registration;
        lock (Registry.Lock)
        {
            worker.SkipWaiting = true;
        }

        lock (_lock)
        {
            _containing.TryGetValue(worker, out registration);
        }

        if (registration is not null)
        {
            _ = Task.Run(() => TryActivateAsync(registration, start: null));
        }
    }

    /// <summary>Service Workers <c>Client.postMessage()</c>: queue the message on
    /// the client's container, from <paramref name="sender"/>.</summary>
    public static void PostToClient(ServiceWorkerContainerHandle client, ServiceWorkerRecord sender, SerializedMessage message, string origin) =>
        client.Environment.Post(() => client.DeliverMessage(message, sender, origin));

    /// <summary>The windows of <paramref name="storageKey"/>, oldest first, with
    /// the worker that controls each, or null.</summary>
    public List<(ServiceWorkerEnvironment Window, ServiceWorkerRecord? Controller)> Clients(StorageKey storageKey)
    {
        lock (_lock)
        {
            var clients = new List<(ServiceWorkerEnvironment, ServiceWorkerRecord?)>();
            foreach (var environment in _environments)
            {
                if (environment is { IsWindow: true, Container.Closed: false } && environment.StorageKey is { } key && key.Equals(storageKey))
                {
                    clients.Add((environment, _controllers.GetValueOrDefault(environment)));
                }
            }

            return clients;
        }
    }

    /// <summary>A dedicated worker started. Runs on the worker's thread.</summary>
    public void AddWorkerClient(DedicatedWorkerServiceWorkers worker)
    {
        lock (_lock)
        {
            _workerClients.Add(worker);
            if (worker.Container is { } container)
            {
                _environments.Add(container.Environment);
            }
        }
    }

    /// <summary>A dedicated worker ended. Runs on the worker's thread. As for a
    /// window, its controller's registration may now activate a waiting worker
    /// or finish unregistering.</summary>
    public void RemoveWorkerClient(DedicatedWorkerServiceWorkers worker)
    {
        ServiceWorkerRegistrationRecord? released = null;
        lock (_lock)
        {
            _workerClients.Remove(worker);
            if (worker.Container is { } container)
            {
                _environments.Remove(container.Environment);
            }

            if (worker.Controller is { } controller)
            {
                _containing.TryGetValue(controller, out released);
            }
        }

        if (released is not null)
        {
            _ = Task.Run(() => ReleasedAsync(released));
        }
    }

    /// <summary>The running dedicated workers of <paramref name="storageKey"/>, oldest first.</summary>
    public List<DedicatedWorkerServiceWorkers> WorkerClients(StorageKey storageKey)
    {
        lock (_lock)
        {
            return [.. _workerClients.Where(w => w.StorageKey is { } key && key.Equals(storageKey))];
        }
    }

    /// <summary>Service Workers <c>clients.claim()</c>: <paramref name="worker"/>
    /// controls every window and dedicated worker of its registration's scope.</summary>
    public void Claim(ServiceWorkerRecord worker)
    {
        ServiceWorkerRegistrationRecord? registration;
        lock (_lock)
        {
            _containing.TryGetValue(worker, out registration);
        }

        if (registration is null)
        {
            return;
        }

        foreach (var (window, controller) in Clients(registration.StorageKey))
        {
            if (!ReferenceEquals(controller, worker) && ReferenceEquals(Registry.Match(registration.StorageKey, window.CreationUrl), registration))
            {
                SetController(window, worker);
            }
        }

        foreach (var client in WorkerClients(registration.StorageKey))
        {
            if (!ReferenceEquals(client.Controller, worker) && ReferenceEquals(Registry.Match(registration.StorageKey, client.Url), registration))
            {
                client.SetController(worker);
            }
        }
    }

    /// <summary>Service Workers "Handle Fetch" for a request of a controlled
    /// window: fire <c>fetch</c> at <paramref name="worker"/>'s global and
    /// complete with what its handler decided. <paramref name="start"/> starts the
    /// worker when it is stopped.</summary>
    public async Task<ServiceWorkerFetchOutcome> HandleFetchAsync(ServiceWorkerRecord worker, ServiceWorkerStart? start, ServiceWorkerFetchRequest request)
    {
        Task? activated = null;
        lock (Registry.Lock)
        {
            if (worker.State == ServiceWorkerState.Redundant)
            {
                return new ServiceWorkerFetchOutcome.Fallback();
            }

            if (worker.State != ServiceWorkerState.Activated)
            {
                lock (_lock)
                {
                    activated = Activation(worker).Task;
                }
            }
        }

        if (activated is not null)
        {
            await activated.ConfigureAwait(false);
        }

        var outcome = Route(worker, start, request);
        if (outcome is null)
        {
            if (Run(worker, start) is not { } instance)
            {
                return new ServiceWorkerFetchOutcome.Fallback();
            }

            outcome = await instance.DispatchFetch(request).ConfigureAwait(false);
        }

        // Service Workers "Handle Fetch": a request of a stale registration invokes Soft Update.
        // A navigation always does, in HandleNavigationAsync.
        if (request.Request.Mode != RequestMode.Navigate && StaleRegistration(worker, start) is { } stale)
        {
            SoftUpdate(stale, Host?.Start(stale) ?? start);
        }

        return outcome;
    }

    // Service Workers “Get Router Source”. A null result goes to the handler; a cache miss goes to the network.
    private ServiceWorkerFetchOutcome? Route(ServiceWorkerRecord worker, ServiceWorkerStart? start, ServiceWorkerFetchRequest fetch)
    {
        if (worker.Routes.IsEmpty && fetch.NavigationPreload is null)
        {
            return worker.HandlesFetch ? null : new ServiceWorkerFetchOutcome.Fallback();
        }

        ServiceWorkerRegistrationRecord? registration;
        bool running;
        lock (_lock)
        {
            _containing.TryGetValue(worker, out registration);
            running = _running.ContainsKey(worker);
        }

        if (registration is null)
        {
            return new ServiceWorkerFetchOutcome.Fallback();
        }

        foreach (var route in worker.Routes)
        {
            if (!route.Condition.Matches(fetch.Request, running))
            {
                continue;
            }

            if (route.Source is RouteSource.Race && fetch.Request.Method == "GET")
            {
                return Run(worker, start) is { } instance
                    ? new ServiceWorkerFetchOutcome.Race(instance.DispatchFetch(fetch))
                    : new ServiceWorkerFetchOutcome.Fallback();
            }

            if (route.Source is RouteSource.FetchEvent or RouteSource.Race)
            {
                break;
            }

            if (route.Source is RouteSource.Cache cache && start is not null)
            {
                var map = start.Caches.ForKey(registration.StorageKey);
                var cached = QueryCache(map, cache.Name, fetch.Request);
                if (cached is not null)
                {
                    if (cached.Response.Opaque is { UrlList: [.., var url] } opaque
                        && !StarlingHttpClient.AllowsResource(Origin.Of(worker.ScriptUrl), url, opaque.Headers,
                            EmbedderPolicy.UnsafeNone, opaque.RequestIncludesCredentials))
                    {
                        return new ServiceWorkerFetchOutcome.Fallback();
                    }

                    return new ServiceWorkerFetchOutcome.Respond(CacheItem.CopyOf(cached.Response),
                        cached.Body is { } bytes ? new MemoryStream(bytes.ToArray(), writable: false) : null);
                }
            }

            return new ServiceWorkerFetchOutcome.Fallback();
        }

        if (!worker.HandlesFetch)
        {
            return new ServiceWorkerFetchOutcome.Fallback();
        }

        fetch.StartPreload(Registry, registration);
        return null;
    }

    private static CachedResponse? QueryCache(CacheNameMap map, string? name, FetchRequest request)
    {
        if (name is not null)
        {
            return map.Find(name)?.Query(request, default).FirstOrDefault()?.Response;
        }

        foreach (var cache in map.Caches())
        {
            if (cache.Query(request, default) is [var first, ..])
            {
                return first.Response;
            }
        }

        return null;
    }

    private ServiceWorkerRegistrationRecord? StaleRegistration(ServiceWorkerRecord worker, ServiceWorkerStart? start)
    {
        ServiceWorkerRegistrationRecord? registration;
        lock (_lock)
        {
            _containing.TryGetValue(worker, out registration);
        }

        if (start is null || registration is null)
        {
            return null;
        }

        lock (Registry.Lock)
        {
            return IsStale(registration, start.Http.TimeProvider) ? registration : null;
        }
    }

    /// <summary>Service Workers "Handle Fetch" for a navigation request: fire
    /// <c>fetch</c> at the active worker of <paramref name="registration"/>. A stopped
    /// worker starts with the resources of an open window of the host, or else with the
    /// host's own resources; without either, the navigation goes to the network.</summary>
    public async Task<ServiceWorkerFetchOutcome> HandleNavigationAsync(ServiceWorkerRegistrationRecord registration, ServiceWorkerFetchRequest request)
    {
        ServiceWorkerRecord? active;
        lock (Registry.Lock)
        {
            active = registration.Active;
        }

        if (active is null)
        {
            return new ServiceWorkerFetchOutcome.Fallback();
        }

        ServiceWorkerStart? start = null;
        foreach (var environment in Environments())
        {
            if (environment is { OwnWorker: null, Container.Closed: false } && environment.Start() is { } windowStart)
            {
                start = windowStart;
                break;
            }
        }

        var host = Host;
        var updateStart = host?.Start(registration) ?? start;
        var navigation = host is null ? null : BeginNavigation();
        try
        {
            return await HandleFetchAsync(active, start ?? updateStart, request).ConfigureAwait(false);
        }
        finally
        {
            // Arm the grace period before returning control to a host that can advance the clock.
            if (navigation is not null && host is not null)
            {
                _ = StopIfUnclaimedAsync(navigation, host.Time);
            }

            SoftUpdate(registration, updateStart);
        }
    }

    // The outgoing document closes before the new window joins. A worker can navigate
    // outside its own scope, where no registration handles the destination request.
    internal void KeepAliveForClientNavigation()
    {
        if (Host is { } host)
        {
            _ = StopIfUnclaimedAsync(BeginNavigation(), host.Time);
        }
    }

    private object BeginNavigation()
    {
        lock (_lock)
        {
            return _navigation = new object();
        }
    }

    private void SoftUpdate(ServiceWorkerRegistrationRecord registration, ServiceWorkerStart? start)
    {
        ServiceWorkerRecord? newest;
        ServiceWorkerUpdateViaCache updateViaCache;
        lock (Registry.Lock)
        {
            newest = registration.NewestWorker;
            updateViaCache = registration.UpdateViaCache;
        }

        if (newest is null || start is null)
        {
            return;
        }

        Schedule(new ServiceWorkerJob
        {
            Kind = ServiceWorkerJobKind.Update,
            Requester = null,
            Start = start,
            StorageKey = registration.StorageKey,
            ScopeUrl = registration.ScopeUrl,
            ScriptUrl = newest.ScriptUrl,
            IsModule = newest.IsModule,
            UpdateViaCache = updateViaCache,
            Policies = new CspList(CspSelfOrigin.Of(Origin.Of(registration.ScopeUrl), registration.ScopeUrl), []),
        });
    }

    /// <summary>A console line from a service worker, for every window.</summary>
    public void Console(ConsoleLevel level, string text)
    {
        foreach (var environment in Environments())
        {
            if (environment.IsWindow)
            {
                environment.Post(() => environment.Realm.ConsoleSink(level, text));
            }
        }
    }

    public void Attach(ServiceWorkerEnvironment environment)
    {
        lock (_lock)
        {
            _environments.Add(environment);
        }
    }

    /// <summary>The worker's thread has ended.</summary>
    public void Ended(ServiceWorkerInstance instance)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(instance.Record, out var running) && ReferenceEquals(running, instance))
            {
                _running.Remove(instance.Record);
            }

            if (instance.Environment is { } environment)
            {
                _environments.Remove(environment);
            }
        }
    }

    private async Task RunAsync(ServiceWorkerJob job)
    {
        switch (job.Kind)
        {
            case ServiceWorkerJobKind.Register:
                await RegisterAsync(job).ConfigureAwait(false);
                break;
            case ServiceWorkerJobKind.Update:
                await UpdateAsync(job).ConfigureAwait(false);
                break;
            case ServiceWorkerJobKind.Unregister:
                Unregister(job);
                break;
            default:
                throw new InvalidOperationException($"Unknown job kind {job.Kind}.");
        }
    }

    // Service Workers §2.3: a registration is stale 24 hours after its last update check. Call with Registry.Lock held.
    private static bool IsStale(ServiceWorkerRegistrationRecord registration, TimeProvider time) =>
        registration.LastUpdateCheckTime is { } last && time.GetUtcNow() - last > StaleAfter;

    /// <summary>Service Workers "Update" and §4.6 <c>importScripts()</c>: the cache mode of a request for a script
    /// that the main script imports. It bypasses the cache when updateViaCache is <c>none</c> or the registration is stale.</summary>
    internal RequestCache ImportsCacheMode(ServiceWorkerRegistrationRecord registration, TimeProvider time)
    {
        lock (Registry.Lock)
        {
            return registration.UpdateViaCache == ServiceWorkerUpdateViaCache.None || IsStale(registration, time)
                ? RequestCache.NoCache
                : RequestCache.Default;
        }
    }

    // Service Workers "Register".
    private async Task RegisterAsync(ServiceWorkerJob job)
    {
        var registration = Registry.Get(job.StorageKey, job.ScopeUrl);
        if (registration is not null)
        {
            lock (Registry.Lock)
            {
                if (registration.NewestWorker is { } newest
                    && newest.ScriptUrl.ToString() == job.ScriptUrl!.ToString()
                    && newest.IsModule == job.IsModule
                    && registration.UpdateViaCache == job.UpdateViaCache)
                {
                    Resolve(job, registration);
                    return;
                }

                registration.UpdateViaCache = job.UpdateViaCache;
            }
        }
        else
        {
            Registry.Set(job.StorageKey, job.ScopeUrl, job.UpdateViaCache);
        }

        await UpdateAsync(job).ConfigureAwait(false);
    }

    // Service Workers "Update".
    private async Task UpdateAsync(ServiceWorkerJob job)
    {
        var registration = Registry.Get(job.StorageKey, job.ScopeUrl);
        if (registration is null)
        {
            Reject(job, new ServiceWorkerJobError("TypeError", "The registration was removed."));
            return;
        }

        ServiceWorkerRecord? newest;
        lock (Registry.Lock)
        {
            newest = registration.NewestWorker;
        }

        var scriptUrl = job.ScriptUrl!;
        if (job.Kind == ServiceWorkerJobKind.Update && newest is not null && newest.ScriptUrl.ToString() != scriptUrl.ToString())
        {
            Reject(job, new ServiceWorkerJobError("TypeError", "The script URL changed."));
            return;
        }

        if (job.Start is not { } start)
        {
            Reject(job, new ServiceWorkerJobError("TypeError", "The client cannot fetch the script."));
            return;
        }

        // Service Workers "Update": updateViaCache and staleness choose which fetches bypass the HTTP cache.
        RequestCache scriptCache;
        lock (Registry.Lock)
        {
            var stale = newest is not null && IsStale(registration, start.Http.TimeProvider);
            scriptCache = registration.UpdateViaCache != ServiceWorkerUpdateViaCache.All || stale ? RequestCache.NoCache : RequestCache.Default;
        }

        var importsCache = ImportsCacheMode(registration, start.Http.TimeProvider);

        var fetched = await ServiceWorkerScriptFetch.FetchAsync(
                start.Http, scriptUrl, registration.ScopeUrl, job.Policies, scriptCache, CancellationToken.None)
            .ConfigureAwait(false);
        if (fetched.IsErr)
        {
            var name = fetched.Error.Error == ServiceWorkerFetchError.Security ? "SecurityError" : "TypeError";
            Reject(job, new ServiceWorkerJobError(name, $"Failed to register a ServiceWorker: {fetched.Error.Message}"));
            if (newest is null)
            {
                Registry.Remove(registration);
            }

            return;
        }

        lock (Registry.Lock)
        {
            registration.LastUpdateCheckTime = start.Http.TimeProvider.GetUtcNow();
        }

        // An unchanged script changes no other state, so the new check time is saved here.
        Registry.Save();

        var script = fetched.Value;
        if (newest is not null && newest.ScriptUrl.ToString() == script.Url.ToString() && newest.IsModule == job.IsModule
            && string.Equals(newest.Source, script.Source, StringComparison.Ordinal)
            && !await ServiceWorkerScriptFetch.ImportsChangedAsync(start.Http, newest, importsCache, CancellationToken.None).ConfigureAwait(false))
        {
            Resolve(job, registration);
            return;
        }

        var worker = new ServiceWorkerRecord(script.Url, job.IsModule, script.Source, script.Policies);
        lock (_lock)
        {
            _containing[worker] = registration;
        }

        var instance = Run(worker, start);
        if (instance is null || !await instance.Evaluated.ConfigureAwait(false))
        {
            Stop(worker);
            Reject(job, new ServiceWorkerJobError("TypeError", $"Failed to register a ServiceWorker: the script {script.Url} threw an exception."));
            if (newest is null)
            {
                Registry.Remove(registration);
            }

            return;
        }

        await InstallAsync(job, registration, worker, instance).ConfigureAwait(false);
    }

    // Service Workers "Install".
    private async Task InstallAsync(ServiceWorkerJob job, ServiceWorkerRegistrationRecord registration, ServiceWorkerRecord worker, ServiceWorkerInstance instance)
    {
        ServiceWorkerRecord? newest;
        lock (Registry.Lock)
        {
            newest = registration.NewestWorker;
        }

        SetSlot(registration, ServiceWorkerSlot.Installing, worker);
        SetState(worker, ServiceWorkerState.Installing);
        Resolve(job, registration);
        foreach (var environment in Environments())
        {
            environment.Post(() => environment.UpdateFound(registration));
        }

        if (!await instance.FireLifecycleEvent("install").ConfigureAwait(false))
        {
            Stop(worker);
            SetState(worker, ServiceWorkerState.Redundant);
            SetSlot(registration, ServiceWorkerSlot.Installing, null);
            if (newest is null)
            {
                Registry.Remove(registration);
            }

            return;
        }

        ServiceWorkerRecord? redundant;
        lock (Registry.Lock)
        {
            redundant = registration.Waiting;
        }

        if (redundant is not null)
        {
            Stop(redundant);
        }

        SetSlot(registration, ServiceWorkerSlot.Waiting, worker);
        SetSlot(registration, ServiceWorkerSlot.Installing, null);
        SetState(worker, ServiceWorkerState.Installed);
        if (redundant is not null)
        {
            SetState(redundant, ServiceWorkerState.Redundant);
        }

        await TryActivateAsync(registration, job.Start).ConfigureAwait(false);
    }

    // Service Workers "Try Activate".
    private async Task TryActivateAsync(ServiceWorkerRegistrationRecord registration, ServiceWorkerStart? start)
    {
        ServiceWorkerRecord? previous, worker;
        lock (Registry.Lock)
        {
            worker = registration.Waiting;
            previous = registration.Active;
            if (worker is null || registration.Installing is not null || previous?.State == ServiceWorkerState.Activating
                || !Registry.Contains(registration) || (!worker.SkipWaiting && IsInUse(previous)))
            {
                return;
            }

            // Activate steps 3 and 4 run in the same lock, so a second Try Activate stops here.
            registration.Active = worker;
            registration.Waiting = null;
            worker.State = ServiceWorkerState.Activating;
        }

        // Service Workers "Activate".
        if (previous is not null)
        {
            Stop(previous);
            SetState(previous, ServiceWorkerState.Redundant);
        }

        QueueSlot(registration, ServiceWorkerSlot.Active, worker);
        QueueSlot(registration, ServiceWorkerSlot.Waiting, null);
        QueueState(worker, ServiceWorkerState.Activating);

        // Every client of the previous worker now uses the new one.
        if (previous is not null)
        {
            foreach (var (window, controller) in Clients(registration.StorageKey))
            {
                if (ReferenceEquals(controller, previous))
                {
                    SetController(window, worker);
                }
            }

            foreach (var client in WorkerClients(registration.StorageKey))
            {
                if (ReferenceEquals(client.Controller, previous))
                {
                    client.SetController(worker);
                }
            }
        }
        foreach (var environment in Environments())
        {
            if (environment.Container is { } container)
            {
                environment.Post(container.ResolveReady);
            }
        }

        if (Run(worker, start) is { } instance)
        {
            await instance.FireLifecycleEvent("activate").ConfigureAwait(false);
        }

        SetState(worker, ServiceWorkerState.Activated);

        // A registry in a directory keeps the worker that is now active, so a later engine starts it.
        Registry.Save();
    }

    // A worker is in use while a window or a dedicated worker has it as controller.
    private bool IsInUse(ServiceWorkerRecord? worker)
    {
        if (worker is null)
        {
            return false;
        }

        lock (_lock)
        {
            return _controllers.ContainsValue(worker) || _workerClients.Exists(client => ReferenceEquals(client.Controller, worker));
        }
    }

    // A client stopped using a worker of registration: a waiting worker may activate,
    // and an unregistered registration that no client uses is cleared.
    private async Task ReleasedAsync(ServiceWorkerRegistrationRecord registration)
    {
        ServiceWorkerRecord? active;
        lock (Registry.Lock)
        {
            active = registration.Active;
        }

        if (IsInUse(active))
        {
            return;
        }

        lock (_lock)
        {
            if (_uninstalling.Remove(registration))
            {
                _queueTail = _queueTail.ContinueWith(_ => ClearRegistration(registration), TaskScheduler.Default);
                return;
            }
        }

        await TryActivateAsync(registration, start: null).ConfigureAwait(false);
    }

    private TaskCompletionSource Activation(ServiceWorkerRecord worker)
    {
        if (!_activated.TryGetValue(worker, out var activation))
        {
            activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activated.Add(worker, activation);
        }

        return activation;
    }

    // Service Workers "Notify Controller Change" for one window.
    private void SetController(ServiceWorkerEnvironment window, ServiceWorkerRecord worker)
    {
        lock (_lock)
        {
            if (!_environments.Contains(window))
            {
                return;
            }

            _controllers[window] = worker;
        }

        if (window.Container is { } container)
        {
            window.Post(() => container.ChangeController(worker));
        }
    }

    // Service Workers "Unregister". No client uses a registration yet, so it is cleared at once.
    private void Unregister(ServiceWorkerJob job)
    {
        if (Registry.Get(job.StorageKey, job.ScopeUrl) is not { } registration)
        {
            Settle(job, (realm, promise) => PromiseCtor.Resolve(realm, promise, JsValue.False));
            return;
        }

        Registry.Remove(registration);
        Settle(job, (realm, promise) => PromiseCtor.Resolve(realm, promise, JsValue.True));
        ServiceWorkerRecord? active;
        lock (Registry.Lock)
        {
            active = registration.Active;
        }

        if (IsInUse(active))
        {
            lock (_lock)
            {
                _uninstalling.Add(registration);
            }

            return;
        }

        ClearRegistration(registration);
    }

    // Service Workers "Clear Registration".
    private void ClearRegistration(ServiceWorkerRegistrationRecord registration)
    {
        foreach (var slot in (ReadOnlySpan<ServiceWorkerSlot>)[ServiceWorkerSlot.Installing, ServiceWorkerSlot.Waiting, ServiceWorkerSlot.Active])
        {
            ServiceWorkerRecord? worker;
            lock (Registry.Lock)
            {
                worker = slot switch
                {
                    ServiceWorkerSlot.Installing => registration.Installing,
                    ServiceWorkerSlot.Waiting => registration.Waiting,
                    _ => registration.Active,
                };
            }

            if (worker is null)
            {
                continue;
            }

            Stop(worker);
            SetState(worker, ServiceWorkerState.Redundant);
            SetSlot(registration, slot, null);
        }
    }

    // Service Workers "Run Service Worker": the running instance, started when it is not running.
    private ServiceWorkerInstance? Run(ServiceWorkerRecord worker, ServiceWorkerStart? start)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(worker, out var running))
            {
                return running;
            }

            if (start is null || (_clients == 0 && _navigation is null) || !_containing.TryGetValue(worker, out var registration))
            {
                return null;
            }

            var instance = ServiceWorkerInstance.Start(this, worker, registration, start);
            _running.Add(worker, instance);
            return instance;
        }
    }

    // A navigation that fails, or whose response opens no window, leaves its worker with no
    // client. Nothing else would stop it, so it stops after the grace period.
    private async Task StopIfUnclaimedAsync(object navigation, TimeProvider time)
    {
        await Task.Delay(UnclaimedGrace, time, CancellationToken.None).ConfigureAwait(false);
        StopUnclaimed(navigation);
    }

    /// <summary>Stops every running worker while no client is open, and waits for its thread.
    /// The host calls it when it closes, and the grace period after a cold-start navigation does too.</summary>
    internal void StopUnclaimed(object? navigation)
    {
        lock (_lock)
        {
            if (navigation is not null && !ReferenceEquals(_navigation, navigation))
            {
                return;
            }

            _navigation = null;
        }

        StopIdleWorkers();
    }

    private void StopIdleWorkers()
    {
        // The last client can release a waiting worker. Keep its thread and the
        // host resources alive through activate, but bound a stuck waitUntil().
        List<Task>? pending = null;
        lock (Registry.Lock)
        {
            lock (_lock)
            {
                if (_clients > 0 || _navigation is not null)
                {
                    return;
                }

                foreach (var worker in _running.Keys)
                {
                    if (worker.State is ServiceWorkerState.Installed or ServiceWorkerState.Activating)
                    {
                        (pending ??= []).Add(Activation(worker).Task);
                    }
                }
            }
        }

        if (pending is not null)
        {
            Task.WhenAll(pending).Wait(JoinTimeout);
        }

        ServiceWorkerInstance[] stop;
        lock (_lock)
        {
            if (_clients > 0 || _navigation is not null)
            {
                return;
            }

            stop = [.. _running.Values];
            _running.Clear();
            foreach (var instance in stop)
            {
                if (instance.Environment is { } environment)
                {
                    _environments.Remove(environment);
                }
            }
        }

        foreach (var instance in stop)
        {
            instance.Terminate();
        }

        foreach (var instance in stop)
        {
            instance.Join(JoinTimeout);
        }
    }

    // Service Workers "Terminate Service Worker".
    private void Stop(ServiceWorkerRecord worker)
    {
        ServiceWorkerInstance? instance;
        lock (_lock)
        {
            _running.Remove(worker, out instance);
            if (instance?.Environment is { } environment)
            {
                _environments.Remove(environment);
            }
        }

        instance?.Terminate();
    }

    private void SetState(ServiceWorkerRecord worker, ServiceWorkerState state)
    {
        lock (Registry.Lock)
        {
            worker.State = state;
        }

        if (state is ServiceWorkerState.Activated or ServiceWorkerState.Redundant)
        {
            lock (_lock)
            {
                Activation(worker).TrySetResult();
            }
        }

        QueueState(worker, state);
    }

    private void QueueState(ServiceWorkerRecord worker, ServiceWorkerState state)
    {
        foreach (var environment in Environments())
        {
            environment.Post(() => environment.WorkerStateChanged(worker, state));
        }
    }

    private void SetSlot(ServiceWorkerRegistrationRecord registration, ServiceWorkerSlot slot, ServiceWorkerRecord? worker)
    {
        lock (Registry.Lock)
        {
            switch (slot)
            {
                case ServiceWorkerSlot.Installing:
                    registration.Installing = worker;
                    break;
                case ServiceWorkerSlot.Waiting:
                    registration.Waiting = worker;
                    break;
                case ServiceWorkerSlot.Active:
                    registration.Active = worker;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(slot));
            }
        }

        QueueSlot(registration, slot, worker);
    }

    private void QueueSlot(ServiceWorkerRegistrationRecord registration, ServiceWorkerSlot slot, ServiceWorkerRecord? worker)
    {
        foreach (var environment in Environments())
        {
            environment.Post(() => environment.RegistrationSlotChanged(registration, slot, worker));
        }
    }

    private ServiceWorkerEnvironment[] Environments()
    {
        lock (_lock)
        {
            return [.. _environments];
        }
    }

    // Service Workers "Resolve Job Promise".
    private void Resolve(ServiceWorkerJob job, ServiceWorkerRegistrationRecord registration)
    {
        if (job.Requester is not { Client: var environment })
        {
            return;
        }

        var view = RegistrationView.Of(Registry, registration);
        Settle(job, (realm, promise) => PromiseCtor.Resolve(realm, promise, IdlInterfaces.Wrap(realm, environment.Registration(registration, view))));
    }

    // Service Workers "Reject Job Promise".
    private static void Reject(ServiceWorkerJob job, ServiceWorkerJobError error)
    {
        Settle(job, (realm, promise) => PromiseCtor.Reject(realm, promise, ServiceWorkerBinding.Error(realm, error)));
    }

    // A Soft Update has no promise, so its outcome goes nowhere.
    private static void Settle(ServiceWorkerJob job, Action<JsRealm, JsPromise> settle)
    {
        if (job.Requester is not { } requester)
        {
            return;
        }

        requester.Client.Post(() =>
        {
            if (requester.Promise.State == PromiseState.Pending)
            {
                settle(requester.Client.Realm, requester.Promise);
            }
        });
    }
}
