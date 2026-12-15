// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting.Caches;

namespace Starling.Js.Hosting;

/// <summary>The storage shelf of one storage key: its key and the endpoints that count toward its usage.</summary>
public sealed record StorageShelf(StorageKey Key, CacheNameMap Caches);

/// <summary>The Storage Standard view of one window's storage shelf. Starling
/// keeps every bucket in memory for the life of the host, so no bucket is ever
/// persistent and no permission can make one so.</summary>
public sealed class StorageManager
{
    /// <summary>Creates the storage manager of a new window.</summary>
    /// <param name="shelf">The window's storage shelf, or null when it has none.</param>
    public StorageManager(StorageShelf? shelf)
    {
        Shelf = shelf;
    }

    /// <summary>The storage shelf; null when the document has no storage key.</summary>
    public StorageShelf? Shelf { get; }

    /// <summary>The storage key; null when the document has none.</summary>
    public StorageKey? Origin => Shelf?.Key;

    /// <summary>Storage "persisted()": whether the default bucket's mode is persistent.</summary>
    public bool Persisted => false;

    /// <summary>Storage "persist()": the "persistent-storage" permission is
    /// never granted, so the bucket stays best-effort.</summary>
    public bool Persist() => false;
}
