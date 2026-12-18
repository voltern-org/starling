// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The WindowOrWorkerGlobalScope members of Indexed Database.</summary>
internal sealed record IndexedDbWindow(IdbFactory IndexedDB);

/// <summary>Installs Indexed Database (W3C Indexed Database API 3.0) on a window or worker realm.</summary>
public static class IndexedDbBinding
{
    /// <summary>Installs the interfaces and <c>window.indexedDB</c>. The realm must
    /// already have a session task queue. Returns the factory, whose connections
    /// the session discards when it ends.</summary>
    public static IdbFactory Install(JsRuntime runtime, WindowState state)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(state);
        return Install(runtime, state.IndexedDb, state.StorageKey, task => WindowEventLoop.TryPost(runtime.Realm, task));
    }

    internal static IdbFactory Install(JsRuntime runtime, IndexedDbStorage storage, StorageKey? key, Action<Action> post)
    {
        var realm = runtime.Realm;
        IndexedDbBindings.Install(realm);
        RegisterEventTarget<IdbRequest>(realm);
        RegisterEventTarget<IdbConnection>(realm);
        RegisterEventTarget<IdbTransaction>(realm);
        foreach (var name in new[] { "IDBRequest", "IDBOpenDBRequest", "IDBDatabase", "IDBTransaction" })
        {
            Generated.DeclarativeMembersGenerated.Install(realm, name);
        }

        var factory = new IdbFactory(storage, IndexedDbStorage.StorageKeyFor(key), new EventLoop(runtime, post));
        IndexedDbBindings.InstallWindow(realm, realm.GlobalObject, new IndexedDbWindow(factory));
        return factory;
    }

    private static void RegisterEventTarget<T>(JsRealm realm)
        where T : EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });

    private sealed class EventLoop(JsRuntime runtime, Action<Action> post) : IIndexedDbEventLoop
    {
        private readonly List<Action> _atCheckpointEnd = [];

        public void QueueTask(Action task) => post(task);

        public bool Dispatch(EventTarget target, Event @event)
        {
            // Listeners see event.target and event.currentTarget as wrappers,
            // so each object on the event path needs one before dispatch.
            for (var current = target; current is not null; current = current.GetTheParent())
            {
                IdlInterfaces.Wrap(runtime.Realm, current);
            }

            @event.IsTrusted = true;
            target.DispatchEvent(@event);
            runtime.DrainMicrotasks();
            return @event.ListenerThrew;
        }

        public void AtEndOfMicrotaskCheckpoint(Action callback)
        {
            _atCheckpointEnd.Add(callback);
            if (_atCheckpointEnd.Count == 1)
            {
                runtime.Realm.Microtasks.Enqueue(RunAtCheckpointEnd);
            }
        }

        // The microtask requeues itself until it is the last job, so it runs
        // after every microtask that was queued before the checkpoint ends.
        private void RunAtCheckpointEnd()
        {
            if (runtime.Realm.Microtasks.PendingCount > 0)
            {
                runtime.Realm.Microtasks.Enqueue(RunAtCheckpointEnd);
                return;
            }

            var callbacks = _atCheckpointEnd.ToArray();
            _atCheckpointEnd.Clear();
            foreach (var callback in callbacks)
            {
                callback();
            }
        }
    }
}

internal static partial class IndexedDbBindings
{
    private sealed class Slot
    {
        public int Version = -1;
        public JsValue Value;
    }

    // Web IDL attributes such as IDBRequest.result return the same object on
    // each read until the underlying state changes.
    private static readonly ConditionalWeakTable<object, Dictionary<string, Slot>> Slots = [];
    private static readonly ConditionalWeakTable<IdbError, StrongBox<JsValue>> Errors = [];

    private static JsValue Cached(object owner, string name, int version, Func<JsValue> create)
    {
        var slots = Slots.GetOrCreateValue(owner);
        if (!slots.TryGetValue(name, out var slot))
        {
            slot = new Slot();
            slots.Add(name, slot);
        }

        if (slot.Version != version)
        {
            slot.Value = create();
            slot.Version = version;
        }

        return slot.Value;
    }

    private static JsValue ErrorValue(JsRealm realm, IdbError? error)
    {
        if (error is null)
        {
            return JsValue.Null;
        }

        return Errors.GetValue(error, e => new StrongBox<JsValue>(DomExceptionBinding.Make(realm, e.Name, e.Message))).Value;
    }

    private static JsThrow TypeError(JsRealm realm, string message) => new(realm.NewTypeError(message));

    // ---- Keys (IndexedDB §7.5 and §7.6)

    /// <summary>"Convert a value to a key". Null means failure. <paramref name="invalidType"/>
    /// tells "invalid type" from "invalid value".</summary>
    private static IdbKey? ConvertToKey(JsRealm realm, JsValue input, HashSet<JsObject>? seen, int depth, out bool invalidType)
    {
        invalidType = false;
        if (input.IsNumber)
        {
            return double.IsNaN(input.AsNumber) ? null : new IdbKey.Number(input.AsNumber);
        }

        if (input.IsString)
        {
            return new IdbKey.Text(input.AsString);
        }

        if (!input.IsObject)
        {
            invalidType = true;
            return null;
        }

        switch (input.AsObject)
        {
            case JsDate date:
                return double.IsNaN(date.TimeValueMs) ? null : new IdbKey.Date(date.TimeValueMs);
            case JsArrayBuffer { IsShared: false } buffer:
                return buffer.IsDetached ? null : new IdbKey.Binary(buffer.GetSpan());
            case JsTypedArray { Buffer.IsShared: false } view:
                return view.Buffer.IsDetached || view.IsOutOfBounds ? null : new IdbKey.Binary(view.Buffer.GetSpan(view.ByteOffset, view.ByteLength));
            case JsDataView { Buffer.IsShared: false } view:
                return view.Buffer.IsDetached || view.IsOutOfBounds ? null : new IdbKey.Binary(view.Buffer.GetSpan(view.ByteOffset, view.ViewByteLength));
            case JsArray array:
                seen ??= new HashSet<JsObject>(ReferenceEqualityComparer.Instance);
                if (depth == IdbKey.MaxArrayDepth || !seen.Add(array))
                {
                    return null;
                }

                var length = AbstractOperations.ToLength(realm, AbstractOperations.Get(realm.ActiveVm, array, "length"));
                var keys = new List<IdbKey>();
                for (long index = 0; index < length; index++)
                {
                    var name = index.ToString(CultureInfo.InvariantCulture);
                    if (array.GetOwnPropertyDescriptor(name) is null)
                    {
                        return null;
                    }

                    var entry = AbstractOperations.Get(realm.ActiveVm, array, name);
                    if (ConvertToKey(realm, entry, seen, depth + 1, out _) is not { } key)
                    {
                        return null;
                    }

                    keys.Add(key);
                }

                return new IdbKey.Array(keys);
            default:
                invalidType = true;
                return null;
        }
    }

    private static IdbKey ToKey(JsRealm realm, JsValue value) =>
        ConvertToKey(realm, value, null, depth: 0, out _)
            ?? throw DomExceptionBinding.Throw(realm, "DataError", "The value is not a valid key.");

    private static JsValue KeyValue(JsRealm realm, IdbKey key) => key switch
    {
        IdbKey.Number number => JsValue.Number(number.Value),
        IdbKey.Date date => JsValue.Object(new JsDate(realm, date.Milliseconds)),
        IdbKey.Text text => JsValue.String(text.Value),
        IdbKey.Binary binary => JsValue.Object(ArrayBufferCtor.FromBytes(realm, binary.Bytes)),
        IdbKey.Array array => NodeBindings.MakeArray(realm, array.Subkeys.Select(k => KeyValue(realm, k)).ToList()),
        _ => throw new InvalidOperationException("Unknown key type."),
    };

    private static JsValue OptionalKeyValue(JsRealm realm, IdbKey? key) => key is null ? JsValue.Undefined : KeyValue(realm, key);

    /// <summary>IndexedDB §7.7 "convert a value to a key range".</summary>
    private static IdbKeyRange ToRange(JsRealm realm, JsValue value, bool nullDisallowed)
    {
        if (IdlInterfaces.Unwrap<IdbKeyRange>(value) is { } range)
        {
            return range;
        }

        if (value.IsNullish)
        {
            return nullDisallowed
                ? throw DomExceptionBinding.Throw(realm, "DataError", "A key or key range is required.")
                : IdbKeyRange.Unbounded;
        }

        return IdbKeyRange.Only(ToKey(realm, value));
    }

    private static bool IsPotentiallyValidKeyRange(JsRealm realm, JsValue value)
    {
        if (IdlInterfaces.Unwrap<IdbKeyRange>(value) is not null)
        {
            return true;
        }

        ConvertToKey(realm, value, null, depth: 0, out var invalidType);
        return !invalidType;
    }

    // ---- Web IDL conversions the generator has no form for

    private static IDBCursorDirection ToDirection(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return IDBCursorDirection.Next;
        }

        return IdlMarshal.ToDomString(realm, value) switch
        {
            "next" => IDBCursorDirection.Next,
            "nextunique" => IDBCursorDirection.Nextunique,
            "prev" => IDBCursorDirection.Prev,
            "prevunique" => IDBCursorDirection.Prevunique,
            var other => throw TypeError(realm, $"'{other}' is not a valid value for enumeration IDBCursorDirection."),
        };
    }

    /// <summary>Converts a <c>(DOMString or sequence&lt;DOMString&gt;)</c> value.
    /// Exactly one of the results is non-null.</summary>
    private static (string? Single, List<string>? Sequence) ToStringOrSequence(JsRealm realm, JsValue value)
    {
        if (value.IsObject)
        {
            var vm = realm.ActiveVm;
            var method = AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator);
            if (!method.IsUndefined)
            {
                var iterator = AbstractOperations.Call(vm, method, value, []);
                if (!iterator.IsObject)
                {
                    throw TypeError(realm, "The iterator method did not return an object.");
                }

                var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
                var items = new List<string>();
                while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
                {
                    items.Add(IdlMarshal.ToDomString(realm, AbstractOperations.IteratorValue(vm, step)));
                }

                return (null, items);
            }
        }

        return (IdlMarshal.ToDomString(realm, value), null);
    }

    private static Func<IdbKeyPath> KeyPathFrom((string? Single, List<string>? Sequence) path) =>
        () => path.Sequence is { } sequence ? IdbKeyPath.FromSequence(sequence) : IdbKeyPath.FromString(path.Single!);

    private static JsValue KeyPathValue(JsRealm realm, IdbKeyPath? keyPath) => keyPath switch
    {
        null => JsValue.Null,
        IdbKeyPath.Single single => JsValue.String(single.Path),
        IdbKeyPath.Sequence sequence => IdlMarshal.WrapStringArray(realm, sequence.Paths),
        _ => throw new InvalidOperationException("Unknown key path."),
    };

    // ---- Results

    private static JsValue ResultValue(JsRealm realm, IdbResult result) => result switch
    {
        IdbResult.Undefined => JsValue.Undefined,
        IdbResult.Null => JsValue.Null,
        IdbResult.Key key => KeyValue(realm, key.Value),
        IdbResult.Stored stored => StructuredClone.Deserialize(realm, stored.Value),
        IdbResult.Count count => JsValue.Number(count.Value),
        IdbResult.Keys keys => NodeBindings.MakeArray(realm, keys.Items.Select(k => KeyValue(realm, k)).ToList()),
        IdbResult.Values values => NodeBindings.MakeArray(realm, values.Items.Select(v => StructuredClone.Deserialize(realm, v)).ToList()),
        IdbResult.Records records => NodeBindings.MakeArray(realm, records.Items.Select(r => IdlInterfaces.Wrap(realm, r)).ToList()),
        IdbResult.Connection connection => IdlInterfaces.Wrap(realm, connection.Value),
        IdbResult.Cursor cursor => IdlInterfaces.Wrap(realm, cursor.Value),
        _ => throw new InvalidOperationException("Unknown request result."),
    };

    // ---- IDBVersionChangeEvent

    private static partial Func<IdbVersionChangeEvent> ConstructIDBVersionChangeEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "IDBVersionChangeEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "IDBVersionChangeEventInit");
        var init = EventTargetBinding.ReadInit(dictionary is null ? JsValue.Undefined : JsValue.Object(dictionary));
        var newVersionValue = IdlMarshal.DictionaryMember(realm, dictionary, "newVersion");
        ulong? newVersion = newVersionValue.IsNullish ? null : IdlMarshal.ToUnsignedLongLongEnforceRange(realm, newVersionValue);
        var oldVersionValue = IdlMarshal.DictionaryMember(realm, dictionary, "oldVersion");
        var oldVersion = oldVersionValue.IsUndefined ? 0 : IdlMarshal.ToUnsignedLongLongEnforceRange(realm, oldVersionValue);
        return () => new IdbVersionChangeEvent(type, init, oldVersion, newVersion);
    }

    private static partial JsValue IDBVersionChangeEventOldVersion(JsRealm realm, IdbVersionChangeEvent self, JsObject wrapper) =>
        JsValue.Number(self.OldVersion);

    private static partial JsValue IDBVersionChangeEventNewVersion(JsRealm realm, IdbVersionChangeEvent self, JsObject wrapper) =>
        self.NewVersion is { } version ? JsValue.Number(version) : JsValue.Null;

    // ---- IDBKeyRange

    private static partial JsValue IDBKeyRangeLower(JsRealm realm, IdbKeyRange self, JsObject wrapper) =>
        OptionalKeyValue(realm, self.LowerBound);

    private static partial JsValue IDBKeyRangeUpper(JsRealm realm, IdbKeyRange self, JsObject wrapper) =>
        OptionalKeyValue(realm, self.UpperBound);

    private static partial JsValue IDBKeyRangeStaticOnly(JsRealm realm, JsValue @value) =>
        IdlInterfaces.Wrap(realm, IdbKeyRange.Only(ToKey(realm, value)));

    private static partial JsValue IDBKeyRangeStaticLowerBound(JsRealm realm, JsValue @lower, bool @open) =>
        IdlInterfaces.Wrap(realm, IdbKeyRange.AtLeast(ToKey(realm, lower), open));

    private static partial JsValue IDBKeyRangeStaticUpperBound(JsRealm realm, JsValue @upper, bool @open) =>
        IdlInterfaces.Wrap(realm, IdbKeyRange.AtMost(ToKey(realm, upper), open));

    private static partial JsValue IDBKeyRangeStaticBound(JsRealm realm, JsValue @lower, JsValue @upper, bool @lowerOpen, bool @upperOpen)
    {
        var lowerKey = ToKey(realm, lower);
        var upperKey = ToKey(realm, upper);
        return IdlInterfaces.Wrap(realm, IdbKeyRange.Between(lowerKey, upperKey, lowerOpen, upperOpen));
    }

    private static partial JsValue IDBKeyRangeIncludes(JsRealm realm, IdbKeyRange self, JsObject wrapper, JsValue @key) =>
        JsValue.Boolean(self.Includes(ToKey(realm, key)));

    // ---- IDBRecord

    private static partial JsValue IDBRecordKey(JsRealm realm, IdbRecord self, JsObject wrapper) =>
        Cached(self, "key", 0, () => KeyValue(realm, self.Key));

    private static partial JsValue IDBRecordPrimaryKey(JsRealm realm, IdbRecord self, JsObject wrapper) =>
        Cached(self, "primaryKey", 0, () => KeyValue(realm, self.PrimaryKey));

    private static partial JsValue IDBRecordValue(JsRealm realm, IdbRecord self, JsObject wrapper) =>
        Cached(self, "value", 0, () => StructuredClone.Deserialize(realm, self.Value));

    // ---- IDBRequest

    private static partial JsValue IDBRequestResult(JsRealm realm, IdbRequest self, JsObject wrapper)
    {
        var result = self.Result;
        return Cached(self, "result", self.ResultVersion, () => ResultValue(realm, result));
    }

    private static partial JsValue IDBRequestError(JsRealm realm, IdbRequest self, JsObject wrapper) =>
        ErrorValue(realm, self.Error);

    private static partial JsValue IDBRequestSource(JsRealm realm, IdbRequest self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, self.Source);

    // ---- IDBFactory

    private static partial JsValue IDBFactoryOpen(JsRealm realm, IdbFactory self, JsValue[] args)
    {
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var versionValue = IdlMarshal.Argument(args, 1);
        ulong? version = versionValue.IsUndefined ? null : IdlMarshal.ToUnsignedLongLongEnforceRange(realm, versionValue);
        try
        {
            return IdlInterfaces.Wrap(realm, self.Open(name, version));
        }
        catch (IndexedDbTypeError ex)
        {
            throw TypeError(realm, ex.Message);
        }
    }

    private static partial JsValue IDBFactoryDatabases(JsRealm realm, IdbFactory self, JsObject wrapper)
    {
        IReadOnlyList<IdbDatabaseInfo> databases;
        try
        {
            databases = self.Databases();
        }
        catch (DomException ex)
        {
            return FetchBinding.RejectedPromise(realm, DomExceptionBinding.Make(realm, ex.Name, ex.Message));
        }

        return FetchBinding.MakePromise(realm, (resolve, _) => MessagingBinding.TryQueueTask(realm, () =>
        {
            var items = new List<JsValue>();
            foreach (var database in databases)
            {
                var info = realm.NewOrdinaryObject();
                info.DefineOwnProperty("name", PropertyDescriptor.Data(JsValue.String(database.Name), true, true, true));
                info.DefineOwnProperty("version", PropertyDescriptor.Data(JsValue.Number(database.Version), true, true, true));
                items.Add(JsValue.Object(info));
            }

            AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [NodeBindings.MakeArray(realm, items)]);
        }));
    }

    private static partial JsValue IDBFactoryCmp(JsRealm realm, IdbFactory self, JsObject wrapper, JsValue @first, JsValue @second)
    {
        var a = ToKey(realm, first);
        var b = ToKey(realm, second);
        return JsValue.Number(a.CompareTo(b));
    }

    // ---- IDBDatabase

    private static partial JsValue IDBDatabaseVersion(JsRealm realm, IdbConnection self, JsObject wrapper) =>
        JsValue.Number(self.Version);

    private static partial JsValue IDBDatabaseTransaction(JsRealm realm, IdbConnection self, JsValue[] args)
    {
        var (single, sequence) = ToStringOrSequence(realm, args[0]);
        var modeValue = IdlMarshal.Argument(args, 1);
        var mode = modeValue.IsUndefined ? IDBTransactionMode.Readonly : IdlMarshal.ToDomString(realm, modeValue) switch
        {
            "readonly" => IDBTransactionMode.Readonly,
            "readwrite" => IDBTransactionMode.Readwrite,
            "versionchange" => IDBTransactionMode.Versionchange,
            var other => throw TypeError(realm, $"'{other}' is not a valid value for enumeration IDBTransactionMode."),
        };
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 2), "IDBTransactionOptions");
        var durabilityValue = IdlMarshal.DictionaryMember(realm, options, "durability");
        var durability = durabilityValue.IsUndefined ? IDBTransactionDurability.Default : IdlMarshal.ToDomString(realm, durabilityValue) switch
        {
            "default" => IDBTransactionDurability.Default,
            "strict" => IDBTransactionDurability.Strict,
            "relaxed" => IDBTransactionDurability.Relaxed,
            var other => throw TypeError(realm, $"'{other}' is not a valid value for enumeration IDBTransactionDurability."),
        };
        try
        {
            return IdlInterfaces.Wrap(realm, self.Transaction(sequence ?? [single!], mode, durability));
        }
        catch (IndexedDbTypeError ex)
        {
            throw TypeError(realm, ex.Message);
        }
    }

    private static partial JsValue IDBDatabaseCreateObjectStore(JsRealm realm, IdbConnection self, JsValue[] args)
    {
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "IDBObjectStoreParameters");
        var autoIncrement = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "autoIncrement"));
        var keyPathValue = IdlMarshal.DictionaryMember(realm, options, "keyPath");
        Func<IdbKeyPath?> keyPath = () => null;
        if (!keyPathValue.IsNullish)
        {
            keyPath = KeyPathFrom(ToStringOrSequence(realm, keyPathValue));
        }

        return IdlInterfaces.Wrap(realm, self.CreateObjectStore(name, keyPath, autoIncrement));
    }

    // ---- IDBTransaction

    private static partial JsValue IDBTransactionError(JsRealm realm, IdbTransaction self, JsObject wrapper) =>
        ErrorValue(realm, self.Error);

    // ---- IDBObjectStore

    private static partial JsValue IDBObjectStoreKeyPath(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper) =>
        Cached(self, "keyPath", 0, () => KeyPathValue(realm, self.KeyPath));

    private static partial JsValue IDBObjectStorePut(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @value, JsValue @key) =>
        AddOrPut(realm, self, value, key, noOverwrite: false);

    private static partial JsValue IDBObjectStoreAdd(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @value, JsValue @key) =>
        AddOrPut(realm, self, value, key, noOverwrite: true);

    private static JsValue AddOrPut(JsRealm realm, IdbObjectStoreHandle self, JsValue value, JsValue key, bool noOverwrite) =>
        IdlInterfaces.Wrap(realm, self.AddOrPut(
            () => StructuredClone.Serialize(realm, value),
            key.IsUndefined ? null : () => ToKey(realm, key),
            noOverwrite));

    private static partial JsValue IDBObjectStoreDelete(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.Delete(() => ToRange(realm, query, nullDisallowed: true)));

    private static partial JsValue IDBObjectStoreGet(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.Get(() => ToRange(realm, query, nullDisallowed: true)));

    private static partial JsValue IDBObjectStoreGetKey(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.GetKey(() => ToRange(realm, query, nullDisallowed: true)));

    private static partial JsValue IDBObjectStoreGetAll(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @queryOrOptions, int? @count) =>
        IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Value, () => GetAllQuery(realm, queryOrOptions, count)));

    private static partial JsValue IDBObjectStoreGetAllKeys(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @queryOrOptions, int? @count) =>
        IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Key, () => GetAllQuery(realm, queryOrOptions, count)));

    private static partial JsValue IDBObjectStoreGetAllRecords(JsRealm realm, IdbObjectStoreHandle self, JsValue[] args)
    {
        var options = GetAllOptions(realm, IdlMarshal.Argument(args, 0));
        return IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Record, () => options.ToQuery(realm)));
    }

    private static partial JsValue IDBObjectStoreCount(JsRealm realm, IdbObjectStoreHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.Count(() => ToRange(realm, query, nullDisallowed: false)));

    private static partial JsValue IDBObjectStoreOpenCursor(JsRealm realm, IdbObjectStoreHandle self, JsValue[] args) =>
        OpenCursor(realm, args, self.OpenCursor, keyOnly: false);

    private static partial JsValue IDBObjectStoreOpenKeyCursor(JsRealm realm, IdbObjectStoreHandle self, JsValue[] args) =>
        OpenCursor(realm, args, self.OpenCursor, keyOnly: true);

    private static partial JsValue IDBObjectStoreCreateIndex(JsRealm realm, IdbObjectStoreHandle self, JsValue[] args)
    {
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var keyPath = KeyPathFrom(ToStringOrSequence(realm, args[1]));
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 2), "IDBIndexParameters");
        var multiEntry = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "multiEntry"));
        var unique = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "unique"));
        return IdlInterfaces.Wrap(realm, self.CreateIndex(name, keyPath, unique, multiEntry));
    }

    private static JsValue OpenCursor(JsRealm realm, JsValue[] args, Func<Func<IdbKeyRange>, IDBCursorDirection, bool, IdbRequest> open, bool keyOnly)
    {
        var query = IdlMarshal.Argument(args, 0);
        var direction = ToDirection(realm, IdlMarshal.Argument(args, 1));
        return IdlInterfaces.Wrap(realm, open(() => ToRange(realm, query, nullDisallowed: false), direction, keyOnly));
    }

    /// <summary>The members of an IDBGetAllOptions dictionary. The query stays a
    /// script value until the request converts it to a key range.</summary>
    private readonly record struct GetAllOptionsValue(JsValue Query, IDBCursorDirection Direction, uint Count)
    {
        public IdbGetAllQuery ToQuery(JsRealm realm) => new(ToRange(realm, Query, nullDisallowed: false), Direction, Count);
    }

    private static GetAllOptionsValue GetAllOptions(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "IDBGetAllOptions");
        var countValue = IdlMarshal.DictionaryMember(realm, dictionary, "count");
        var count = countValue.IsUndefined ? 0u : unchecked((uint)IdlMarshal.ToUnsignedLongEnforceRange(realm, countValue));
        var direction = ToDirection(realm, IdlMarshal.DictionaryMember(realm, dictionary, "direction"));
        var query = IdlMarshal.DictionaryMember(realm, dictionary, "query");
        return new GetAllOptionsValue(query, direction, count);
    }

    // IndexedDB §5.12: a first argument that could be a key range is one;
    // anything else is an IDBGetAllOptions dictionary. Null and undefined stay
    // on the key range path, so getAll(null, count) keeps its 2.0 meaning and
    // honors the count.
    private static IdbGetAllQuery GetAllQuery(JsRealm realm, JsValue queryOrOptions, int? count)
    {
        if (queryOrOptions.IsNullish || IsPotentiallyValidKeyRange(realm, queryOrOptions))
        {
            return new IdbGetAllQuery(ToRange(realm, queryOrOptions, nullDisallowed: false), IDBCursorDirection.Next, count is { } c ? unchecked((uint)c) : 0);
        }

        return GetAllOptions(realm, queryOrOptions).ToQuery(realm);
    }

    // ---- IDBIndex

    private static partial JsValue IDBIndexKeyPath(JsRealm realm, IdbIndexHandle self, JsObject wrapper) =>
        Cached(self, "keyPath", 0, () => KeyPathValue(realm, self.KeyPath));

    private static partial JsValue IDBIndexGet(JsRealm realm, IdbIndexHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.Get(() => ToRange(realm, query, nullDisallowed: true)));

    private static partial JsValue IDBIndexGetKey(JsRealm realm, IdbIndexHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.GetKey(() => ToRange(realm, query, nullDisallowed: true)));

    private static partial JsValue IDBIndexGetAll(JsRealm realm, IdbIndexHandle self, JsObject wrapper, JsValue @queryOrOptions, int? @count) =>
        IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Value, () => GetAllQuery(realm, queryOrOptions, count)));

    private static partial JsValue IDBIndexGetAllKeys(JsRealm realm, IdbIndexHandle self, JsObject wrapper, JsValue @queryOrOptions, int? @count) =>
        IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Key, () => GetAllQuery(realm, queryOrOptions, count)));

    private static partial JsValue IDBIndexGetAllRecords(JsRealm realm, IdbIndexHandle self, JsValue[] args)
    {
        var options = GetAllOptions(realm, IdlMarshal.Argument(args, 0));
        return IdlInterfaces.Wrap(realm, self.GetAll(IdbRetrievalKind.Record, () => options.ToQuery(realm)));
    }

    private static partial JsValue IDBIndexCount(JsRealm realm, IdbIndexHandle self, JsObject wrapper, JsValue @query) =>
        IdlInterfaces.Wrap(realm, self.Count(() => ToRange(realm, query, nullDisallowed: false)));

    private static partial JsValue IDBIndexOpenCursor(JsRealm realm, IdbIndexHandle self, JsValue[] args) =>
        OpenCursor(realm, args, self.OpenCursor, keyOnly: false);

    private static partial JsValue IDBIndexOpenKeyCursor(JsRealm realm, IdbIndexHandle self, JsValue[] args) =>
        OpenCursor(realm, args, self.OpenCursor, keyOnly: true);

    // ---- IDBCursor

    private static partial JsValue IDBCursorSource(JsRealm realm, IdbCursor self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, self.Source);

    private static partial JsValue IDBCursorKey(JsRealm realm, IdbCursor self, JsObject wrapper) =>
        Cached(self, "key", self.PositionVersion, () => OptionalKeyValue(realm, self.Key));

    private static partial JsValue IDBCursorPrimaryKey(JsRealm realm, IdbCursor self, JsObject wrapper) =>
        Cached(self, "primaryKey", self.PositionVersion, () => OptionalKeyValue(realm, self.PrimaryKey));

    private static partial JsValue IDBCursorAdvance(JsRealm realm, IdbCursor self, JsObject wrapper, int @count)
    {
        if (count == 0)
        {
            throw TypeError(realm, "The count must be greater than zero.");
        }

        self.Advance(unchecked((uint)count));
        return JsValue.Undefined;
    }

    private static partial JsValue IDBCursorContinue(JsRealm realm, IdbCursor self, JsObject wrapper, JsValue @key)
    {
        self.Continue(key.IsUndefined ? null : () => ToKey(realm, key));
        return JsValue.Undefined;
    }

    private static partial JsValue IDBCursorContinuePrimaryKey(JsRealm realm, IdbCursor self, JsObject wrapper, JsValue @key, JsValue @primaryKey)
    {
        self.ContinuePrimaryKey(() => ToKey(realm, key), () => ToKey(realm, primaryKey));
        return JsValue.Undefined;
    }

    private static partial JsValue IDBCursorUpdate(JsRealm realm, IdbCursor self, JsObject wrapper, JsValue @value) =>
        IdlInterfaces.Wrap(realm, self.Update(() => StructuredClone.Serialize(realm, value)));

    private static partial JsValue IDBCursorWithValueValue(JsRealm realm, IdbCursorWithValue self, JsObject wrapper) =>
        Cached(self, "value", self.PositionVersion, () => self.Value is { } value ? StructuredClone.Deserialize(realm, value) : JsValue.Undefined);
}
