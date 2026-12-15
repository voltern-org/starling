// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Fetch;
using Starling.Net.Csp;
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

/// <summary>Service Workers §2.4: one job, and the promise of the environment that scheduled it.</summary>
internal sealed class ServiceWorkerJob
{
    public required ServiceWorkerJobKind Kind { get; init; }

    public required ServiceWorkerEnvironment Client { get; init; }

    /// <summary>A promise of <see cref="Client"/>'s realm. Only its thread settles it.</summary>
    public required JsPromise Promise { get; init; }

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

    private readonly SemaphoreSlim _queue = new(1, 1);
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

    private ServiceWorkerJobs(ServiceWorkerRegistry registry) => Registry = registry;

    public ServiceWorkerRegistry Registry { get; }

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
        ServiceWorkerInstance[] stop = [];
        ServiceWorkerRegistrationRecord? released = null;
        lock (_lock)
        {
            _environments.Remove(window);
            if (_controllers.Remove(window, out var controller))
            {
                _containing.TryGetValue(controller, out released);
            }

            _clients--;
            if (_clients == 0)
            {
                stop = [.. _running.Values];
            }
        }

        if (released is not null)
        {
            _ = Task.Run(() => ReleasedAsync(released));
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

    /// <summary>Queue <paramref name="job"/> and return its promise.</summary>
    public JsValue Schedule(ServiceWorkerJob job)
    {
        _ = Task.Run(async () =>
        {
            await _queue.WaitAsync().ConfigureAwait(false);
            try
            {
                await RunAsync(job).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Reject(job, new ServiceWorkerJobError("TypeError", ex.Message));
            }
            finally
            {
                _queue.Release();
            }
        });
        return JsValue.Object(job.Promise);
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
                if (environment is { Container.Closed: false, DedicatedWorker: null } && environment.StorageKey is { } key && key.Equals(storageKey))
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

        if (Run(worker, start) is not { } instance)
        {
            return new ServiceWorkerFetchOutcome.Fallback();
        }

        return await instance.DispatchFetch(request).ConfigureAwait(false);
    }

    /// <summary>Service Workers "Handle Fetch" for a navigation request: fire
    /// <c>fetch</c> at the active worker of <paramref name="registration"/>. A stopped
    /// worker starts with the resources of an open window of the host; without one,
    /// the navigation goes to the network.</summary>
    public Task<ServiceWorkerFetchOutcome> HandleNavigationAsync(ServiceWorkerRegistrationRecord registration, ServiceWorkerFetchRequest request)
    {
        ServiceWorkerRecord? active;
        lock (Registry.Lock)
        {
            active = registration.Active;
        }

        if (active is null)
        {
            return Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());
        }

        ServiceWorkerStart? start = null;
        foreach (var environment in Environments())
        {
            if (environment.Container is { Closed: false } && environment.Start() is { } windowStart)
            {
                start = windowStart;
                break;
            }
        }

        return HandleFetchAsync(active, start, request);
    }

    /// <summary>A console line from a service worker, for every window.</summary>
    public void Console(ConsoleLevel level, string text)
    {
        foreach (var environment in Environments())
        {
            if (environment is { Container: not null, DedicatedWorker: null })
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

        if (job.Client.Start() is not { } start)
        {
            Reject(job, new ServiceWorkerJobError("TypeError", "The client cannot fetch the script."));
            return;
        }

        var fetched = await ServiceWorkerScriptFetch.FetchAsync(start.Http, scriptUrl, registration.ScopeUrl, job.Policies, CancellationToken.None)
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

        var script = fetched.Value;
        if (newest is not null && newest.ScriptUrl.ToString() == script.Url.ToString() && newest.IsModule == job.IsModule
            && string.Equals(newest.Source, script.Source, StringComparison.Ordinal))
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

        await TryActivateAsync(registration, job.Client.Start()).ConfigureAwait(false);
    }

    // Service Workers "Try Activate". No service worker controls a client yet,
    // so a waiting worker always activates.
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

        bool clear;
        lock (_lock)
        {
            clear = _uninstalling.Remove(registration);
        }

        if (clear)
        {
            await _queue.WaitAsync().ConfigureAwait(false);
            try
            {
                ClearRegistration(registration);
            }
            finally
            {
                _queue.Release();
            }

            return;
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
        var realm = job.Client.Realm;
        if (Registry.Get(job.StorageKey, job.ScopeUrl) is not { } registration)
        {
            Settle(job, () => PromiseCtor.Resolve(realm, job.Promise, JsValue.False));
            return;
        }

        Registry.Remove(registration);
        Settle(job, () => PromiseCtor.Resolve(realm, job.Promise, JsValue.True));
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

            if (start is null || _clients == 0 || !_containing.TryGetValue(worker, out var registration))
            {
                return null;
            }

            var instance = ServiceWorkerInstance.Start(this, worker, registration, start);
            _running.Add(worker, instance);
            return instance;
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
        var environment = job.Client;
        var view = RegistrationView.Of(Registry, registration);
        Settle(job, () => PromiseCtor.Resolve(environment.Realm, job.Promise, IdlInterfaces.Wrap(environment.Realm, environment.Registration(registration, view))));
    }

    // Service Workers "Reject Job Promise".
    private static void Reject(ServiceWorkerJob job, ServiceWorkerJobError error)
    {
        var realm = job.Client.Realm;
        Settle(job, () => PromiseCtor.Reject(realm, job.Promise, ServiceWorkerBinding.Error(realm, error)));
    }

    private static void Settle(ServiceWorkerJob job, Action settle) =>
        job.Client.Post(() =>
        {
            if (job.Promise.State == PromiseState.Pending)
            {
                settle();
            }
        });
}
