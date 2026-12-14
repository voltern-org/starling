// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Js.Runtime;
using WasmEngine = Wasmtime.Engine;
using WasmFunction = Wasmtime.Function;
using WasmStore = Wasmtime.Store;

namespace Starling.Bindings;

/// <summary>
/// The WebAssembly state of one realm: its Wasmtime store, the memories script can
/// see, the Tag and Exception object caches, and the exceptions that cross between
/// wasm and script. One realm runs on one thread at a time, so nothing here locks.
/// </summary>
internal sealed unsafe class WasmRealmState
{
    private const int FirstCachePrune = 64;

    private readonly Lazy<WasmStore> _store;
    private readonly Dictionary<(ulong, uint, uint), WasmMemoryObject> _memories = [];
    private readonly List<WeakReference<WasmTagObject>> _tags = [];
    private readonly Dictionary<uint, WeakReference<WasmExceptionObject>> _exceptions = [];

    // A function lives as long as the store, so its address never names another function.
    private readonly Dictionary<IntPtr, JsObject> _functions = [];
    private int _nextExceptionCachePrune = FirstCachePrune;
    private int _nextTagCachePrune = FirstCachePrune;
    private WasmJsTagObject? _jsTag;
    private WasmFunction? _takeException;
    private WasmExnRoot? _takenException;
    private ExceptionDispatchInfo? _hostFault;
    private WasmCall? _wasmCall;

    public WasmRealmState(
        Lazy<WasmEngine> engine,
        JsRealm realm,
        JsObject tagPrototype,
        JsObject exceptionPrototype,
        JsObject runtimeErrorPrototype)
    {
        _store = new Lazy<WasmStore>(() => new WasmStore(engine.Value));
        Realm = realm;
        GlobalPrototype = new JsObject(realm.ObjectPrototype);
        TagPrototype = tagPrototype;
        ExceptionPrototype = exceptionPrototype;
        RuntimeErrorPrototype = runtimeErrorPrototype;
    }

    public WasmStore Store => _store.Value;

    public JsRealm Realm { get; }

    public JsObject GlobalPrototype { get; }

    public Dictionary<(ulong, uint, uint, uint), WasmGlobalObject> Globals { get; } = [];

    public JsObject TagPrototype { get; }

    public JsObject ExceptionPrototype { get; }

    public JsObject RuntimeErrorPrototype { get; }

    /// <summary>The store's context. This state holds the store, so the pointer stays
    /// valid while the state lives.</summary>
    public IntPtr Context => WasmtimeNative.Context(Store);

    /// <summary>Starts a native call that can run this store's wasm. Pair it with
    /// <see cref="ExitWasmCall"/>. Wasmtime sets the store's stack limit at the outermost
    /// such call, from this thread's stack, so nested calls must stay on this thread.</summary>
    /// <exception cref="JsThrow">A RangeError: this thread has too little stack left.</exception>
    /// <exception cref="InvalidOperationException">The store has a call active on another
    /// thread. This catches a host that enters the store from a second thread, as far as
    /// the entry passes through here. A native function turns it into a TypeError for script.</exception>
    public void EnterWasmCall()
    {
        var thread = Environment.CurrentManagedThreadId;
        if (_wasmCall is { } active && active.ThreadId != thread)
        {
            throw new InvalidOperationException("A WebAssembly store was entered from a second thread during a call.");
        }

        if (!WasmExecutionStack.HasRoomForCall(outermost: _wasmCall is null))
        {
            throw new JsThrow(Realm.NewRangeError("Maximum call stack size exceeded"));
        }

        _wasmCall = new WasmCall(thread, (_wasmCall?.Depth ?? 0) + 1);
    }

    /// <summary>Ends a call that <see cref="EnterWasmCall"/> started. Script runs next, so
    /// the memory buffers catch up with any growth in the call.</summary>
    public void ExitWasmCall()
    {
        var active = _wasmCall ?? throw new InvalidOperationException("No WebAssembly call is active in the store.");
        _wasmCall = active.Depth == 1 ? null : active with { Depth = active.Depth - 1 };
        RefreshMemoryBuffersAfterWasm();
    }

    /// <summary>[WASM-JS-API] "get the JavaScript exception tag": allocated in the store on first use.</summary>
    public WasmJsTagObject JsTag
    {
        get
        {
            if (_jsTag is null)
            {
                ImmutableArray<WasmValueType> parameters = [WasmValueType.ExternRef];
                _jsTag = new WasmJsTagObject(TagPrototype, this, NewNativeTag(parameters));
                RememberTag(_jsTag);
            }

            return _jsTag;
        }
    }

    /// <summary>[WASM-JS-API] the Memory object cache: the script object for a memory
    /// address, made by <paramref name="create"/> the first time.</summary>
    public WasmMemoryObject MemoryObject(WasmtimeMemory memory, Func<WasmMemoryObject> create)
    {
        if (!_memories.TryGetValue(memory.Identity, out var cached))
        {
            cached = create();
            _memories.Add(memory.Identity, cached);
        }

        return cached;
    }

    /// <summary>Runs <see cref="WasmMemoryObject.RefreshAfterWasm"/> on every memory script
    /// can see. Call it wherever control passes from wasm to script.</summary>
    public void RefreshMemoryBuffersAfterWasm()
    {
        foreach (var memory in _memories.Values)
        {
            memory.RefreshAfterWasm();
        }
    }

    /// <summary>Whether <paramref name="tag"/> lives in this realm's store. A tag from
    /// another store must not reach a native call with this store's context.</summary>
    public bool Owns(WasmTagObject tag) => ReferenceEquals(tag.Owner, this);

    /// <summary>[WASM-JS-API] the <c>Tag</c> constructor: tag_alloc, then the Tag object cache.</summary>
    public WasmUserTagObject CreateTag(JsObject prototype, ImmutableArray<WasmValueType> parameters)
    {
        var tag = new WasmUserTagObject(prototype, this, NewNativeTag(parameters), parameters);
        RememberTag(tag);
        return tag;
    }

    /// <summary>Defines an import of <paramref name="tag"/>, which this store owns.</summary>
    public void DefineTag(WasmtimeLinkerHandle linker, string module, string name, WasmTagObject tag)
    {
        if (!Owns(tag))
        {
            throw new InvalidOperationException("The tag belongs to another realm's store.");
        }

        Define(linker, module, name, new WasmtimeExtern { Kind = WasmtimeNative.ExternKindTag, Tag = tag.Native });
    }

    /// <summary>Defines <paramref name="item"/>, which this store owns, in <paramref name="linker"/>.</summary>
    public void Define(WasmtimeLinkerHandle linker, string module, string name, WasmtimeExtern item)
    {
        var moduleBytes = Encoding.UTF8.GetBytes(module);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        IntPtr error;
        fixed (byte* modulePointer = moduleBytes)
        fixed (byte* namePointer = nameBytes)
        {
            error = WasmtimeNative.wasmtime_linker_define(
                linker.DangerousGetHandle(), Context,
                modulePointer, (nuint)moduleBytes.Length, namePointer, (nuint)nameBytes.Length, &item);
        }

        GC.KeepAlive(linker);
        WasmtimeNative.ThrowIfError(error, $"Defining import {module}.{name}");
    }

    /// <summary>[WASM-JS-API] the Exported Function cache: the script function for a
    /// function address, made by <paramref name="create"/> the first time.</summary>
    public JsObject FunctionObject(WasmtimeFunc function, Func<JsObject> create)
    {
        var address = WasmtimeNative.wasmtime_func_to_raw(Context, &function);
        if (!_functions.TryGetValue(address, out var cached))
        {
            cached = create();
            _functions.Add(address, cached);
        }

        return cached;
    }

    /// <summary>[WASM-JS-API] "create a host function", the throw steps: a thrown
    /// <c>WebAssembly.Exception</c> enters wasm as itself, and any other value as an
    /// exception of the JavaScript exception tag. Runs inside a host function call.</summary>
    /// <returns>The trap that the host function returns.</returns>
    public IntPtr ThrowIntoWasm(IntPtr context, JsThrow thrown)
    {
        try
        {
            if (thrown.Value.IsObject && thrown.Value.AsObject is WasmExceptionObject exception && Owns(exception.Tag))
            {
                var root = exception.EnterWasm(() => AllocateException(context, exception)).Value;
                return WasmtimeNative.wasmtime_context_set_exception(context, &root);
            }

            return ThrowJsValue(context, thrown.Value);
        }
        catch (JsThrow conversionError)
        {
            return FailHostCall(conversionError);
        }
        catch (Exception)
        {
            // Wasm cannot see the value, so its caller gets it unchanged.
            return FailHostCall(thrown);
        }
    }

    /// <summary>Keeps <paramref name="exception"/> for the next wasm caller on this realm
    /// and returns a trap that wasm cannot catch, so a cancellation or a host failure
    /// unwinds every wasm frame.</summary>
    public IntPtr FailHostCall(Exception exception)
    {
        _hostFault = ExceptionDispatchInfo.Capture(exception);
        return WasmtimeNative.NewTrap(exception.Message);
    }

    /// <summary>Settles a wasm call that Wasmtime reported as failed. Rethrows the .NET
    /// exception a host function kept, or returns the script value of the exception
    /// that left wasm, or returns null when the call trapped.</summary>
    public JsValue? TakeCallFailure()
    {
        var hostFault = _hostFault;
        _hostFault = null;

        // [WASM-JS-API] "call an Exported Function": an exception that leaves wasm reaches
        // script. The store keeps the last one until it is taken, so taking it after every
        // failed call keeps a later trap from reporting a stale exception.
        JsValue? thrown = null;
        if (WasmtimeNative.wasmtime_context_has_exception(Context))
        {
            thrown = ToScriptValue(TakePendingException());
        }

        hostFault?.Throw();
        return thrown;
    }

    private WasmtimeTag NewNativeTag(ImmutableArray<WasmValueType> parameters)
    {
        var tagType = WasmtimeNative.wasm_tagtype_new(WasmtimeNative.NewFuncType(parameters.AsSpan(), []));
        try
        {
            WasmtimeTag tag;
            WasmtimeNative.ThrowIfError(WasmtimeNative.wasmtime_tag_new(Context, tagType, &tag), "Creating a tag");
            return tag;
        }
        finally
        {
            WasmtimeNative.wasm_tagtype_delete(tagType);
        }
    }

    /// <summary>[WASM-JS-API] "create a Tag object from a tag address": the cached object, or a
    /// new one when the tag has none or script dropped it.</summary>
    public WasmTagObject TagObjectFor(WasmtimeTag tag)
    {
        var context = Context;
        for (var i = _tags.Count - 1; i >= 0; i--)
        {
            if (!_tags[i].TryGetTarget(out var cached))
            {
                _tags.RemoveAt(i);
                continue;
            }

            var native = cached.Native;
            if (WasmtimeNative.wasmtime_tag_eq(context, &native, &tag))
            {
                return cached;
            }
        }

        var created = new WasmUserTagObject(TagPrototype, this, tag, ReadTagParameters(tag));
        RememberTag(created);
        return created;
    }

    private void RememberTag(WasmTagObject tag)
    {
        if (_tags.Count >= _nextTagCachePrune)
        {
            _tags.RemoveAll(static entry => !entry.TryGetTarget(out _));
            _nextTagCachePrune = Math.Max(FirstCachePrune, _tags.Count * 2);
        }

        _tags.Add(new WeakReference<WasmTagObject>(tag));
    }

    private ImmutableArray<WasmValueType> ReadTagParameters(WasmtimeTag tag)
    {
        var tagType = WasmtimeNative.wasmtime_tag_type(Context, &tag);
        try
        {
            var parameters = WasmtimeNative.wasm_functype_params(WasmtimeNative.wasm_tagtype_functype(tagType));
            var builder = ImmutableArray.CreateBuilder<WasmValueType>(checked((int)parameters->Size));
            for (nuint i = 0; i < parameters->Size; i++)
            {
                builder.Add(WasmtimeNative.ClassifyValType(parameters->Data[i]));
            }

            return builder.MoveToImmutable();
        }
        finally
        {
            WasmtimeNative.wasm_tagtype_delete(tagType);
        }
    }

    private IntPtr ThrowJsValue(IntPtr context, JsValue value)
    {
        var tag = JsTag.Native;
        var field = WasmPayloadMarshal.ToExternRefField(context, value);
        WasmtimeExnRef created;
        try
        {
            WasmtimeNative.ThrowIfError(
                WasmtimeNative.wasmtime_exnref_new(context, &tag, &field, 1, &created),
                "Creating an exception of the JavaScript exception tag");
        }
        finally
        {
            WasmPayloadMarshal.ReleaseField(ref field);
        }

        var trap = WasmtimeNative.wasmtime_context_set_exception(context, &created);
        WasmtimeNative.wasmtime_exnref_unroot(&created);
        return trap;
    }

    // [WASM-JS-API] the Exception constructor allocates its exception at once. Starling
    // allocates it when the object first enters wasm, which script cannot tell apart.
    private WasmExnRoot AllocateException(IntPtr context, WasmExceptionObject exception)
    {
        var tag = exception.Tag.Native;
        var fields = new WasmtimeVal[exception.Payload.Length];
        var converted = 0;
        WasmtimeExnRef created;
        try
        {
            for (; converted < fields.Length; converted++)
            {
                fields[converted] = WasmPayloadMarshal.ToField(Realm, context, exception.Payload[converted]);
            }

            fixed (WasmtimeVal* pointer = fields)
            {
                WasmtimeNative.ThrowIfError(
                    WasmtimeNative.wasmtime_exnref_new(context, &tag, pointer, (nuint)fields.Length, &created),
                    "Creating an exception");
            }
        }
        finally
        {
            for (var i = 0; i < converted; i++)
            {
                WasmPayloadMarshal.ReleaseField(ref fields[i]);
            }
        }

        Remember(WasmtimeNative.wasmtime_exnref_to_raw(context, &created), exception);
        return new WasmExnRoot(created);
    }

    // take_exception called from plain host code leaves the exception rooted until the
    // store is dropped. Called inside a host function, the root ends when that call
    // returns, so the exception is taken inside a host function made for the purpose.
    private WasmExnRoot TakePendingException()
    {
        _takeException ??= WasmFunction.FromCallback(Store, TakeExceptionInHostCall);
        _takeException.Invoke();
        var taken = _takenException ?? throw new InvalidOperationException("The store reported a pending exception but held none.");
        _takenException = null;
        return taken;
    }

    private void TakeExceptionInHostCall()
    {
        WasmtimeExnRef exception;
        if (WasmtimeNative.wasmtime_context_take_exception(Context, &exception))
        {
            _takenException = new WasmExnRoot(exception);
        }
    }

    // [WASM-JS-API] "call an Exported Function": an exception of the JavaScript exception
    // tag gives back its payload, and any other becomes an Exception object.
    private JsValue ToScriptValue(WasmExnRoot root)
    {
        var context = Context;
        var exception = root.Value;
        WasmtimeTag tag;
        WasmtimeNative.ThrowIfError(WasmtimeNative.wasmtime_exnref_tag(context, &exception, &tag), "Reading an exception's tag");
        var tagObject = TagObjectFor(tag);
        if (tagObject is not WasmUserTagObject userTag)
        {
            var payload = WasmPayloadMarshal.ReadPayload(context, exception);
            root.Dispose();
            return payload[0].ToJsValue(Realm);
        }

        var raw = WasmtimeNative.wasmtime_exnref_to_raw(context, &exception);
        if (CachedException(context, raw) is { } cached)
        {
            root.Dispose();
            return JsValue.Object(cached);
        }

        var created = new WasmExceptionObject(
            ExceptionPrototype, userTag, WasmPayloadMarshal.ReadPayload(context, exception), root);
        Remember(raw, created);
        return JsValue.Object(created);
    }

    // [WASM-JS-API] the Exception object cache, keyed by GC heap reference. A cached
    // object owns a root of its exception, so no other exception can take that reference
    // while the object lives. A moving collector may still change an exception's
    // reference, so a hit counts only when the cached object's own root still has it.
    private WasmExceptionObject? CachedException(IntPtr context, uint raw)
    {
        if (!_exceptions.TryGetValue(raw, out var weak))
        {
            return null;
        }

        if (weak.TryGetTarget(out var cached) && cached.Native is WasmExceptionNative.InWasm inWasm)
        {
            var root = inWasm.Root.Value;
            if (WasmtimeNative.wasmtime_exnref_to_raw(context, &root) == raw)
            {
                return cached;
            }
        }

        _exceptions.Remove(raw);
        return null;
    }

    private void Remember(uint raw, WasmExceptionObject exception)
    {
        if (_exceptions.Count >= _nextExceptionCachePrune)
        {
            foreach (var (key, entry) in _exceptions)
            {
                if (!entry.TryGetTarget(out _))
                {
                    _exceptions.Remove(key);
                }
            }

            _nextExceptionCachePrune = Math.Max(FirstCachePrune, _exceptions.Count * 2);
        }

        _exceptions[raw] = new WeakReference<WasmExceptionObject>(exception);
    }
}

/// <summary>Owns one root of a Wasmtime exception object.</summary>
internal sealed unsafe class WasmExnRoot : IDisposable
{
    private readonly WasmtimeExnRef _root;
    private int _released;

    public WasmExnRoot(WasmtimeExnRef root) => _root = root;

    ~WasmExnRoot() => Release();

    /// <summary>The root, which native calls borrow.</summary>
    /// <exception cref="ObjectDisposedException">The root was released.</exception>
    public WasmtimeExnRef Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _released) != 0, this);
            return _root;
        }
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        var root = _root;
        WasmtimeNative.wasmtime_exnref_unroot(&root);
    }
}

/// <summary>Converts exception payload values to and from <c>wasmtime_val_t</c>.</summary>
internal static unsafe class WasmPayloadMarshal
{
    /// <summary>A field that the caller releases with <see cref="ReleaseField"/>.</summary>
    public static WasmtimeVal ToField(JsRealm realm, IntPtr context, WasmPayloadValue value) => value switch
    {
        WasmPayloadValue.I32 i32 => new WasmtimeVal { Kind = WasmtimeVal.KindI32, I32 = i32.Value },
        WasmPayloadValue.I64 i64 => new WasmtimeVal { Kind = WasmtimeVal.KindI64, I64 = i64.Value },
        WasmPayloadValue.F32 f32 => new WasmtimeVal { Kind = WasmtimeVal.KindF32, F32Bits = BitConverter.SingleToUInt32Bits(f32.Value) },
        WasmPayloadValue.F64 f64 => new WasmtimeVal { Kind = WasmtimeVal.KindF64, F64Bits = BitConverter.DoubleToUInt64Bits(f64.Value) },
        WasmPayloadValue.ExternRef externRef => ToExternRefField(context, externRef.Value),
        WasmPayloadValue.FuncRef { Function: null } => new WasmtimeVal { Kind = WasmtimeVal.KindFuncRef },
        WasmPayloadValue.FuncRef => throw new JsThrow(realm.NewTypeError(
            "Starling cannot pass a WebAssembly.Exception with a function payload into WebAssembly")),
        _ => throw new InvalidOperationException($"A payload value of kind {value.GetType().Name} has no script source."),
    };

    // [WASM-JS-API] ToWebAssemblyValue(v, externref): null is the null reference. Any
    // other value is held through a GCHandle, the convention Wasmtime.Dotnet uses too.
    public static WasmtimeVal ToExternRefField(IntPtr context, JsValue value)
    {
        var field = new WasmtimeVal { Kind = WasmtimeVal.KindExternRef };
        if (value.IsNull)
        {
            return field;
        }

        var data = GCHandle.ToIntPtr(GCHandle.Alloc((object)value));
        if (!WasmtimeNative.wasmtime_externref_new(context, data, &FreeExternRefData, &field.ExternRef))
        {
            throw new InvalidOperationException("Wasmtime could not allocate an externref.");
        }

        return field;
    }

    public static void ReleaseField(ref WasmtimeVal field)
    {
        if (field.Kind == WasmtimeVal.KindExternRef && field.ExternRef.StoreId != 0)
        {
            fixed (WasmtimeExternRef* reference = &field.ExternRef)
            {
                WasmtimeNative.wasmtime_externref_unroot(reference);
            }
        }
    }

    /// <summary>[WASM-JS-API] exn_read, with each value already in its script form where it has one.</summary>
    public static ImmutableArray<WasmPayloadValue> ReadPayload(IntPtr context, WasmtimeExnRef exception)
    {
        var count = WasmtimeNative.wasmtime_exnref_field_count(context, &exception);
        var builder = ImmutableArray.CreateBuilder<WasmPayloadValue>(checked((int)count));
        for (nuint i = 0; i < count; i++)
        {
            WasmtimeVal field;
            WasmtimeNative.ThrowIfError(WasmtimeNative.wasmtime_exnref_field(context, &exception, i, &field), "Reading an exception field");
            try
            {
                builder.Add(FromField(context, field));
            }
            finally
            {
                WasmtimeNative.wasmtime_val_unroot(&field);
            }
        }

        return builder.MoveToImmutable();
    }

    internal static WasmPayloadValue FromField(IntPtr context, WasmtimeVal field)
    {
        switch (field.Kind)
        {
            case WasmtimeVal.KindI32:
                return new WasmPayloadValue.I32(field.I32);
            case WasmtimeVal.KindI64:
                return new WasmPayloadValue.I64(field.I64);
            case WasmtimeVal.KindF32:
                return new WasmPayloadValue.F32(BitConverter.UInt32BitsToSingle(field.F32Bits));
            case WasmtimeVal.KindF64:
                return new WasmPayloadValue.F64(BitConverter.UInt64BitsToDouble(field.F64Bits));
            case WasmtimeVal.KindExternRef when field.ExternRef.StoreId == 0:
                return new WasmPayloadValue.ExternRef(JsValue.Null);
            case WasmtimeVal.KindExternRef:
                var data = WasmtimeNative.wasmtime_externref_data(context, &field.ExternRef);
                return data != IntPtr.Zero && GCHandle.FromIntPtr(data).Target is JsValue value
                    ? new WasmPayloadValue.ExternRef(value)
                    : new WasmPayloadValue.Opaque();
            case WasmtimeVal.KindFuncRef when field.FuncRef.StoreId == 0:
                return new WasmPayloadValue.FuncRef(null);
            default:
                return new WasmPayloadValue.Opaque();
        }
    }

    // Wasmtime runs this when the store frees the externref, on whatever thread frees it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FreeExternRefData(IntPtr data)
    {
        try
        {
            GCHandle.FromIntPtr(data).Free();
        }
        catch (Exception exception)
        {
            Environment.FailFast("Wasmtime released an externref that Starling did not create.", exception);
        }
    }
}

/// <summary>The thread that a store's active native calls run on, and how many are nested.</summary>
internal readonly record struct WasmCall(int ThreadId, int Depth);
