// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.Caches;

/// <summary>Where an engine keeps its Cache API storage. Other stores stay in memory either way.</summary>
public abstract record CacheStoragePersistence
{
    private CacheStoragePersistence()
    {
    }

    /// <summary>The caches live in memory and end with the engine.</summary>
    public sealed record InMemory : CacheStoragePersistence;

    /// <summary>Each change is also written under <paramref name="Path"/>, one file for each
    /// storage key. A later engine with the same path starts with those caches. One engine
    /// at a time may use a directory.</summary>
    public sealed record Directory(string Path) : CacheStoragePersistence;
}
