// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Js.Hosting.IndexedDb;

/// <summary>What a request for multiple items returns (IndexedDB §5.12).</summary>
public enum IdbRetrievalKind
{
    Value,
    Key,
    Record,
}

/// <summary>The query of a request for multiple items. A count of zero means no limit.</summary>
public readonly record struct IdbGetAllQuery(IdbKeyRange Range, IDBCursorDirection Direction, uint Count);

/// <summary>An object store handle (IndexedDB §2.2.1): an object store as seen
/// by one transaction.</summary>
public sealed class IdbObjectStoreHandle
{
    private readonly Dictionary<IdbIndex, IdbIndexHandle> _indexHandles = [];
    private List<IdbIndex> _indexSet;
    private string _name;

    internal IdbObjectStoreHandle(IdbObjectStore store, IdbTransaction transaction)
    {
        Store = store;
        Transaction = transaction;
        _name = store.Name;
        _indexSet = [.. store.Indexes];
    }

    internal IdbObjectStore Store { get; }

    public IdbTransaction Transaction { get; }

    /// <summary>Null for a store with out-of-line keys.</summary>
    public IdbKeyPath? KeyPath => Store.KeyPath;

    public bool AutoIncrement => Store.AutoIncrement;

    public DomStringList IndexNames
    {
        get
        {
            var names = new string[_indexSet.Count];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = _indexSet[i].Name;
            }

            names.AsSpan().Sort(StringComparer.Ordinal);
            return new DomStringList(names);
        }
    }

    /// <summary>The setter renames the store; it requires an active upgrade transaction.</summary>
    public string Name
    {
        get => _name;
        set
        {
            RequireStore();
            RequireUpgrade();
            Transaction.RequireActive();
            if (Store.Name == value)
            {
                return;
            }

            if (Transaction.Db.Database.FindStore(value) is not null)
            {
                throw DomException.Create("ConstraintError", $"An object store named '{value}' already exists.");
            }

            Store.Name = value;
            _name = value;
        }
    }

    private void RequireStore()
    {
        if (Store.Deleted)
        {
            throw DomException.Create("InvalidStateError", "The object store has been deleted.");
        }
    }

    private void RequireUpgrade()
    {
        if (!Transaction.IsUpgrade)
        {
            throw DomException.Create("InvalidStateError", "The transaction is not an upgrade transaction.");
        }
    }

    private void RequireReadable()
    {
        RequireStore();
        Transaction.RequireActive();
    }

    private void RequireWritable()
    {
        RequireReadable();
        Transaction.RequireWritable();
    }

    /// <summary>IndexedDB §4.5 "add or put". <paramref name="key"/> is null when
    /// script gave no key.</summary>
    public IdbRequest AddOrPut(Func<SerializedValue> value, Func<IdbKey>? key, bool noOverwrite)
    {
        RequireWritable();
        if (Store.KeyPath is not null && key is not null)
        {
            throw DomException.Create("DataError", "The object store uses in-line keys, so no key may be given.");
        }

        if (Store.KeyPath is null && !Store.AutoIncrement && key is null)
        {
            throw DomException.Create("DataError", "The object store uses out-of-line keys and has no key generator, so a key is required.");
        }

        var givenKey = key?.Invoke();
        var clone = Transaction.Clone(value);
        if (Store.KeyPath is { } keyPath)
        {
            switch (keyPath.Extract(clone))
            {
                case IdbExtraction.Invalid:
                    throw DomException.Create("DataError", "The key path yields a value that is not a valid key.");
                case IdbExtraction.Found found:
                    givenKey = found.Key;
                    break;
                default:
                    if (!Store.AutoIncrement)
                    {
                        throw DomException.Create("DataError", "The key path yields no value and the store has no key generator.");
                    }

                    if (!IdbKeyPath.CanInject(clone, ((IdbKeyPath.Single)keyPath).Path))
                    {
                        throw DomException.Create("DataError", "A generated key cannot be injected into the value.");
                    }

                    break;
            }
        }

        return Transaction.Execute(this, () =>
        {
            Transaction.WillModify(Store);
            return new IdbResult.Key(Store.Put(clone, givenKey, noOverwrite));
        });
    }

    public IdbRequest Delete(Func<IdbKeyRange> query)
    {
        RequireWritable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            Transaction.WillModify(Store);
            Store.Delete(range);
            return IdbResult.Undefined.Instance;
        });
    }

    public IdbRequest Clear()
    {
        RequireWritable();
        return Transaction.Execute(this, () =>
        {
            Transaction.WillModify(Store);
            Store.Clear();
            return IdbResult.Undefined.Instance;
        });
    }

    public IdbRequest Get(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Store.Span(range);
            return start < end ? new IdbResult.Stored(Store.Records[start].Value) : IdbResult.Undefined.Instance;
        });
    }

    public IdbRequest GetKey(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Store.Span(range);
            return start < end ? new IdbResult.Key(Store.Records[start].Key) : IdbResult.Undefined.Instance;
        });
    }

    /// <summary>IndexedDB §5.12 and §6.2 "retrieve multiple items from an object store".</summary>
    public IdbRequest GetAll(IdbRetrievalKind kind, Func<IdbGetAllQuery> query)
    {
        RequireReadable();
        var (range, direction, count) = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Store.Span(range);
            var taken = count == 0 ? end - start : (int)Math.Min(count, (uint)(end - start));
            var records = new List<StoreRecord>(taken);
            var reverse = direction is IDBCursorDirection.Prev or IDBCursorDirection.Prevunique;
            for (var i = 0; i < taken; i++)
            {
                records.Add(Store.Records[reverse ? end - 1 - i : start + i]);
            }

            return kind switch
            {
                IdbRetrievalKind.Key => new IdbResult.Keys(records.ConvertAll(r => r.Key)),
                IdbRetrievalKind.Value => new IdbResult.Values(records.ConvertAll(r => r.Value)),
                _ => new IdbResult.Records(records.ConvertAll(r => new IdbRecord(r.Key, r.Key, r.Value))),
            };
        });
    }

    public IdbRequest Count(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Store.Span(range);
            return new IdbResult.Count(end - start);
        });
    }

    public IdbRequest OpenCursor(Func<IdbKeyRange> query, IDBCursorDirection direction, bool keyOnly)
    {
        RequireReadable();
        var range = query();
        return IdbCursor.Open(this, Store, null, range, direction, keyOnly);
    }

    /// <summary>IDBObjectStore.index(): one handle per index in this store handle.</summary>
    public IdbIndexHandle Index(string name)
    {
        RequireStore();
        if (Transaction.Finished)
        {
            throw DomException.Create("InvalidStateError", "The transaction has finished.");
        }

        var index = IdbIndex.FindByName(_indexSet, name)
            ?? throw DomException.Create("NotFoundError", $"No index named '{name}' exists in this object store.");
        return HandleFor(index);
    }

    private IdbIndexHandle HandleFor(IdbIndex index)
    {
        if (!_indexHandles.TryGetValue(index, out var handle))
        {
            handle = new IdbIndexHandle(index, this);
            _indexHandles.Add(index, handle);
        }

        return handle;
    }

    /// <summary>IDBObjectStore.createIndex(). The index fills as a request of the
    /// upgrade transaction, which aborts with a <c>ConstraintError</c> when a
    /// unique index meets duplicate keys.</summary>
    public IdbIndexHandle CreateIndex(string name, Func<IdbKeyPath> keyPath, bool unique, bool multiEntry)
    {
        RequireUpgrade();
        RequireStore();
        Transaction.RequireActive();
        if (Store.FindIndex(name) is not null)
        {
            throw DomException.Create("ConstraintError", $"An index named '{name}' already exists.");
        }

        var path = keyPath();
        if (path is IdbKeyPath.Sequence && multiEntry)
        {
            throw DomException.Create("InvalidAccessError", "A multiEntry index cannot use a sequence key path.");
        }

        var index = new IdbIndex(Store, name, path, unique, multiEntry);
        Store.Indexes.Add(index);
        _indexSet.Add(index);
        Transaction.IndexCreated(index);
        Transaction.Enqueue(null, () =>
        {
            index.Populate();
            return IdbResult.Undefined.Instance;
        });
        return HandleFor(index);
    }

    public void DeleteIndex(string name)
    {
        RequireUpgrade();
        RequireStore();
        Transaction.RequireActive();
        var index = Store.FindIndex(name)
            ?? throw DomException.Create("NotFoundError", $"No index named '{name}' exists in this object store.");
        _indexSet.Remove(index);
        Store.Indexes.Remove(index);
        index.Deleted = true;
    }

    internal void ClearIndexSet() => _indexSet = [];

    // IndexedDB §5.8: an aborted upgrade restores the names and index sets of its handles.
    internal void Revert(bool storeCreated, List<IdbIndex> createdIndexes)
    {
        if (!storeCreated)
        {
            _name = Store.Name;
        }

        _indexSet = storeCreated ? [] : [.. Store.Indexes];
        foreach (var (index, handle) in _indexHandles)
        {
            if (!createdIndexes.Contains(index))
            {
                handle.RevertName();
            }
        }
    }
}

/// <summary>An index handle (IndexedDB §2.6.1).</summary>
public sealed class IdbIndexHandle
{
    private string _name;

    internal IdbIndexHandle(IdbIndex index, IdbObjectStoreHandle objectStore)
    {
        Index = index;
        ObjectStore = objectStore;
        _name = index.Name;
    }

    internal IdbIndex Index { get; }

    public IdbObjectStoreHandle ObjectStore { get; }

    internal IdbTransaction Transaction => ObjectStore.Transaction;

    public IdbKeyPath KeyPath => Index.KeyPath;

    public bool MultiEntry => Index.MultiEntry;

    public bool Unique => Index.Unique;

    /// <summary>The setter renames the index; it requires an active upgrade transaction.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (!Transaction.IsUpgrade)
            {
                throw DomException.Create("InvalidStateError", "The transaction is not an upgrade transaction.");
            }

            Transaction.RequireActive();
            RequireIndex();
            if (Index.Name == value)
            {
                return;
            }

            if (Index.Store.FindIndex(value) is not null)
            {
                throw DomException.Create("ConstraintError", $"An index named '{value}' already exists.");
            }

            Index.Name = value;
            _name = value;
        }
    }

    internal void RevertName() => _name = Index.Name;

    private void RequireIndex()
    {
        if (Index.Deleted || Index.Store.Deleted)
        {
            throw DomException.Create("InvalidStateError", "The index or its object store has been deleted.");
        }
    }

    private void RequireReadable()
    {
        RequireIndex();
        Transaction.RequireActive();
    }

    public IdbRequest Get(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Index.Span(range);
            return start < end && Index.Store.ValueOf(Index.Records[start].PrimaryKey) is { } value
                ? new IdbResult.Stored(value)
                : IdbResult.Undefined.Instance;
        });
    }

    public IdbRequest GetKey(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Index.Span(range);
            return start < end ? new IdbResult.Key(Index.Records[start].PrimaryKey) : IdbResult.Undefined.Instance;
        });
    }

    /// <summary>IndexedDB §5.12 and §6.3 "retrieve multiple items from an index".</summary>
    public IdbRequest GetAll(IdbRetrievalKind kind, Func<IdbGetAllQuery> query)
    {
        RequireReadable();
        var (range, direction, count) = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Index.Span(range);
            var matched = new List<IndexRecord>(end - start);
            for (var i = start; i < end; i++)
            {
                var unique = direction is IDBCursorDirection.Nextunique or IDBCursorDirection.Prevunique;
                if (!unique || i == start || !Index.Records[i].Key.Equals(Index.Records[i - 1].Key))
                {
                    matched.Add(Index.Records[i]);
                }
            }

            if (direction is IDBCursorDirection.Prev or IDBCursorDirection.Prevunique)
            {
                matched.Reverse();
            }

            if (count != 0 && matched.Count > count)
            {
                matched.RemoveRange((int)count, matched.Count - (int)count);
            }

            return kind switch
            {
                IdbRetrievalKind.Key => new IdbResult.Keys(matched.ConvertAll(r => r.PrimaryKey)),
                IdbRetrievalKind.Value => new IdbResult.Values(matched.ConvertAll(r => Index.Store.ValueOf(r.PrimaryKey)!)),
                _ => new IdbResult.Records(matched.ConvertAll(r => new IdbRecord(r.Key, r.PrimaryKey, Index.Store.ValueOf(r.PrimaryKey)!))),
            };
        });
    }

    public IdbRequest Count(Func<IdbKeyRange> query)
    {
        RequireReadable();
        var range = query();
        return Transaction.Execute(this, () =>
        {
            var (start, end) = Index.Span(range);
            return new IdbResult.Count(end - start);
        });
    }

    public IdbRequest OpenCursor(Func<IdbKeyRange> query, IDBCursorDirection direction, bool keyOnly)
    {
        RequireReadable();
        var range = query();
        return IdbCursor.Open(this, Index.Store, Index, range, direction, keyOnly);
    }
}
