// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.Workers;
using Starling.Js.Runtime;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;

using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>A request on its way to a service worker: a copy of the request with
/// immutable headers, its body, the id of the client that made it, and the id
/// reserved for the client a navigation or worker script creates. Each id is empty
/// when there is none.</summary>
internal sealed record ServiceWorkerFetchRequest(FetchRequest Request, ReadOnlyMemory<byte>? Body, string ClientId, string ResultingClientId, string ReplacesClientId)
{
    private Task<Result<NetworkResponse, FetchFailure>>? _preload;

    public Func<string, Task<Result<NetworkResponse, FetchFailure>>>? NavigationPreload { get; init; }

    public void StartPreload(ServiceWorkerRegistry registry, ServiceWorkerRegistrationRecord registration)
    {
        if (NavigationPreload is not { } start)
        {
            return;
        }

        string value;
        lock (registry.Lock)
        {
            if (registration.Active is null || !registration.NavigationPreloadEnabled)
            {
                return;
            }

            value = registration.NavigationPreloadHeaderValue;
        }

        _preload = start(value);
    }

    // The worker owns the stream once it dispatches the event. If startup fails,
    // the navigation releases it instead.
    public Task<Result<NetworkResponse, FetchFailure>>? TakePreload() => Interlocked.Exchange(ref _preload, null);
}

/// <summary>The client side of fetch interception: the handlers that send a
/// window's requests and a host's navigations to service workers.</summary>
public static class ServiceWorkerFetch
{
    private static readonly Task<ServiceWorkerFetchOutcome> NotHandled = Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());
    private static readonly ConditionalWeakTable<JsRealm, DedicatedWorkerServiceWorkers> Workers = [];

    /// <summary>The handler for subresource requests of <paramref name="document"/>'s
    /// window. It sends a request to the window's controller, if the window has one
    /// when the request starts.</summary>
    public static ServiceWorkerFetchHandler ForDocument(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return (request, body) => Intercept(ServiceWorkerBinding.ContainerFor(document), request, body);
    }

    /// <summary>The handler for requests of the window <paramref name="realm"/>, such
    /// as <c>XMLHttpRequest</c>. A realm without a container never has a controller.</summary>
    internal static ServiceWorkerFetchHandler ForRealm(JsRealm realm) =>
        (request, body) => Intercept(realm, request, body);

    /// <summary>Sends the requests of the dedicated worker <paramref name="realm"/> to
    /// the service worker that <paramref name="client"/> names.</summary>
    internal static void AddWorker(JsRealm realm, DedicatedWorkerServiceWorkers client) => Workers.AddOrUpdate(realm, client);

    /// <summary>The handler for the top-level navigations of a host whose service
    /// worker registrations are <paramref name="registry"/>. A navigation goes to the
    /// active worker of the registration whose scope matches its URL.
    /// <paramref name="resultingClientId"/> is the id the navigation reserved for the
    /// window it creates. <paramref name="replacesClientId"/> names the outgoing window, or is empty for a new tab.</summary>
    public static ServiceWorkerFetchHandler ForNavigation(ServiceWorkerRegistry registry, string resultingClientId, string replacesClientId)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(resultingClientId);
        ArgumentNullException.ThrowIfNull(replacesClientId);
        return (request, body) =>
        {
            var url = request.ParsedUrl;
            if ((!url.IsHttp && !url.IsHttps) || StorageKey.For(Origin.Of(url), url) is not { } key || registry.Match(key, url) is not { } registration)
            {
                return NotHandled;
            }

            // Keep the navigation's preload callback until the router selects the fetch handler.
            var copy = new ServiceWorkerFetchRequest(CacheItem.CopyOf(request), body?.ToArray(), "", resultingClientId, replacesClientId)
            {
                NavigationPreload = request.StartNavigationPreload,
            };
            return Task.Run(async () =>
            {
                try
                {
                    return await ServiceWorkerJobs.For(registry).HandleNavigationAsync(registration, copy).ConfigureAwait(false);
                }
                finally
                {
                    if (copy.TakePreload() is { } unused)
                    {
                        _ = ReleaseUnusedAsync(unused);
                    }
                }
            });
        };
    }

    private static async Task ReleaseUnusedAsync(Task<Result<NetworkResponse, FetchFailure>> preload)
    {
        try
        {
            if (await preload.ConfigureAwait(false) is { IsOk: true } result)
            {
                await result.Value.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The navigation stopped.
        }
    }

    /// <summary>Starts Service Workers "Handle Fetch" for a request of the window
    /// <paramref name="realm"/>. Falls back at once when no service worker
    /// controls the window.</summary>
    private static Task<ServiceWorkerFetchOutcome> Intercept(JsRealm realm, FetchRequest request, ReadOnlyMemory<byte>? body) =>
        Workers.TryGetValue(realm, out var worker)
            ? worker.Subresource(request, body)
            : Intercept(ServiceWorkerBinding.ContainerFor(realm), request, body);

    private static Task<ServiceWorkerFetchOutcome> Intercept(ServiceWorkerContainerHandle? container, FetchRequest request, ReadOnlyMemory<byte>? body)
    {
        if (container is not { Closed: false, ControllerRecord: { } controller }
            || (!request.ParsedUrl.IsHttp && !request.ParsedUrl.IsHttps))
        {
            return NotHandled;
        }

        var environment = container.Environment;
        var copy = new ServiceWorkerFetchRequest(CacheItem.CopyOf(request), body?.ToArray(), environment.Id, "", "");
        var start = environment.Start();
        return Task.Run(() => environment.Jobs.HandleFetchAsync(controller, start, copy));
    }
}

/// <summary>The service worker side of one dedicated worker client. Its script
/// request goes to the registration whose scope matches the script URL, whose
/// active worker then controls the worker. A <c>blob:</c> worker keeps its
/// owner's controller.</summary>
/// <param name="owner">The environment of the window that creates the worker. A stopped
/// service worker starts with the window's resources.</param>
/// <param name="inherited">The owner's controller, for a <c>blob:</c> worker; null otherwise.</param>
/// <param name="url">The worker's script URL, which <c>Client.url</c> reports.</param>
/// <param name="storageKey">The worker's storage key; null for a <c>data:</c> worker, which no service worker lists.</param>
internal sealed class DedicatedWorkerServiceWorkers(ServiceWorkerEnvironment owner, ServiceWorkerRecord? inherited, StarlingUrl url,
    StorageKey? storageKey)
{
    private ServiceWorkerRecord? _controller = inherited;

    /// <summary>The worker's client id, which its fetch events carry.</summary>
    public string ClientId { get; } = Guid.NewGuid().ToString();

    public StarlingUrl Url { get; } = url;

    public StorageKey? StorageKey { get; } = storageKey;

    public ServiceWorkerJobs Jobs => owner.Jobs;

    /// <summary>The service worker that controls the worker, or null.</summary>
    public ServiceWorkerRecord? Controller => Volatile.Read(ref _controller);

    /// <summary>The worker's <c>navigator.serviceWorker</c>. Set on the worker's
    /// thread before the worker becomes a client.</summary>
    public ServiceWorkerContainerHandle? Container { get; set; }

    /// <summary>What starts a service worker that the worker needs: its owner's.</summary>
    public ServiceWorkerStart? Start() => owner.Start();

    /// <summary>Service Workers "Claim" or activation: <paramref name="worker"/>
    /// controls the worker, which fires <c>controllerchange</c>.</summary>
    public void SetController(ServiceWorkerRecord worker)
    {
        Volatile.Write(ref _controller, worker);
        if (Container is { } container)
        {
            container.Environment.Post(() => container.ChangeController(worker));
        }
    }

    /// <summary>Service Workers "Handle Fetch" for the worker's script: a non-subresource
    /// request, matched by its URL.</summary>
    public Task<ServiceWorkerFetchOutcome> MainScript(FetchRequest request, ReadOnlyMemory<byte>? body)
    {
        var url = request.ParsedUrl;
        if ((!url.IsHttp && !url.IsHttps) || StorageKey.For(Origin.Of(url), url) is not { } key
            || owner.Jobs.Registry.Match(key, url) is not { } registration)
        {
            return Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());
        }

        ServiceWorkerRecord? active;
        lock (owner.Jobs.Registry.Lock)
        {
            active = registration.Active;
        }

        if (active is null)
        {
            return Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());
        }

        Volatile.Write(ref _controller, active);
        return Send(active, request, body, "", ClientId);
    }

    /// <summary>Service Workers "Handle Fetch" for the worker's own requests, such as
    /// <c>fetch()</c> and <c>importScripts()</c>: they go to its controller.</summary>
    public Task<ServiceWorkerFetchOutcome> Subresource(FetchRequest request, ReadOnlyMemory<byte>? body) =>
        Volatile.Read(ref _controller) is { } controller && (request.ParsedUrl.IsHttp || request.ParsedUrl.IsHttps)
            ? Send(controller, request, body, ClientId, "")
            : Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());

    private Task<ServiceWorkerFetchOutcome> Send(ServiceWorkerRecord worker, FetchRequest request, ReadOnlyMemory<byte>? body, string clientId,
        string resultingClientId)
    {
        var copy = new ServiceWorkerFetchRequest(CacheItem.CopyOf(request), body?.ToArray(), clientId, resultingClientId, "");
        var start = Start();
        return Task.Run(() => owner.Jobs.HandleFetchAsync(worker, start, copy));
    }
}
