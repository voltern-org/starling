// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// HTML "agent cluster key" of a realm's agent, for the objects that must not leave their agent cluster.
/// </summary>
/// <remarks>
/// [HTML] "obtain a similar-origin window agent": the key is the window's site, or its origin when the
/// window is origin-keyed. "obtain a dedicated/shared worker agent": a dedicated worker joins its owner's
/// agent cluster. Each Starling tab is its own browsing context group, and all windows of one page share
/// its origin-keyed mode, so this key alone separates the clusters of windows that can exchange messages.
/// </remarks>
internal static class AgentClusters
{
    private static readonly ConditionalWeakTable<JsRealm, string> Workers = [];

    // A shared worker and its dedicated descendants form a new cluster, independent of every window.
    public static void StartSharedWorkerCluster(JsRealm worker) => Workers.Add(worker, $"shared {Guid.NewGuid():N}");

    /// <summary>Puts the dedicated worker of <paramref name="worker"/> in its owner's cluster,
    /// <paramref name="ownerCluster"/> from <see cref="Of"/> on the owner's thread.</summary>
    public static void JoinOwner(JsRealm worker, string ownerCluster) => Workers.AddOrUpdate(worker, ownerCluster);

    /// <summary>The cluster key of <paramref name="realm"/>, on that realm's thread.</summary>
    public static string Of(JsRealm realm)
    {
        if (Workers.TryGetValue(realm, out var owner))
        {
            return owner;
        }

        var origin = WindowProxies.OriginOf(realm);
        return WindowBinding.IsOriginKeyed(realm) && !origin.IsOpaque ? "origin " + origin.Serialize() : Sites.Of(origin);
    }
}
