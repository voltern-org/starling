// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.IndexedDb;

/// <summary>Holds the databases of each storage key. A host that persists
/// databases supplies its own implementation.</summary>
public interface IIndexedDbStore
{
    IndexedDatabase? Find(string storageKey, string name);

    void Add(string storageKey, IndexedDatabase database);

    void Remove(string storageKey, string name);

    /// <summary>The databases of a storage key, in creation order.</summary>
    IReadOnlyList<IndexedDatabase> List(string storageKey);
}

/// <summary>Keeps databases in memory for the life of the host.</summary>
public sealed class InMemoryIndexedDbStore : IIndexedDbStore
{
    private readonly Dictionary<string, List<IndexedDatabase>> _byStorageKey = new(StringComparer.Ordinal);

    public IndexedDatabase? Find(string storageKey, string name) =>
        _byStorageKey.TryGetValue(storageKey, out var databases) ? databases.Find(d => d.Name == name) : null;

    public void Add(string storageKey, IndexedDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (!_byStorageKey.TryGetValue(storageKey, out var databases))
        {
            databases = [];
            _byStorageKey.Add(storageKey, databases);
        }

        databases.Add(database);
    }

    public void Remove(string storageKey, string name)
    {
        if (_byStorageKey.TryGetValue(storageKey, out var databases))
        {
            databases.RemoveAll(d => d.Name == name);
        }
    }

    public IReadOnlyList<IndexedDatabase> List(string storageKey) =>
        _byStorageKey.TryGetValue(storageKey, out var databases) ? databases.ToArray() : [];
}

/// <summary>The Indexed Database state of one host: its databases and the
/// connection queues that open and delete them. Globals of the same storage
/// key that share this object see the same databases, and they may run on
/// different threads.</summary>
/// <remarks><see cref="Gate"/> guards the state that globals share: the store,
/// the connection queues, and each database's connections and transaction
/// schedule. It is never held while script runs. Work for another global is a
/// task queued on that global's event loop. The transaction schedule keeps
/// overlapping writers apart, so record reads and writes need no lock.</remarks>
public sealed class IndexedDbStorage(IIndexedDbStore store)
{
    private readonly Dictionary<(string StorageKey, string Name), ConnectionQueue> _queues = [];

    internal Lock Gate { get; } = new();

    internal IIndexedDbStore Store { get; } = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>[Storage] "obtain a storage key" as a string; null when the
    /// document has no storage key.</summary>
    public static string? StorageKeyFor(StorageKey? key) => key?.Serialize();

    internal void Enqueue(string storageKey, string name, ConnectionQueue.Entry entry)
    {
        lock (Gate)
        {
            if (!_queues.TryGetValue((storageKey, name), out var queue))
            {
                queue = new ConnectionQueue(this, storageKey, name);
                _queues.Add((storageKey, name), queue);
            }

            queue.Add(entry);
        }
    }

    // Under the gate: a connection closes inside it.
    internal void ConnectionClosed(string storageKey, string name)
    {
        if (_queues.TryGetValue((storageKey, name), out var queue))
        {
            queue.Resume();
        }
    }
}

/// <summary>A connection queue (IndexedDB §2.8.2): the open and delete requests
/// of one storage key and name, processed one at a time. Every member runs
/// under the storage's gate.</summary>
internal sealed class ConnectionQueue(IndexedDbStorage storage, string storageKey, string name)
{
    private readonly Queue<Entry> _entries = new();
    private Waiting _waiting = Waiting.None;
    private List<IdbConnection> _blockers = [];
    private HashSet<IdbConnection> _awaitingVersionChange = [];
    private IndexedDatabase? _changing;
    private ulong? _newVersion;

    private enum Waiting
    {
        None,
        VersionChangeEvents,
        ConnectionsClosed,
        Upgrade,
    }

    internal abstract class Entry(IdbOpenRequest request, IdbFactory owner)
    {
        public IdbOpenRequest Request { get; } = request;

        public IdbFactory Owner { get; } = owner;
    }

    internal sealed class OpenEntry(IdbOpenRequest request, IdbFactory owner, ulong? version, Action<IdbConnection> created) : Entry(request, owner)
    {
        public ulong? Version { get; } = version;

        public Action<IdbConnection> Created { get; } = created;

        public IdbConnection? Connection { get; set; }

        public bool DatabaseCreated { get; set; }
    }

    internal sealed class DeleteEntry(IdbOpenRequest request, IdbFactory owner) : Entry(request, owner);

    public void Add(Entry entry)
    {
        _entries.Enqueue(entry);
        if (_entries.Count == 1)
        {
            Begin();
        }
    }

    /// <summary>Called when a connection to the database closes.</summary>
    public void Resume()
    {
        if (_waiting == Waiting.VersionChangeEvents)
        {
            // A closed connection gets no versionchange event, and the task
            // for one whose global has gone away never runs.
            _awaitingVersionChange.RemoveWhere(c => c.Closed);
            if (_awaitingVersionChange.Count == 0)
            {
                VersionChangesFired();
            }
        }
        else if (_waiting == Waiting.ConnectionsClosed && _blockers.TrueForAll(c => c.Closed))
        {
            Proceed();
        }
    }

    private void Begin()
    {
        if (!_entries.TryPeek(out var entry))
        {
            return;
        }

        if (entry.Owner.Discarded)
        {
            Next();
            return;
        }

        var database = storage.Store.Find(storageKey, name);
        if (entry is DeleteEntry)
        {
            if (database is null)
            {
                Complete(entry, IdbResult.Undefined.Instance, oldVersion: 0);
                return;
            }

            NotifyOthers(database, entry, newVersion: null);
            return;
        }

        var open = (OpenEntry)entry;
        if (database is null)
        {
            database = new IndexedDatabase(name);
            storage.Store.Add(storageKey, database);
            open.DatabaseCreated = true;
        }

        var version = open.Version ?? (open.DatabaseCreated ? 1 : database.Version);
        if (database.Version > version)
        {
            Fail(entry, new IdbError("VersionError", $"The requested version ({version}) is less than the existing version ({database.Version})."));
            return;
        }

        var connection = new IdbConnection(database, open.Request.Loop, storage.Gate, version, c => storage.ConnectionClosed(storageKey, c.Name));
        open.Connection = connection;
        database.Connections.Add(connection);
        open.Created(connection);
        if (database.Version == version)
        {
            Complete(entry, new IdbResult.Connection(connection), oldVersion: 0);
            return;
        }

        NotifyOthers(database, entry, version);
    }

    // IndexedDB §5.1 and §5.3: fire versionchange at the other open connections,
    // then blocked at the request if any of them stays open.
    private void NotifyOthers(IndexedDatabase database, Entry entry, ulong? newVersion)
    {
        var self = (entry as OpenEntry)?.Connection;
        _blockers = database.Connections.Where(c => c != self).ToList();
        _changing = database;
        _newVersion = newVersion;
        var oldVersion = database.Version;
        _awaitingVersionChange = _blockers.Where(c => !c.ClosePending).ToHashSet();
        _waiting = Waiting.VersionChangeEvents;
        foreach (var connection in _awaitingVersionChange.ToArray())
        {
            connection.Loop.QueueTask(() =>
            {
                bool closePending;
                lock (storage.Gate)
                {
                    closePending = connection.ClosePending;
                }

                if (!closePending)
                {
                    connection.Loop.Dispatch(connection, new IdbVersionChangeEvent("versionchange", default, oldVersion, newVersion));
                }

                lock (storage.Gate)
                {
                    if (_waiting == Waiting.VersionChangeEvents && _awaitingVersionChange.Remove(connection) && _awaitingVersionChange.Count == 0)
                    {
                        VersionChangesFired();
                    }
                }
            });
        }

        if (_awaitingVersionChange.Count == 0)
        {
            VersionChangesFired();
        }
    }

    private void VersionChangesFired()
    {
        _waiting = Waiting.ConnectionsClosed;
        if (_blockers.TrueForAll(c => c.Closed))
        {
            Proceed();
            return;
        }

        var request = _entries.Peek().Request;
        var oldVersion = _changing!.Version;
        var newVersion = _newVersion;
        request.Loop.QueueTask(() =>
            request.Loop.Dispatch(request, new IdbVersionChangeEvent("blocked", default, oldVersion, newVersion)));
    }

    private void Proceed()
    {
        _waiting = Waiting.None;
        var entry = _entries.Peek();
        var database = storage.Store.Find(storageKey, name)!;
        if (entry is OpenEntry { Owner.Discarded: true })
        {
            Next();
            return;
        }

        if (entry is DeleteEntry)
        {
            var oldVersion = database.Version;
            storage.Store.Remove(storageKey, name);
            Complete(entry, IdbResult.Undefined.Instance, oldVersion);
            return;
        }

        Upgrade((OpenEntry)entry, database);
    }

    // IndexedDB §5.7 "upgrade a database".
    private void Upgrade(OpenEntry entry, IndexedDatabase database)
    {
        _waiting = Waiting.Upgrade;
        var connection = entry.Connection!;
        var request = entry.Request;
        var transaction = IdbTransaction.CreateUpgrade(connection, request, entry.DatabaseCreated);
        var oldVersion = database.Version;
        database.Version = connection.Version;
        transaction.OnFinished = aborted =>
        {
            using var gate = storage.Gate.EnterScope();
            _waiting = Waiting.None;
            if (aborted)
            {
                connection.Close();
                if (entry.DatabaseCreated)
                {
                    storage.Store.Remove(storageKey, name);
                }

                Fail(entry, IdbError.Abort());
            }
            else if (connection.ClosePending)
            {
                Fail(entry, IdbError.Abort());
            }
            else
            {
                Complete(entry, new IdbResult.Connection(connection), oldVersion: 0);
            }
        };
        request.Loop.QueueTask(() =>
        {
            request.Succeed(new IdbResult.Connection(connection));
            request.Transaction = transaction;
            transaction.FireUpgradeNeeded(request, oldVersion, connection.Version);
        });
    }

    private void Complete(Entry entry, IdbResult result, ulong oldVersion)
    {
        var request = entry.Request;
        request.Loop.QueueTask(() =>
        {
            request.Succeed(result);
            if (entry is OpenEntry)
            {
                request.Loop.Dispatch(request, new Dom.Events.Event("success"));
            }
            else
            {
                request.Loop.Dispatch(request, new IdbVersionChangeEvent("success", default, oldVersion, null));
            }
        });
        Next();
    }

    private void Fail(Entry entry, IdbError error)
    {
        var request = entry.Request;
        request.Loop.QueueTask(() =>
        {
            request.Fail(error);
            request.Loop.Dispatch(request, new Dom.Events.Event("error", new Dom.Events.EventInit(Bubbles: true, Cancelable: true)));
        });
        Next();
    }

    private void Next()
    {
        _entries.Dequeue();
        _blockers = [];
        _awaitingVersionChange = [];
        _changing = null;
        Begin();
    }
}
