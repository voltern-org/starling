// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;

namespace Starling.Js.Hosting.IndexedDb;

public enum IDBRequestReadyState
{
    Pending,
    Done,
}

/// <summary>An error that a request or transaction reports. Script sees one
/// <c>DOMException</c> per instance, so a transaction aborted by a failed
/// request reports the same object as the request.</summary>
public sealed class IdbError(string name, string message)
{
    public string Name { get; } = name;

    public string Message { get; } = message;

    internal static IdbError Abort() => new("AbortError", "The transaction was aborted.");
}

/// <summary>The result of a request (IndexedDB §2.8), before conversion to a script value.</summary>
public abstract class IdbResult
{
    private IdbResult() { }

    public sealed class Undefined : IdbResult
    {
        private Undefined() { }

        public static Undefined Instance { get; } = new();
    }

    /// <summary>A cursor that has moved past the end of its range.</summary>
    public sealed class Null : IdbResult
    {
        private Null() { }

        public static Null Instance { get; } = new();
    }

    public sealed class Key(IdbKey key) : IdbResult
    {
        public IdbKey Value { get; } = key;
    }

    public sealed class Stored(SerializedValue value) : IdbResult
    {
        public SerializedValue Value { get; } = value;
    }

    public sealed class Count(long count) : IdbResult
    {
        public long Value { get; } = count;
    }

    public sealed class Keys(IReadOnlyList<IdbKey> keys) : IdbResult
    {
        public IReadOnlyList<IdbKey> Items { get; } = keys;
    }

    public sealed class Values(IReadOnlyList<SerializedValue> values) : IdbResult
    {
        public IReadOnlyList<SerializedValue> Items { get; } = values;
    }

    public sealed class Records(IReadOnlyList<IdbRecord> records) : IdbResult
    {
        public IReadOnlyList<IdbRecord> Items { get; } = records;
    }

    public sealed class Connection(IdbConnection connection) : IdbResult
    {
        public IdbConnection Value { get; } = connection;
    }

    public sealed class Cursor(IdbCursor cursor) : IdbResult
    {
        public IdbCursor Value { get; } = cursor;
    }
}

/// <summary>A record snapshot (IndexedDB §2.12).</summary>
public sealed class IdbRecord(IdbKey key, IdbKey primaryKey, SerializedValue value)
{
    public IdbKey Key { get; } = key;

    public IdbKey PrimaryKey { get; } = primaryKey;

    public SerializedValue Value { get; } = value;
}

/// <summary>A request (IndexedDB §2.8). Its parent in an event path is its transaction.</summary>
public class IdbRequest : EventTarget
{
    private IdbResult _result = IdbResult.Undefined.Instance;
    private IdbError? _error;

    internal IdbRequest(object? source, IdbTransaction? transaction)
    {
        Source = source;
        Transaction = transaction;
    }

    /// <summary>The <see cref="IdbObjectStoreHandle"/>, <see cref="IdbIndexHandle"/> or
    /// <see cref="IdbCursor"/> the request was made against; null for an open request.</summary>
    public object? Source { get; }

    public IdbTransaction? Transaction { get; internal set; }

    internal bool Done { get; private set; }

    /// <summary>Changes each time the request receives a new result, so script
    /// wrappers can keep one script value per result.</summary>
    public int ResultVersion { get; private set; }

    public IDBRequestReadyState ReadyState => Done ? IDBRequestReadyState.Done : IDBRequestReadyState.Pending;

    /// <summary>Throws an <c>InvalidStateError</c> while the request is pending.
    /// Undefined when the request failed.</summary>
    public IdbResult Result => Done
        ? _result
        : throw DomException.Create("InvalidStateError", "The request has not finished.");

    /// <summary>Throws an <c>InvalidStateError</c> while the request is pending.
    /// Null when the request succeeded.</summary>
    public IdbError? Error => Done
        ? _error
        : throw DomException.Create("InvalidStateError", "The request has not finished.");

    internal void Succeed(IdbResult result)
    {
        _result = result;
        _error = null;
        Done = true;
        ResultVersion++;
    }

    internal void Fail(IdbError error)
    {
        _result = IdbResult.Undefined.Instance;
        _error = error;
        Done = true;
        ResultVersion++;
    }

    internal void Reset()
    {
        _result = IdbResult.Undefined.Instance;
        _error = null;
        Done = false;
        ResultVersion++;
    }

    protected internal override EventTarget? GetTheParent() => Transaction;
}

/// <summary>An open request (IndexedDB §2.8.1). Its events do not propagate.</summary>
public sealed class IdbOpenRequest : IdbRequest
{
    internal IdbOpenRequest(IIndexedDbEventLoop loop)
        : base(null, null) => Loop = loop;

    internal IIndexedDbEventLoop Loop { get; }

    protected internal override EventTarget? GetTheParent() => null;
}

/// <summary>IDBVersionChangeEvent (IndexedDB §4.2).</summary>
public sealed class IdbVersionChangeEvent(string type, EventInit init, ulong oldVersion, ulong? newVersion) : Event(type, init)
{
    public ulong OldVersion { get; } = oldVersion;

    /// <summary>Null when the database is being deleted.</summary>
    public ulong? NewVersion { get; } = newVersion;
}

/// <summary>A Web IDL <c>TypeError</c> raised by the engine, such as a version of zero.</summary>
public sealed class IndexedDbTypeError : Exception
{
    public IndexedDbTypeError()
    {
    }

    public IndexedDbTypeError(string message)
        : base(message)
    {
    }

    public IndexedDbTypeError(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
