// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Js.Hosting.IndexedDb;

/// <summary>A database (IndexedDB §2.1): a name, a version and object stores.
/// It also tracks the connections and transactions that use it.</summary>
public sealed class IndexedDatabase(string name)
{
    public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));

    /// <summary>Zero until the first upgrade transaction commits.</summary>
    public ulong Version { get; internal set; }

    internal List<IdbObjectStore> Stores { get; set; } = [];

    internal List<IdbConnection> Connections { get; } = [];

    // Unfinished transactions, oldest first.
    internal List<IdbTransaction> LiveTransactions { get; } = [];

    internal IdbObjectStore? FindStore(string storeName) => IdbObjectStore.FindByName(Stores, storeName);

    /// <summary>IndexedDB §2.7.2: starts each waiting transaction whose scope no
    /// older unfinished transaction blocks. Called under the storage's gate.</summary>
    internal void StartTransactions()
    {
        for (var i = 0; i < LiveTransactions.Count; i++)
        {
            var candidate = LiveTransactions[i];
            if (candidate.Started)
            {
                continue;
            }

            var blocked = false;
            for (var j = 0; j < i && !blocked; j++)
            {
                var older = LiveTransactions[j];
                blocked = (candidate.Mode != IDBTransactionMode.Readonly || older.Mode != IDBTransactionMode.Readonly)
                    && older.Overlaps(candidate);
            }

            if (!blocked)
            {
                candidate.Start();
            }
        }
    }
}

internal interface IKeyedRecord
{
    IdbKey Key { get; }

    IdbKey PrimaryKey { get; }
}

internal readonly record struct StoreRecord(IdbKey Key, SerializedValue Value) : IKeyedRecord
{
    public IdbKey PrimaryKey => Key;
}

internal readonly record struct IndexRecord(IdbKey Key, IdbKey PrimaryKey) : IKeyedRecord;

/// <summary>An object store (IndexedDB §2.2). Records stay sorted by key.</summary>
public sealed class IdbObjectStore
{
    private const double MaxGeneratedKey = 9007199254740992;

    internal IdbObjectStore(string name, IdbKeyPath? keyPath, bool autoIncrement)
    {
        Name = name;
        KeyPath = keyPath;
        GeneratorCurrent = autoIncrement ? 1 : null;
    }

    public string Name { get; internal set; }

    /// <summary>Null for a store with out-of-line keys.</summary>
    public IdbKeyPath? KeyPath { get; }

    public bool AutoIncrement => GeneratorCurrent is not null;

    // IndexedDB §2.11 key generator current number, or null without a generator.
    internal double? GeneratorCurrent { get; private set; }

    internal bool Deleted { get; set; }

    internal List<StoreRecord> Records { get; private set; } = [];

    internal List<IdbIndex> Indexes { get; set; } = [];

    internal static IdbObjectStore? FindByName(List<IdbObjectStore> stores, string name)
    {
        for (int i = 0; i < stores.Count; i++)
        {
            if (stores[i].Name == name)
            {
                return stores[i];
            }
        }

        return null;
    }

    internal static DomStringList Names(List<IdbObjectStore> stores)
    {
        var names = new string[stores.Count];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = stores[i].Name;
        }

        names.AsSpan().Sort(StringComparer.Ordinal);
        return new DomStringList(names);
    }

    internal IdbIndex? FindIndex(string indexName) => IdbIndex.FindByName(Indexes, indexName);

    internal int Find(IdbKey key) => Search.Find(Records, key);

    internal SerializedValue? ValueOf(IdbKey key)
    {
        var at = Find(key);
        return at >= 0 ? Records[at].Value : null;
    }

    /// <summary>Indices of the records in <paramref name="range"/>: [start, end).</summary>
    internal (int Start, int End) Span(IdbKeyRange range) =>
        Search.Span(Records, range);

    /// <summary>IndexedDB §6.1 "store a record into an object store". Throws a
    /// <c>ConstraintError</c> and changes nothing when a constraint fails.</summary>
    internal IdbKey Put(SerializedValue value, IdbKey? key, bool noOverwrite)
    {
        var generator = GeneratorCurrent;
        if (generator is { } current)
        {
            if (key is null)
            {
                if (current > MaxGeneratedKey)
                {
                    throw DomException.Create("ConstraintError", "The key generator is exhausted.");
                }

                key = new IdbKey.Number(current);
                generator = current + 1;
                if (KeyPath is IdbKeyPath.Single single)
                {
                    IdbKeyPath.Inject(value, key, single.Path);
                }
            }
            else if (key is IdbKey.Number number)
            {
                var floor = Math.Floor(Math.Min(number.Value, MaxGeneratedKey));
                if (floor >= current)
                {
                    generator = floor + 1;
                }
            }
        }

        if (key is null)
        {
            throw new InvalidOperationException("A store without a key generator needs a key.");
        }

        var existing = Find(key);
        if (noOverwrite && existing >= 0)
        {
            throw DomException.Create("ConstraintError", "A record with this key already exists.");
        }

        List<IdbKey>[] indexKeys = Indexes.Count == 0 ? [] : new List<IdbKey>[Indexes.Count];
        for (var i = 0; i < Indexes.Count; i++)
        {
            indexKeys[i] = Indexes[i].KeysFor(value);
            if (Indexes[i].Unique && Indexes[i].Conflicts(indexKeys[i], key))
            {
                throw DomException.Create("ConstraintError", $"The index '{Indexes[i].Name}' requires unique keys.");
            }
        }

        if (existing >= 0)
        {
            RemoveFromIndexes(key);
            Records[existing] = new StoreRecord(key, value);
        }
        else
        {
            Records.Insert(~existing, new StoreRecord(key, value));
        }

        for (var i = 0; i < Indexes.Count; i++)
        {
            foreach (var indexKey in indexKeys[i])
            {
                Indexes[i].Insert(new IndexRecord(indexKey, key));
            }
        }

        GeneratorCurrent = generator;
        return key;
    }

    /// <summary>IndexedDB §6.4 "delete records from an object store".</summary>
    internal void Delete(IdbKeyRange range)
    {
        var (start, end) = Span(range);
        if (start >= end)
        {
            return;
        }

        Records.RemoveRange(start, end - start);
        foreach (var index in Indexes)
        {
            index.Records.RemoveAll(r => range.Includes(r.PrimaryKey));
        }
    }

    /// <summary>IndexedDB §6.6 "clear an object store". The key generator keeps its number.</summary>
    internal void Clear()
    {
        Records.Clear();
        foreach (var index in Indexes)
        {
            index.Records.Clear();
        }
    }

    private void RemoveFromIndexes(IdbKey primaryKey)
    {
        foreach (var index in Indexes)
        {
            index.Records.RemoveAll(r => r.PrimaryKey.Equals(primaryKey));
        }
    }

    internal StoreSnapshot Snapshot()
    {
        var indexes = new List<(IdbIndex, List<IndexRecord>)>(Indexes.Count);
        foreach (var index in Indexes)
        {
            indexes.Add((index, [.. index.Records]));
        }

        return new StoreSnapshot(this, [.. Records], GeneratorCurrent, indexes);
    }

    internal sealed class StoreSnapshot(IdbObjectStore store, List<StoreRecord> records, double? generator, List<(IdbIndex Index, List<IndexRecord> Records)> indexes)
    {
        public void Restore()
        {
            store.Records = records;
            store.GeneratorCurrent = generator;
            foreach (var (index, indexRecords) in indexes)
            {
                index.Records = indexRecords;
            }
        }
    }
}

/// <summary>An index (IndexedDB §2.6). Records sort by key, then by primary key.</summary>
public sealed class IdbIndex
{
    internal IdbIndex(IdbObjectStore store, string name, IdbKeyPath keyPath, bool unique, bool multiEntry)
    {
        Store = store;
        Name = name;
        KeyPath = keyPath;
        Unique = unique;
        MultiEntry = multiEntry;
    }

    internal IdbObjectStore Store { get; }

    public string Name { get; internal set; }

    public IdbKeyPath KeyPath { get; }

    public bool Unique { get; }

    public bool MultiEntry { get; }

    internal bool Deleted { get; set; }

    internal List<IndexRecord> Records { get; set; } = [];

    internal (int Start, int End) Span(IdbKeyRange range) =>
        Search.Span(Records, range);

    /// <summary>The index keys of a stored value; empty when the key path does not
    /// yield a valid key.</summary>
    internal List<IdbKey> KeysFor(SerializedValue value)
    {
        if (KeyPath.Extract(value, MultiEntry) is not IdbExtraction.Found found)
        {
            return [];
        }

        return MultiEntry && found.Key is IdbKey.Array array ? [.. array.Subkeys] : [found.Key];
    }

    internal static IdbIndex? FindByName(List<IdbIndex> indexes, string name)
    {
        foreach (var index in indexes)
        {
            if (index.Name == name)
            {
                return index;
            }
        }

        return null;
    }

    internal bool Conflicts(List<IdbKey> keys, IdbKey primaryKey)
    {
        foreach (var key in keys)
        {
            var start = Search.Bound(Records, key, afterEqual: false);
            for (var i = start; i < Records.Count && Records[i].Key.Equals(key); i++)
            {
                if (!Records[i].PrimaryKey.Equals(primaryKey))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal void Insert(IndexRecord record)
    {
        var at = Search.Find(Records, record.Key, record.PrimaryKey);
        if (at < 0)
        {
            Records.Insert(~at, record);
        }
    }

    /// <summary>Fills a new index from the records of its store. Throws a
    /// <c>ConstraintError</c> when a unique index meets a duplicate key.</summary>
    internal void Populate()
    {
        foreach (var record in Store.Records)
        {
            var keys = KeysFor(record.Value);
            if (Unique && Conflicts(keys, record.Key))
            {
                throw DomException.Create("ConstraintError", $"The index '{Name}' requires unique keys.");
            }

            foreach (var key in keys)
            {
                Insert(new IndexRecord(key, record.Key));
            }
        }
    }
}

internal static class Search
{
    private enum Match
    {
        Exact,
        FirstEqual,
        AfterEqual,
    }

    // Store keys are unique. Index keys can repeat, ordered by primary key.
    public static int Find<T>(List<T> records, IdbKey key, IdbKey? primaryKey = null) where T : struct, IKeyedRecord =>
        Locate(records, key, primaryKey, Match.Exact);

    public static int Bound<T>(List<T> records, IdbKey key, bool afterEqual, IdbKey? primaryKey = null) where T : struct, IKeyedRecord =>
        Locate(records, key, primaryKey, afterEqual ? Match.AfterEqual : Match.FirstEqual);

    private static int Locate<T>(List<T> records, IdbKey key, IdbKey? primaryKey, Match match) where T : struct, IKeyedRecord
    {
        int low = 0, high = records.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            var record = records[mid];
            int order = record.Key.CompareTo(key);
            if (order == 0 && primaryKey is not null)
            {
                order = record.PrimaryKey.CompareTo(primaryKey);
            }

            if (order == 0 && match == Match.Exact)
            {
                return mid;
            }

            if (order < 0 || (order == 0 && match == Match.AfterEqual))
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return match == Match.Exact ? ~low : low;
    }

    public static (int Start, int End) Span<T>(List<T> records, IdbKeyRange range) where T : struct, IKeyedRecord
    {
        var start = range.LowerBound is { } lower ? Bound(records, lower, range.LowerOpen) : 0;
        var end = range.UpperBound is { } upper ? Bound(records, upper, !range.UpperOpen) : records.Count;
        return (start, Math.Max(start, end));
    }
}
