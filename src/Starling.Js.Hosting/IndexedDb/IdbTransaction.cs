// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;

namespace Starling.Js.Hosting.IndexedDb;

public enum IDBTransactionMode
{
    Readonly,
    Readwrite,
    Versionchange,
}

public enum IDBTransactionDurability
{
    Default,
    Strict,
    Relaxed,
}

internal enum IdbTransactionState
{
    Active,
    Inactive,
    Committing,
    Finished,
}

/// <summary>A transaction (IndexedDB §2.7). Its parent in an event path is its connection.</summary>
public sealed class IdbTransaction : EventTarget
{
    private readonly List<IdbObjectStore>? _scope;
    private readonly Queue<PendingRequest> _requests = new();
    private readonly Dictionary<IdbObjectStore, IdbObjectStore.StoreSnapshot> _snapshots = [];
    private readonly Dictionary<IdbObjectStore, IdbObjectStoreHandle> _handles = [];
    private readonly UpgradeState? _upgrade;
    private bool _processQueued;
    private bool _commitQueued;

    private IdbTransaction(IdbConnection connection, IDBTransactionMode mode, IDBTransactionDurability durability, List<IdbObjectStore>? scope, UpgradeState? upgrade)
    {
        Db = connection;
        Mode = mode;
        Durability = durability;
        _scope = scope;
        _upgrade = upgrade;
    }

    /// <summary>A "readonly" or "readwrite" transaction, active until the
    /// current microtask checkpoint ends.</summary>
    internal static IdbTransaction Create(IdbConnection connection, IDBTransactionMode mode, IDBTransactionDurability durability, List<IdbObjectStore> scope)
    {
        var transaction = new IdbTransaction(connection, mode, durability, scope, upgrade: null);
        transaction.Register();
        connection.Loop.AtEndOfMicrotaskCheckpoint(transaction.Cleanup);
        return transaction;
    }

    /// <summary>IndexedDB §5.7: an inactive, started upgrade transaction whose
    /// scope is the connection's object store set.</summary>
    internal static IdbTransaction CreateUpgrade(IdbConnection connection, IdbOpenRequest request, bool databaseCreated)
    {
        var database = connection.Database;
        var upgrade = new UpgradeState(request, databaseCreated, database.Version,
            database.Stores.Select(s => new StoreSchema(s, s.Name, s.Indexes.Select(i => (i, i.Name)).ToList())).ToList());
        var transaction = new IdbTransaction(connection, IDBTransactionMode.Versionchange, IDBTransactionDurability.Default, scope: null, upgrade)
        {
            State = IdbTransactionState.Inactive,
        };
        connection.UpgradeTransaction = transaction;
        transaction.Register();
        return transaction;
    }

    private void Register()
    {
        lock (Db.Gate)
        {
            Db.Transactions.Add(this);
            Db.Database.LiveTransactions.Add(this);
            Db.Database.StartTransactions();
        }
    }

    public IDBTransactionMode Mode { get; }

    public IDBTransactionDurability Durability { get; }

    public IdbConnection Db { get; }

    /// <summary>The abort reason. Null while the transaction is live, when it
    /// committed, and when script called <see cref="Abort()"/>.</summary>
    public IdbError? Error { get; private set; }

    internal IdbTransactionState State { get; set; } = IdbTransactionState.Active;

    // Set under the gate by whichever global's thread ended the blocking transaction.
    private volatile bool _started;

    internal bool Started => _started;

    internal bool IsUpgrade => _upgrade is not null;

    internal bool Finished => State == IdbTransactionState.Finished;

    private List<IdbObjectStore> Scope => _scope ?? Db.StoreSet;

    /// <summary>Runs when the transaction has finished and its complete or abort
    /// event has been dispatched.</summary>
    internal Action<bool>? OnFinished { get; set; }

    public DomStringList ObjectStoreNames => IdbObjectStore.Names(Scope);

    protected internal override EventTarget? GetTheParent() => Db;

    internal bool Overlaps(IdbTransaction other)
    {
        var scope = Scope;
        var otherScope = other.Scope;
        for (int i = 0; i < scope.Count; i++)
        {
            if (otherScope.Contains(scope[i]))
            {
                return true;
            }
        }

        return false;
    }

    internal void RequireActive()
    {
        if (State != IdbTransactionState.Active)
        {
            throw DomException.Create("TransactionInactiveError", "The transaction is not active.");
        }
    }

    internal void RequireWritable()
    {
        if (Mode == IDBTransactionMode.Readonly)
        {
            throw DomException.Create("ReadOnlyError", "The transaction is read-only.");
        }
    }

    /// <summary>IDBTransaction.objectStore(): one handle per store in this transaction.</summary>
    public IdbObjectStoreHandle ObjectStore(string name)
    {
        if (State == IdbTransactionState.Finished)
        {
            throw DomException.Create("InvalidStateError", "The transaction has finished.");
        }

        var store = IdbObjectStore.FindByName(Scope, name)
            ?? throw DomException.Create("NotFoundError", $"No object store named '{name}' is in the scope of this transaction.");
        return HandleFor(store);
    }

    internal IdbObjectStoreHandle? ExistingHandle(IdbObjectStore store) => _handles.GetValueOrDefault(store);

    internal IdbObjectStoreHandle HandleFor(IdbObjectStore store)
    {
        if (!_handles.TryGetValue(store, out var handle))
        {
            handle = new IdbObjectStoreHandle(store, this);
            _handles.Add(store, handle);
        }

        return handle;
    }

    /// <summary>IDBTransaction.commit().</summary>
    public void Commit()
    {
        if (State != IdbTransactionState.Active)
        {
            throw DomException.Create("InvalidStateError", "The transaction is not active.");
        }

        BeginCommit();
    }

    /// <summary>IDBTransaction.abort().</summary>
    public void Abort()
    {
        if (State is IdbTransactionState.Committing or IdbTransactionState.Finished)
        {
            throw DomException.Create("InvalidStateError", "The transaction is committing or has finished.");
        }

        Abort(null);
    }

    /// <summary>IndexedDB §5.11 "clone a value": the transaction is inactive while
    /// the clone runs, so getters cannot place requests.</summary>
    internal SerializedValue Clone(Func<SerializedValue> clone)
    {
        State = IdbTransactionState.Inactive;
        try
        {
            return clone();
        }
        finally
        {
            State = IdbTransactionState.Active;
        }
    }

    /// <summary>Records that <paramref name="store"/> is about to change, so an abort can restore it.</summary>
    internal void WillModify(IdbObjectStore store)
    {
        if (!_snapshots.ContainsKey(store))
        {
            _snapshots.Add(store, store.Snapshot());
        }
    }

    internal void StoreCreated(IdbObjectStore store) => _upgrade!.CreatedStores.Add(store);

    internal void IndexCreated(IdbIndex index) => _upgrade!.CreatedIndexes.Add(index);

    /// <summary>IndexedDB §5.6 "asynchronously execute a request". A null request
    /// is an internal operation, such as filling a new index.</summary>
    internal void Enqueue(IdbRequest? request, Func<IdbResult> operation)
    {
        _requests.Enqueue(new PendingRequest(request, operation));
        QueueProcessing();
    }

    internal IdbRequest Execute(object source, Func<IdbResult> operation)
    {
        var request = new IdbRequest(source, this);
        Enqueue(request, operation);
        return request;
    }

    /// <summary>IndexedDB §2.7.2: the transaction may start. Called under the
    /// gate, possibly on another global's thread, so a task on this
    /// transaction's own event loop takes up its waiting requests.</summary>
    internal void Start()
    {
        _started = true;
        Db.Loop.QueueTask(() =>
        {
            QueueProcessing();
            QueueCommitIfReady();
        });
    }

    private void QueueProcessing()
    {
        if (!Started || _processQueued || _requests.Count == 0)
        {
            return;
        }

        _processQueued = true;
        Db.Loop.QueueTask(ProcessNext);
    }

    private void ProcessNext()
    {
        _processQueued = false;
        if (Finished || !_requests.TryPeek(out var pending))
        {
            return;
        }

        IdbResult? result = null;
        IdbError? error = null;
        try
        {
            result = pending.Operation();
        }
        catch (DomException ex)
        {
            error = new IdbError(ex.Name, ex.Message);
        }

        if (error is not null && (State == IdbTransactionState.Committing || pending.Request is null))
        {
            Abort(error);
            return;
        }

        _requests.Dequeue();
        if (pending.Request is { } request)
        {
            if (error is null)
            {
                request.Succeed(result!);
                FireSuccess(request);
            }
            else
            {
                request.Fail(error);
                FireError(request);
            }
        }
        else
        {
            AutoCommitIfIdle();
        }

        QueueProcessing();
        QueueCommitIfReady();
    }

    // IndexedDB §5.9 "fire a success event".
    private void FireSuccess(IdbRequest request)
    {
        if (State == IdbTransactionState.Inactive)
        {
            State = IdbTransactionState.Active;
        }

        var threw = Db.Loop.Dispatch(request, new Event("success"));
        if (State != IdbTransactionState.Active)
        {
            return;
        }

        State = IdbTransactionState.Inactive;
        if (threw)
        {
            Abort(IdbError.Abort());
        }
        else if (_requests.Count == 0)
        {
            BeginCommit();
        }
    }

    // IndexedDB §5.10 "fire an error event".
    private void FireError(IdbRequest request)
    {
        if (State == IdbTransactionState.Inactive)
        {
            State = IdbTransactionState.Active;
        }

        var @event = new Event("error", new EventInit(Bubbles: true, Cancelable: true));
        var threw = Db.Loop.Dispatch(request, @event);
        if (State != IdbTransactionState.Active)
        {
            return;
        }

        State = IdbTransactionState.Inactive;
        if (threw)
        {
            Abort(IdbError.Abort());
        }
        else if (!@event.DefaultPrevented)
        {
            Abort(request.Error);
        }
        else if (_requests.Count == 0)
        {
            BeginCommit();
        }
    }

    /// <summary>IndexedDB §5.7: dispatches <c>upgradeneeded</c> with the transaction active.</summary>
    internal void FireUpgradeNeeded(IdbOpenRequest request, ulong oldVersion, ulong newVersion)
    {
        State = IdbTransactionState.Active;
        var threw = Db.Loop.Dispatch(request, new IdbVersionChangeEvent("upgradeneeded", default, oldVersion, newVersion));
        if (State != IdbTransactionState.Active)
        {
            return;
        }

        State = IdbTransactionState.Inactive;
        if (threw)
        {
            Abort(IdbError.Abort());
        }
        else
        {
            AutoCommitIfIdle();
        }
    }

    // IndexedDB §2.7.1 "cleanup Indexed Database transactions".
    private void Cleanup()
    {
        if (State != IdbTransactionState.Active)
        {
            return;
        }

        State = IdbTransactionState.Inactive;
        AutoCommitIfIdle();
    }

    // IndexedDB §2.7.1: an inactive transaction with no requests left commits.
    private void AutoCommitIfIdle()
    {
        if (State == IdbTransactionState.Inactive && _requests.Count == 0)
        {
            BeginCommit();
        }
    }

    // IndexedDB §5.4 "commit a transaction".
    private void BeginCommit()
    {
        State = IdbTransactionState.Committing;
        QueueCommitIfReady();
    }

    private void QueueCommitIfReady()
    {
        if (State != IdbTransactionState.Committing || !Started || _requests.Count > 0 || _commitQueued)
        {
            return;
        }

        _commitQueued = true;
        Db.Loop.QueueTask(() =>
        {
            if (State != IdbTransactionState.Committing)
            {
                return;
            }

            _snapshots.Clear();
            if (IsUpgrade)
            {
                Db.UpgradeTransaction = null;
            }

            Finish();
            try
            {
                Db.Loop.Dispatch(this, new Event("complete"));
            }
            finally
            {
                // Worker termination can interrupt a listener after the commit.
                // The next open must still advance on the connection queue.
                if (_upgrade is { } upgrade)
                {
                    upgrade.Request.Transaction = null;
                }

                OnFinished?.Invoke(false);
            }
        });
    }

    /// <summary>IndexedDB §5.5 "abort a transaction".</summary>
    internal void Abort(IdbError? error)
    {
        if (Finished)
        {
            return;
        }

        foreach (var snapshot in _snapshots.Values)
        {
            snapshot.Restore();
        }

        _snapshots.Clear();
        if (_upgrade is { } upgrade)
        {
            RevertUpgrade(upgrade);
        }

        Finish();
        Error = error;
        foreach (var pending in _requests)
        {
            if (pending.Request is { } request)
            {
                Db.Loop.QueueTask(() =>
                {
                    request.Fail(IdbError.Abort());
                    Db.Loop.Dispatch(request, new Event("error", new EventInit(Bubbles: true, Cancelable: true)));
                });
            }
        }

        _requests.Clear();
        Db.Loop.QueueTask(() =>
        {
            if (IsUpgrade)
            {
                Db.UpgradeTransaction = null;
            }

            Db.Loop.Dispatch(this, new Event("abort", new EventInit(Bubbles: true)));
            if (_upgrade is { } upgrade)
            {
                upgrade.Request.Transaction = null;
                upgrade.Request.Reset();
            }
        });

        // The connection queue moves on now rather than in the task above,
        // which never runs when the global has gone away. Its own tasks for
        // the request are queued after the abort event.
        OnFinished?.Invoke(true);
    }

    // IndexedDB §5.8 "abort an upgrade transaction", with the schema revert of §5.5.
    private void RevertUpgrade(UpgradeState upgrade)
    {
        var database = Db.Database;
        database.Version = upgrade.OldVersion;
        database.Stores = upgrade.Schema.Select(s => s.Store).ToList();
        foreach (var schema in upgrade.Schema)
        {
            schema.Store.Name = schema.Name;
            schema.Store.Deleted = false;
            schema.Store.Indexes = schema.Indexes.Select(i => i.Index).ToList();
            foreach (var (index, name) in schema.Indexes)
            {
                index.Name = name;
                index.Deleted = false;
            }
        }

        foreach (var store in upgrade.CreatedStores)
        {
            store.Deleted = true;
        }

        foreach (var index in upgrade.CreatedIndexes)
        {
            index.Deleted = true;
        }

        Db.Version = upgrade.DatabaseCreated ? 0 : database.Version;
        Db.StoreSet = upgrade.DatabaseCreated ? [] : [.. database.Stores];
        foreach (var (store, handle) in _handles)
        {
            handle.Revert(upgrade.CreatedStores.Contains(store), upgrade.CreatedIndexes);
        }
    }

    private void Finish()
    {
        State = IdbTransactionState.Finished;
        lock (Db.Gate)
        {
            Db.Database.LiveTransactions.Remove(this);
            Db.Transactions.Remove(this);
            Db.Database.StartTransactions();
            Db.CloseIfIdle();
        }
    }

    private readonly record struct PendingRequest(IdbRequest? Request, Func<IdbResult> Operation);

    private sealed record StoreSchema(IdbObjectStore Store, string Name, List<(IdbIndex Index, string Name)> Indexes);

    private sealed class UpgradeState(IdbOpenRequest request, bool databaseCreated, ulong oldVersion, List<StoreSchema> schema)
    {
        public IdbOpenRequest Request { get; } = request;

        public bool DatabaseCreated { get; } = databaseCreated;

        public ulong OldVersion { get; } = oldVersion;

        public List<StoreSchema> Schema { get; } = schema;

        public List<IdbObjectStore> CreatedStores { get; } = [];

        public List<IdbIndex> CreatedIndexes { get; } = [];
    }
}
