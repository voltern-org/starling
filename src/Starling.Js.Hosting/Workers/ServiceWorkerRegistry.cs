// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Starling.Net.Csp;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Workers;

/// <summary>Service Workers §3.1 <c>ServiceWorkerState</c>.</summary>
public enum ServiceWorkerState
{
    Unknown = 0,
    Parsed,
    Installing,
    Installed,
    Activating,
    Activated,
    Redundant,
}

/// <summary>Service Workers §3.2 <c>ServiceWorkerUpdateViaCache</c>.</summary>
public enum ServiceWorkerUpdateViaCache
{
    Unknown = 0,
    Imports,
    All,
    None,
}

/// <summary>Service Workers §2.1: one service worker. Its script resource is
/// fixed when the update job creates it. <see cref="State"/> and
/// <see cref="SkipWaiting"/> are read and written under
/// <see cref="ServiceWorkerRegistry.Lock"/>.</summary>
public sealed class ServiceWorkerRecord(StarlingUrl scriptUrl, bool isModule, string source, ImmutableArray<ContentSecurityPolicy> policies)
{
    public StarlingUrl ScriptUrl { get; } = scriptUrl;

    public bool IsModule { get; } = isModule;

    /// <summary>The script resource, decoded.</summary>
    public string Source { get; } = source;

    /// <summary>The policies of the script response's CSP headers.</summary>
    public ImmutableArray<ContentSecurityPolicy> Policies { get; } = policies;

    /// <summary>The script resource map for <c>importScripts()</c>: serialized URL to source.
    /// A script stored here runs again when the worker restarts.</summary>
    public ConcurrentDictionary<string, string> ImportedScripts { get; } = new(StringComparer.Ordinal);

    public ServiceWorkerState State { get; set; } = ServiceWorkerState.Parsed;

    public bool SkipWaiting { get; set; }
}

/// <summary>Service Workers §2.2: one service worker registration. The worker
/// slots and <see cref="UpdateViaCache"/> are read and written under
/// <see cref="ServiceWorkerRegistry.Lock"/>.</summary>
public sealed class ServiceWorkerRegistrationRecord(StorageKey storageKey, StarlingUrl scopeUrl, ServiceWorkerUpdateViaCache updateViaCache)
{
    public StorageKey StorageKey { get; } = storageKey;

    public StarlingUrl ScopeUrl { get; } = scopeUrl;

    public ServiceWorkerUpdateViaCache UpdateViaCache { get; set; } = updateViaCache;

    public ServiceWorkerRecord? Installing { get; set; }

    public ServiceWorkerRecord? Waiting { get; set; }

    public ServiceWorkerRecord? Active { get; set; }

    /// <summary>Service Workers "Get Newest Worker".</summary>
    public ServiceWorkerRecord? NewestWorker => Installing ?? Waiting ?? Active;
}

/// <summary>Service Workers §2.2 "registration map" of one user agent: every
/// registration of the documents one host shows, by storage key and scope URL.
/// It may be used from several threads.</summary>
public sealed class ServiceWorkerRegistry
{
    private readonly List<ServiceWorkerRegistrationRecord> _registrations = [];

    /// <summary>Guards the map and the mutable state of its records.</summary>
    public Lock Lock { get; } = new();

    /// <summary>Service Workers "Get Registration": the registration of
    /// <paramref name="scopeUrl"/>, or null.</summary>
    public ServiceWorkerRegistrationRecord? Get(StorageKey storageKey, StarlingUrl scopeUrl)
    {
        var scope = scopeUrl.ToString();
        lock (Lock)
        {
            return _registrations.Find(r => r.StorageKey.Equals(storageKey) && r.ScopeUrl.ToString() == scope);
        }
    }

    /// <summary>Service Workers "Set Registration": adds a registration that
    /// has no worker yet. Replaces an existing registration of the same scope.</summary>
    public ServiceWorkerRegistrationRecord Set(StorageKey storageKey, StarlingUrl scopeUrl, ServiceWorkerUpdateViaCache updateViaCache)
    {
        var registration = new ServiceWorkerRegistrationRecord(storageKey, scopeUrl, updateViaCache);
        var scope = scopeUrl.ToString();
        lock (Lock)
        {
            _registrations.RemoveAll(r => r.StorageKey.Equals(storageKey) && r.ScopeUrl.ToString() == scope);
            _registrations.Add(registration);
        }

        return registration;
    }

    /// <summary>Removes <paramref name="registration"/> from the map. False when
    /// another registration has replaced it or it was removed already.</summary>
    public bool Remove(ServiceWorkerRegistrationRecord registration)
    {
        lock (Lock)
        {
            return _registrations.Remove(registration);
        }
    }

    /// <summary>True while <paramref name="registration"/> is in the map.</summary>
    public bool Contains(ServiceWorkerRegistrationRecord registration)
    {
        lock (Lock)
        {
            return _registrations.Contains(registration);
        }
    }

    /// <summary>Service Workers "Match Service Worker Registration": the
    /// registration whose scope is the longest prefix of <paramref name="clientUrl"/>.</summary>
    public ServiceWorkerRegistrationRecord? Match(StorageKey storageKey, StarlingUrl clientUrl)
    {
        var client = (clientUrl with { Fragment = null }).ToString();
        ServiceWorkerRegistrationRecord? match = null;
        lock (Lock)
        {
            foreach (var registration in _registrations)
            {
                var scope = registration.ScopeUrl.ToString();
                if (registration.StorageKey.Equals(storageKey)
                    && client.StartsWith(scope, StringComparison.Ordinal)
                    && (match is null || scope.Length > match.ScopeUrl.ToString().Length))
                {
                    match = registration;
                }
            }
        }

        return match;
    }

    /// <summary>The registrations of <paramref name="storageKey"/>, oldest first.</summary>
    public IReadOnlyList<ServiceWorkerRegistrationRecord> All(StorageKey storageKey)
    {
        lock (Lock)
        {
            return _registrations.FindAll(r => r.StorageKey.Equals(storageKey));
        }
    }
}
