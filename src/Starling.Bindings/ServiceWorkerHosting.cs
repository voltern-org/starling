// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Hosting.Workers;
using Starling.Net;

namespace Starling.Bindings;

/// <summary>Host resources for service workers that start when no window of the host is open,
/// such as the first navigation of a new engine into a scope that a saved registration controls.</summary>
public static class ServiceWorkerHosting
{
    /// <summary>Lets the workers of <paramref name="registry"/> start for a navigation without a window.
    /// They fetch with one client that <paramref name="http"/> creates on first use, and they read
    /// the caches of the shed that <paramref name="caches"/> returns at start. A worker that no window
    /// claims stops 30 seconds, on <paramref name="time"/>, after its navigation's fetch ends.</summary>
    public static void UseHost(ServiceWorkerRegistry registry, Func<StarlingHttpClient> http, Func<CacheStorageShed> caches, IndexedDbStorage indexedDb, TimeProvider time)
        => UseHost(registry, http, caches, indexedDb, time, new BroadcastChannelHub());

    /// <summary>Starts workers with the same broadcast channels as the host's windows.</summary>
    public static void UseHost(ServiceWorkerRegistry registry, Func<StarlingHttpClient> http, Func<CacheStorageShed> caches,
        IndexedDbStorage indexedDb, TimeProvider time, BroadcastChannelHub broadcastChannels)
    {
        ArgumentNullException.ThrowIfNull(broadcastChannels);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(caches);
        ArgumentNullException.ThrowIfNull(indexedDb);
        ArgumentNullException.ThrowIfNull(time);
        var client = new Lazy<StarlingHttpClient>(http, LazyThreadSafetyMode.ExecutionAndPublication);
        ServiceWorkerJobs.For(registry).Host = new ServiceWorkerHost(registration =>
        {
            var shed = caches();
            var shelf = new StorageShelf(registration.StorageKey, shed.ForKey(registration.StorageKey));
            var page = new WindowNavigator(client.Value.UserAgent, client.Value.Languages, new UserActivation(static () => 0),
                new SessionClipboard(), new LockManager(new LockRegistry(), registration.StorageKey), new StorageManager(shelf), new CredentialsContainer(null, canFetch: false));
            return new ServiceWorkerStart(client.Value, new WorkerNavigator(page, shelf), shed, indexedDb, broadcastChannels);
        }, time);
    }

    /// <summary>Stops the workers of <paramref name="registry"/> when no window of the host is open,
    /// such as a worker that a failed navigation started. A host calls it when it closes.</summary>
    public static void StopUnclaimed(ServiceWorkerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ServiceWorkerJobs.For(registry).StopUnclaimed(navigation: null);
    }
}

/// <summary>How the workers of one registry start for a navigation while no window is open.</summary>
internal sealed record ServiceWorkerHost(Func<ServiceWorkerRegistrationRecord, ServiceWorkerStart> Start, TimeProvider Time);
