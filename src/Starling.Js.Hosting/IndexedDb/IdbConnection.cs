// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;

namespace Starling.Js.Hosting.IndexedDb;

/// <summary>A connection to a database (IndexedDB §2.1.1).</summary>
public sealed class IdbConnection : EventTarget
{
    internal IdbConnection(IndexedDatabase database, IIndexedDbEventLoop loop, Lock gate, ulong version, Action<IdbConnection> closed)
    {
        Database = database;
        Loop = loop;
        Gate = gate;
        Version = version;
        StoreSet = [.. database.Stores];
        _closed = closed;
    }

    private readonly Action<IdbConnection> _closed;

    internal IndexedDatabase Database { get; }

    internal IIndexedDbEventLoop Loop { get; }

    /// <summary>The storage's gate, which guards what this connection shares with other globals.</summary>
    internal Lock Gate { get; }

    public string Name => Database.Name;

    public ulong Version { get; internal set; }

    internal List<IdbObjectStore> StoreSet { get; set; }

    internal List<IdbTransaction> Transactions { get; } = [];

    internal bool ClosePending { get; private set; }

    /// <summary>The upgrade transaction of this connection until its abort or complete event.</summary>
    internal IdbTransaction? UpgradeTransaction { get; set; }

    /// <summary>True once the close is pending and every transaction of the connection has finished.</summary>
    internal bool Closed { get; private set; }

    public DomStringList ObjectStoreNames => IdbObjectStore.Names(StoreSet);

    /// <summary>IDBDatabase.transaction(). A mode other than "readonly" or
    /// "readwrite" is an <see cref="IndexedDbTypeError"/>.</summary>
    public IdbTransaction Transaction(IReadOnlyList<string> storeNames, IDBTransactionMode mode, IDBTransactionDurability durability)
    {
        if (UpgradeTransaction is not null)
        {
            throw DomException.Create("InvalidStateError", "An upgrade transaction is running on this connection.");
        }

        if (ClosePending)
        {
            throw DomException.Create("InvalidStateError", "The connection is closing.");
        }

        var scope = TransactionScope(storeNames);
        if (scope.Count == 0)
        {
            throw DomException.Create("InvalidAccessError", "The scope of a transaction cannot be empty.");
        }

        if (mode == IDBTransactionMode.Versionchange)
        {
            throw new IndexedDbTypeError("A transaction's mode must be \"readonly\" or \"readwrite\".");
        }

        return IdbTransaction.Create(this, mode, durability, scope);
    }

    private List<IdbObjectStore> TransactionScope(IReadOnlyList<string> names)
    {
        int count = names.Count;
        if (count > 8)
        {
            // The scope is a set. Resolve all requested names in one pass
            // over the stores. ObjectStoreNames separately sorts the result.
            var previous = names[0];
            var missing = new HashSet<string>(StringComparer.Ordinal) { previous };
            for (var i = 1; i < count; i++)
            {
                var name = names[i];
                if (!string.Equals(name, previous, StringComparison.Ordinal))
                {
                    missing.Add(name);
                    previous = name;
                }
            }

            var matches = new List<IdbObjectStore>(Math.Min(missing.Count, StoreSet.Count));
            foreach (var store in StoreSet)
            {
                if (missing.Remove(store.Name))
                {
                    matches.Add(store);
                    if (missing.Count == 0)
                    {
                        return matches;
                    }
                }
            }

            // Preserve the first missing name in request order.
            for (var i = 0; i < count; i++)
            {
                var name = names[i];
                if (missing.Contains(name))
                {
                    throw MissingStore(name);
                }
            }
            return matches;
        }

        var scope = new List<IdbObjectStore>(Math.Min(count, StoreSet.Count));
        for (var i = 0; i < count; i++)
        {
            var name = names[i];
            var store = IdbObjectStore.FindByName(StoreSet, name) ?? throw MissingStore(name);
            if (!scope.Contains(store))
            {
                scope.Add(store);
            }
        }

        return scope;

        static DomException MissingStore(string name) =>
            DomException.Create("NotFoundError", $"No object store named '{name}' exists.");
    }

    /// <summary>IDBDatabase.close(): the connection closes once its transactions finish.</summary>
    public void Close()
    {
        lock (Gate)
        {
            ClosePending = true;
            CloseIfIdle();
        }
    }

    // Under the gate.
    internal void CloseIfIdle()
    {
        if (!ClosePending || Closed || Transactions.Count > 0)
        {
            return;
        }

        Closed = true;
        Database.Connections.Remove(this);
        _closed(this);
    }

    /// <summary>Closes the connection when its global goes away. Its transactions
    /// abort; no event reaches script.</summary>
    internal void Discard()
    {
        lock (Gate)
        {
            ClosePending = true;
            foreach (var transaction in Transactions.ToArray())
            {
                transaction.Abort(IdbError.Abort());
            }

            CloseIfIdle();
        }
    }

    /// <summary>IDBDatabase.createObjectStore(). <paramref name="keyPath"/>
    /// validates the key path after the transaction checks.</summary>
    public IdbObjectStoreHandle CreateObjectStore(string name, Func<IdbKeyPath?> keyPath, bool autoIncrement)
    {
        var transaction = RequireUpgrade();
        var path = keyPath();
        if (Database.FindStore(name) is not null)
        {
            throw DomException.Create("ConstraintError", $"An object store named '{name}' already exists.");
        }

        if (autoIncrement && path is IdbKeyPath.Sequence or IdbKeyPath.Single { Path: "" })
        {
            throw DomException.Create("InvalidAccessError", "A key generator cannot be used with an empty or sequence key path.");
        }

        var store = new IdbObjectStore(name, path, autoIncrement);
        Database.Stores.Add(store);
        StoreSet.Add(store);
        transaction.StoreCreated(store);
        return transaction.HandleFor(store);
    }

    /// <summary>IDBDatabase.deleteObjectStore().</summary>
    public void DeleteObjectStore(string name)
    {
        var transaction = RequireUpgrade();
        var store = Database.FindStore(name)
            ?? throw DomException.Create("NotFoundError", $"No object store named '{name}' exists.");
        StoreSet.Remove(store);
        Database.Stores.Remove(store);
        transaction.ExistingHandle(store)?.ClearIndexSet();
        store.Deleted = true;
    }

    private IdbTransaction RequireUpgrade()
    {
        var transaction = UpgradeTransaction
            ?? throw DomException.Create("InvalidStateError", "The connection has no upgrade transaction.");
        transaction.RequireActive();
        return transaction;
    }
}
