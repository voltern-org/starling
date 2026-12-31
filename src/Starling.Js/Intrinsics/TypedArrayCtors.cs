using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-262 §25.2 TypedArray constructors and shared prototype.</summary>
public static class TypedArrayCtors
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var shared = realm.TypedArrayPrototype;
        var abstractCtor = InstallAbstractCtor(realm, shared);
        InstallSharedPrototype(realm, shared);

        InstallType(realm, abstractCtor, "Int8Array", JsTypedArrayKind.Int8);
        InstallType(realm, abstractCtor, "Uint8Array", JsTypedArrayKind.Uint8);
        InstallType(realm, abstractCtor, "Uint8ClampedArray", JsTypedArrayKind.Uint8Clamped);
        InstallType(realm, abstractCtor, "Int16Array", JsTypedArrayKind.Int16);
        InstallType(realm, abstractCtor, "Uint16Array", JsTypedArrayKind.Uint16);
        InstallType(realm, abstractCtor, "Int32Array", JsTypedArrayKind.Int32);
        InstallType(realm, abstractCtor, "Uint32Array", JsTypedArrayKind.Uint32);
        InstallType(realm, abstractCtor, "Float32Array", JsTypedArrayKind.Float32);
        InstallType(realm, abstractCtor, "Float16Array", JsTypedArrayKind.Float16);
        InstallType(realm, abstractCtor, "Float64Array", JsTypedArrayKind.Float64);
        InstallType(realm, abstractCtor, "BigInt64Array", JsTypedArrayKind.BigInt64);
        InstallType(realm, abstractCtor, "BigUint64Array", JsTypedArrayKind.BigUint64);
        Uint8ArrayBase64.Install(realm);
    }

    /// <summary>§23.2.1 the %TypedArray% abstract constructor — never directly
    /// constructible; carries <c>from</c>/<c>of</c>/@@species that the twelve
    /// concrete constructors inherit.</summary>
    private static JsNativeFunction InstallAbstractCtor(JsRealm realm, JsObject shared)
    {
        var ctor = new JsNativeFunction(realm, "TypedArray", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Abstract class TypedArray not directly constructable")), isConstructor: true);
        ctor.SetPrototypeOf(realm.FunctionPrototype);
        ArrayBufferCtor.DefineData(ctor, "prototype", JsValue.Object(shared), false, false, false);
        ArrayBufferCtor.DefineData(ctor, "name", JsValue.String("TypedArray"), false, false, true);
        ArrayBufferCtor.DefineData(ctor, "length", JsValue.Number(0), false, false, true);
        ArrayBufferCtor.DefineData(shared, "constructor", JsValue.Object(ctor), true, false, true);
        ArrayBufferCtor.DefineMethod(realm, ctor, "from", (thisV, args) => From(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, ctor, "of", (thisV, args) => Of(realm, thisV, args), 0);
        var speciesGetter = new JsNativeFunction(realm, "get [Symbol.species]", 0, (thisV, _) => thisV, isConstructor: false);
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(speciesGetter, setter: null, enumerable: false, configurable: true));
        return ctor;
    }

    private static void InstallType(JsRealm realm, JsNativeFunction abstractCtor, string name, JsTypedArrayKind kind)
    {
        var proto = new JsObject(realm.TypedArrayPrototype);

        JsNativeFunction? ctor = null;
        ctor = new JsNativeFunction(realm, name, 3, (newTarget, args) =>
        {
            // §23.2.5.1 step 1: a TypedArray constructor requires `new` (or a
            // derived super()). Resolve the instance prototype from new.target
            // so `class X extends Uint8Array {}` yields an X-prototyped view.
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError(name + " constructor requires 'new'"));
            }

            // §23.2.5.1 step 6.b: for a non-object argument ToIndex runs
            // BEFORE AllocateTypedArray reads new.target.prototype.
            var firstArg = args.Length > 0 ? args[0] : JsValue.Undefined;
            if (!firstArg.IsObject)
            {
                var elementLength = AbstractOperations.ToIndex(realm, firstArg);
                var lenProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto,
                    r => FindRealmTypePrototype(r, name, kind));
                return JsValue.Object(Allocate(realm, lenProto, kind, elementLength));
            }

            var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto,
                r => FindRealmTypePrototype(r, name, kind));
            return JsValue.Object(Construct(realm, instProto, kind, args));
        }, isConstructor: true);
        ctor.SetPrototypeOf(abstractCtor);
        realm.TypedArrayConstructors[(int)kind] = ctor;
        ArrayBufferCtor.DefineData(ctor, "prototype", JsValue.Object(proto), false, false, false);
        ArrayBufferCtor.DefineData(ctor, "name", JsValue.String(name), false, false, true);
        ArrayBufferCtor.DefineData(ctor, "length", JsValue.Number(3), false, false, true);
        ArrayBufferCtor.DefineData(ctor, "BYTES_PER_ELEMENT", JsValue.Number(JsTypedArray.BytesPerElementOf(kind)), false, false, false);
        ArrayBufferCtor.DefineData(proto, "constructor", JsValue.Object(ctor), true, false, true);
        ArrayBufferCtor.DefineData(proto, "BYTES_PER_ELEMENT", JsValue.Number(JsTypedArray.BytesPerElementOf(kind)), false, false, false);
        // §23.2.3.34: @@toStringTag lives on %TypedArray%.prototype as an
        // accessor, not on each concrete prototype — installed once in
        // InstallSharedPrototype below.

        realm.GlobalObject.DefineOwnProperty(name, PropertyDescriptor.Data(JsValue.Object(ctor), true, false, true));
    }

    /// <summary>§9.1.14 GetPrototypeFromConstructor fallback: the named concrete
    /// prototype from the constructor function's realm.</summary>
    private static JsObject FindRealmTypePrototype(JsRealm realm, string name, JsTypedArrayKind kind)
    {
        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled(name);
        return IntrinsicCtor(realm, kind).Get("prototype").AsObject;
    }

    private static JsTypedArray Construct(JsRealm realm, JsObject proto, JsTypedArrayKind kind, JsValue[] args)
    {
        var first = args[0];
        if (first.AsObject is JsArrayBuffer buffer)
        {
            return ConstructFromArrayBuffer(realm, proto, kind, buffer, args);
        }

        if (first.AsObject is JsTypedArray source)
        {
            return ConstructFromTypedArray(realm, proto, kind, source);
        }

        return ConstructFromObject(realm, proto, kind, first);
    }

    /// <summary>§23.2.5.1.b InitializeTypedArrayFromArrayBuffer.</summary>
    private static JsTypedArray ConstructFromArrayBuffer(JsRealm realm, JsObject proto, JsTypedArrayKind kind, JsArrayBuffer buffer, JsValue[] args)
    {
        var bpe = JsTypedArray.BytesPerElementOf(kind);
        var offset = args.Length > 1 ? AbstractOperations.ToIndex(realm, args[1]) : 0;
        if (offset % bpe != 0)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray byteOffset must align to element size"));
        }

        var lengthArg = args.Length > 2 ? args[2] : JsValue.Undefined;
        var explicitLength = -1L;
        if (!lengthArg.IsUndefined)
        {
            explicitLength = AbstractOperations.ToIndex(realm, lengthArg);
        }

        // The ToIndex coercions above can run user code; detachment is checked
        // only after them (§23.2.5.1.b step 6).
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray viewed buffer is detached"));
        }

        var bufferByteLength = buffer.ByteLength;
        if (lengthArg.IsUndefined)
        {
            if (buffer.IsResizable)
            {
                if (offset > bufferByteLength)
                {
                    throw new JsThrow(realm.NewRangeError("TypedArray byteOffset out of range"));
                }

                return new JsTypedArray(proto, kind, buffer, (int)offset, 0, lengthTracking: true, realm);
            }

            if (bufferByteLength % bpe != 0)
            {
                throw new JsThrow(realm.NewRangeError("TypedArray byteLength must align to element size"));
            }

            var newByteLength = bufferByteLength - offset;
            if (newByteLength < 0)
            {
                throw new JsThrow(realm.NewRangeError("TypedArray byteOffset out of range"));
            }

            return new JsTypedArray(proto, kind, buffer, (int)offset, (int)(newByteLength / bpe), lengthTracking: false, realm);
        }

        var byteLength = explicitLength * bpe;
        if (offset + byteLength > bufferByteLength)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray length out of range"));
        }

        return new JsTypedArray(proto, kind, buffer, (int)offset, (int)explicitLength, lengthTracking: false, realm);
    }

    /// <summary>§23.2.5.1.c InitializeTypedArrayFromTypedArray.</summary>
    private static JsTypedArray ConstructFromTypedArray(JsRealm realm, JsObject proto, JsTypedArrayKind kind, JsTypedArray source)
    {
        if (source.IsOutOfBounds)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray source is detached or out of bounds"));
        }

        var targetIsBig = kind is JsTypedArrayKind.BigInt64 or JsTypedArrayKind.BigUint64;
        if (targetIsBig != source.IsBigIntKind)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray content type mismatch"));
        }

        var len = source.Length;
        var target = Allocate(realm, proto, kind, len);
        CopyElements(source, target, len, 0);
        if (kind == source.Kind && kind is JsTypedArrayKind.Float16 or JsTypedArrayKind.Float32)
        {
            QuietNaNs(kind, target.Buffer.GetSpan());
        }
        return target;
    }

    /// <summary>§23.2.5.1.e InitializeTypedArrayFromArrayLike (plus the
    /// @@iterator branch of step 8).</summary>
    private static JsTypedArray ConstructFromObject(JsRealm realm, JsObject proto, JsTypedArrayKind kind, JsValue first)
    {
        var vm = realm.ActiveVm;
        var usingIterator = AbstractOperations.GetMethod(vm, first, SymbolCtor.Iterator);
        if (!usingIterator.IsUndefined)
        {
            using var values = IteratorToList(realm, first, usingIterator);
            var target = Allocate(realm, proto, kind, values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                target.SetElement(i, values.Values[i], realm);
            }

            return target;
        }

        var src = first.AsObject;
        var len = LengthOfArrayLike(realm, src);
        var arrayLike = Allocate(realm, proto, kind, len);
        for (var i = 0; i < len; i++)
        {
            arrayLike.SetElement(i, AbstractOperations.Get(vm, src, ArrayBufferCtor.IndexKey(i)), realm);
        }

        return arrayLike;
    }

    /// <summary>§7.4.3 GetIteratorFromMethod + §7.4.14 IteratorToList. The
    /// caller passes the already-fetched @@iterator method so the getter is not
    /// observably read twice; pass undefined to fetch it here (string sources).</summary>
    private static JsValueBuffer IteratorToList(JsRealm realm, JsValue iterable, JsValue method)
    {
        var vm = realm.ActiveVm;
        IteratorRecord record;
        if (method.IsUndefined || !method.IsObject)
        {
            record = AbstractOperations.GetIterator(realm, vm, iterable);
        }
        else
        {
            var iterObj = AbstractOperations.Call(vm, method, iterable, Array.Empty<JsValue>());
            if (!iterObj.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("iterator method did not return an object"));
            }

            var nextMethod = AbstractOperations.Get(vm, iterObj.AsObject, "next");
            record = new IteratorRecord(iterObj, nextMethod, Done: false);
        }

        var values = new JsValueBuffer();
        try
        {
            while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } result)
            {
                values.Add(AbstractOperations.IteratorValue(vm, result));
            }
            return values;
        }
        catch
        {
            values.Dispose();
            throw;
        }
    }

    /// <summary>§7.3.19 LengthOfArrayLike clamped to the allocatable range.</summary>
    private static int LengthOfArrayLike(JsRealm realm, JsObject src)
    {
        var lenV = AbstractOperations.Get(realm.ActiveVm, src, "length");
        var n = AbstractOperations.ToIntegerOrInfinity(realm, lenV);
        if (n <= 0)
        {
            return 0;
        }

        if (n > int.MaxValue)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray length out of range"));
        }

        return (int)n;
    }

    private static JsTypedArray Allocate(JsRealm realm, JsObject proto, JsTypedArrayKind kind, long length)
    {
        // AllocateBuffer rejects a byte length past Array.MaxLength, so the
        // element count fits an int below.
        var buffer = ArrayBufferCtor.AllocateBuffer(realm, realm.ArrayBufferPrototype, length * JsTypedArray.BytesPerElementOf(kind), -1);
        return new JsTypedArray(proto, kind, buffer, 0, (int)length, lengthTracking: false, realm);
    }

    /// <summary>§23.2.4.2 TypedArrayCreate + §23.2.4.3 ValidateTypedArray.</summary>
    private static JsTypedArray TypedArrayCreate(JsRealm realm, JsValue ctor, JsValue[] args, int? mustHaveLength, bool forWrite)
    {
        var result = AbstractOperations.ConstructInRealm(realm, ctor, args, newTarget: null);
        if (!result.IsObject || result.AsObject is not JsTypedArray ta)
        {
            throw new JsThrow(realm.NewTypeError("Constructor did not return a TypedArray"));
        }

        if (ta.IsOutOfBounds)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray is detached or out of bounds"));
        }

        // Immutable-ArrayBuffer proposal: a view created to be written into
        // must not be backed by an immutable buffer.
        if (forWrite && ta.Buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray is backed by an immutable ArrayBuffer"));
        }

        if (mustHaveLength is { } required && ta.Length < required)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray is too small"));
        }

        return ta;
    }

    /// <summary>Write during %TypedArray%.from/of — spec Set(…, throw=true), so a
    /// write refused by an immutable backing buffer is a TypeError.</summary>
    private static void SetCreated(JsRealm realm, JsTypedArray target, int index, JsValue value)
    {
        if (target.Buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("Cannot write into an immutable ArrayBuffer"));
        }

        target.SetIntegerIndexed(index, value, realm);
    }

    private static JsValue From(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!AbstractOperations.IsConstructor(thisV))
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.from requires a constructor receiver"));
        }

        var vm = realm.ActiveVm;
        var source = args.Length > 0 ? args[0] : JsValue.Undefined;
        var mapFn = args.Length > 1 ? args[1] : JsValue.Undefined;
        var thisArg = args.Length > 2 ? args[2] : JsValue.Undefined;
        if (!mapFn.IsUndefined && !AbstractOperations.IsCallable(mapFn))
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.from mapFn must be callable"));
        }

        var mapArgs = mapFn.IsUndefined ? null : ArrayCtor.ReusableArgs(mapFn, 2);
        var usingIterator = source.IsNullish
            ? JsValue.Undefined
            : AbstractOperations.GetMethod(vm, source, SymbolCtor.Iterator);
        if (!usingIterator.IsUndefined)
        {
            using var values = IteratorToList(realm, source, usingIterator);
            var target = TypedArrayCreate(realm, thisV, new[] { JsValue.Number(values.Count) }, values.Count, forWrite: true);
            for (var i = 0; i < values.Count; i++)
            {
                var v = values.Values[i];
                if (!mapFn.IsUndefined)
                {
                    v = ArrayCtor.CallMapFn(vm, mapFn, thisArg, mapArgs, v, i);
                }

                SetCreated(realm, target, i, v);
            }

            return JsValue.Object(target);
        }

        if (source.IsNullish)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.from source must be array-like"));
        }

        var arrayLike = AbstractOperations.ToObject(realm, source);
        var len = LengthOfArrayLike(realm, arrayLike);
        var result = TypedArrayCreate(realm, thisV, new[] { JsValue.Number(len) }, len, forWrite: true);
        for (var i = 0; i < len; i++)
        {
            var v = AbstractOperations.Get(vm, arrayLike, ArrayBufferCtor.IndexKey(i));
            if (!mapFn.IsUndefined)
            {
                v = ArrayCtor.CallMapFn(vm, mapFn, thisArg, mapArgs, v, i);
            }

            SetCreated(realm, result, i, v);
        }

        return JsValue.Object(result);
    }

    private static JsValue Of(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!AbstractOperations.IsConstructor(thisV))
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.of requires a constructor receiver"));
        }

        var target = TypedArrayCreate(realm, thisV, new[] { JsValue.Number(args.Length) }, args.Length, forWrite: true);
        for (var i = 0; i < args.Length; i++)
        {
            SetCreated(realm, target, i, args[i]);
        }

        return JsValue.Object(target);
    }

    private static void InstallSharedPrototype(JsRealm realm, JsObject proto)
    {
        ArrayBufferCtor.DefineMethod(realm, proto, "at", (thisV, args) => At(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "copyWithin", (thisV, args) => CopyWithin(realm, thisV, args), 2);
        ArrayBufferCtor.DefineMethod(realm, proto, "entries", (thisV, args) => Entries(realm, thisV), 0);
        ArrayBufferCtor.DefineMethod(realm, proto, "every", (thisV, args) => Every(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "fill", (thisV, args) => Fill(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "filter", (thisV, args) => Filter(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "find", (thisV, args) => Find(realm, thisV, args, last: false, indexOnly: false), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "findIndex", (thisV, args) => Find(realm, thisV, args, last: false, indexOnly: true), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "findLast", (thisV, args) => Find(realm, thisV, args, last: true, indexOnly: false), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "findLastIndex", (thisV, args) => Find(realm, thisV, args, last: true, indexOnly: true), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "forEach", (thisV, args) => ForEach(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "includes", (thisV, args) => Includes(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "indexOf", (thisV, args) => IndexOf(realm, thisV, args, last: false), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "join", (thisV, args) => Join(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "keys", (thisV, args) => Keys(realm, thisV), 0);
        ArrayBufferCtor.DefineMethod(realm, proto, "lastIndexOf", (thisV, args) => IndexOf(realm, thisV, args, last: true), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "map", (thisV, args) => Map(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "reduce", (thisV, args) => Reduce(realm, thisV, args, right: false), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "reduceRight", (thisV, args) => Reduce(realm, thisV, args, right: true), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "reverse", (thisV, args) => Reverse(realm, thisV), 0);
        ArrayBufferCtor.DefineMethod(realm, proto, "set", (thisV, args) => Set(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "slice", (thisV, args) => Slice(realm, thisV, args), 2);
        ArrayBufferCtor.DefineMethod(realm, proto, "some", (thisV, args) => Some(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "sort", (thisV, args) => Sort(realm, thisV, args), 1);
        ArrayBufferCtor.DefineMethod(realm, proto, "subarray", (thisV, args) => Subarray(realm, thisV, args), 2);
        ArrayBufferCtor.DefineMethod(realm, proto, "toLocaleString", (thisV, args) => TypedToLocaleString(realm, thisV, args), 0);
        ArrayBufferCtor.DefineMethod(realm, proto, "toReversed", (thisV, args) => ToReversed(realm, thisV), 0);
        ArrayBufferCtor.DefineMethod(realm, proto, "toSorted", (thisV, args) => ToSorted(realm, thisV, args), 1);
        // §23.2.3.33: the same function object as Array.prototype.toString.
        ArrayBufferCtor.DefineData(proto, "toString", realm.ArrayPrototype.Get("toString"), true, false, true);
        var valuesFn = IntrinsicHelpers.DefineMethod(realm, proto, "values", 0,
            (thisV, args) => Values(realm, thisV));
        ArrayBufferCtor.DefineMethod(realm, proto, "with", (thisV, args) => With(realm, thisV, args), 2);

        // §23.2.3.36 %TypedArray%.prototype[@@iterator] is the same function
        // object as %TypedArray%.prototype.values per spec.
        proto.DefineOwnProperty(SymbolCtor.Iterator,
            PropertyDescriptor.BuiltinMethod(JsValue.Object(valuesFn)));

        // §23.2.3.34 get %TypedArray%.prototype[@@toStringTag] — accessor
        // returning the receiver's [[TypedArrayName]] (Kind-derived name) or
        // undefined when the receiver isn't a TypedArray.
        var tagGetter = new JsNativeFunction(realm, "get [Symbol.toStringTag]", 0, (thisV, _) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsTypedArray ta)
            {
                return JsValue.String(ta.ConstructorName);
            }

            return JsValue.Undefined;
        }, isConstructor: false);
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Accessor(tagGetter, setter: null, enumerable: false, configurable: true));

        // §23.2.3.{1,2,3,18} buffer / byteLength / byteOffset / length accessors.
        DefineTaAccessor(realm, proto, "buffer", ta => JsValue.Object(ta.Buffer));
        DefineTaAccessor(realm, proto, "byteLength", ta => JsValue.Number(ta.ByteLength));
        DefineTaAccessor(realm, proto, "byteOffset", ta => JsValue.Number(ta.IsOutOfBounds ? 0 : ta.ByteOffset));
        DefineTaAccessor(realm, proto, "length", ta => JsValue.Number(ta.Length));
    }

    private static void DefineTaAccessor(JsRealm realm, JsObject proto, string name, Func<JsTypedArray, JsValue> getter)
    {
        var fn = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsTypedArray ta)
            {
                return getter(ta);
            }

            throw new JsThrow(realm.NewTypeError("TypedArray." + name + " called on incompatible receiver"));
        }, isConstructor: false);
        proto.DefineOwnProperty(name, PropertyDescriptor.Accessor(fn, setter: null, enumerable: false, configurable: true));
    }

    /// <summary>§23.2.4.1 TypedArraySpeciesCreate. A view that the caller
    /// writes into (<paramref name="forWrite"/>) must not be backed by an
    /// immutable buffer.</summary>
    private static JsTypedArray SpeciesCreate(JsRealm realm, JsTypedArray exemplar, JsValue[] args, bool forWrite)
    {
        var ctor = AbstractOperations.SpeciesConstructor(realm, exemplar, IntrinsicCtor(realm, exemplar.Kind));
        var result = TypedArrayCreate(realm, ctor, args, args.Length == 1 && args[0].IsNumber ? (int)args[0].AsNumber : null, forWrite);
        if (result.IsBigIntKind != exemplar.IsBigIntKind)
        {
            throw new JsThrow(realm.NewTypeError("@@species constructed a TypedArray with a different content type"));
        }

        return result;
    }

    /// <summary>§23.2.4.3 TypedArrayCreateSameType — ignores @@species.</summary>
    private static JsTypedArray CreateSameType(JsRealm realm, JsTypedArray exemplar, int length)
        => Allocate(realm, IntrinsicCtor(realm, exemplar.Kind).Get("prototype").AsObject, exemplar.Kind, length);

    private static JsObject IntrinsicCtor(JsRealm realm, JsTypedArrayKind kind)
        => realm.TypedArrayConstructors[(int)kind] ?? throw new InvalidOperationException("typed-array constructors are not installed");

    public static JsTypedArray CreateUint8Array(JsRealm realm, ReadOnlySpan<byte> bytes) => Create(realm, JsTypedArrayKind.Uint8, bytes);

    /// <summary>Transfers exclusive ownership of <paramref name="bytes"/> to a new Uint8Array.</summary>
    public static JsTypedArray CreateUint8ArrayFromOwnedBytes(JsRealm realm, byte[] bytes) =>
        CreateView(realm, JsTypedArrayKind.Uint8, ArrayBufferCtor.FromOwnedBytes(realm, bytes));

    /// <summary>A new typed array of <paramref name="kind"/> over a copy of
    /// <paramref name="bytes"/>, which hold whole elements in platform byte order.</summary>
    public static JsTypedArray Create(JsRealm realm, JsTypedArrayKind kind, ReadOnlySpan<byte> bytes)
    {
        return CreateView(realm, kind, ArrayBufferCtor.FromBytes(realm, bytes));
    }

    /// <summary>A new typed array of <paramref name="kind"/> over a new
    /// ArrayBuffer whose bytes are <paramref name="storage"/>, without copying.</summary>
    public static JsTypedArray Create(JsRealm realm, JsTypedArrayKind kind, IJsArrayBufferStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return CreateView(realm, kind, JsArrayBuffer.Wrap(realm.ArrayBufferPrototype, storage));
    }

    /// <summary>Restore the internal slots of a serialized view. The global
    /// constructor can have been replaced by script in the receiving realm.</summary>
    public static JsTypedArray CreateView(JsRealm realm, JsTypedArrayKind kind, JsArrayBuffer buffer,
        int byteOffset, int length, bool lengthTracking)
    {
        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("ArrayBuffer");
        return new JsTypedArray(IntrinsicCtor(realm, kind).Get("prototype").AsObject, kind, buffer,
            byteOffset, length, lengthTracking, realm);
    }

    private static JsTypedArray CreateView(JsRealm realm, JsTypedArrayKind kind, JsArrayBuffer buffer)
    {
        int length = buffer.ByteLength / JsTypedArray.BytesPerElementOf(kind);
        return new JsTypedArray(IntrinsicCtor(realm, kind).Get("prototype").AsObject, kind, buffer, 0, length, lengthTracking: false, realm);
    }

    /// <summary>§23.2.4.4 ValidateTypedArray with read access.</summary>
    private static JsTypedArray ThisTA(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsTypedArray ta)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray method called on incompatible receiver"));
        }

        ValidateBounds(realm, ta);
        return ta;
    }

    /// <summary>ValidateTypedArray with write access: the buffer must not be immutable.</summary>
    private static JsTypedArray ThisMutableTA(JsRealm realm, JsValue thisV)
    {
        var ta = ThisTA(realm, thisV);
        if (ta.Buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("Cannot write into a TypedArray backed by an immutable ArrayBuffer"));
        }

        return ta;
    }

    /// <summary>A detached buffer, or a fixed-length view left out of bounds by
    /// a shrink, is a TypeError.</summary>
    private static void ValidateBounds(JsRealm realm, JsTypedArray ta)
    {
        if (ta.IsOutOfBounds)
        {
            throw new JsThrow(realm.NewTypeError(ta.Buffer.IsDetached
                ? "Cannot perform operation on a detached ArrayBuffer"
                : "TypedArray is out of bounds on its resizable ArrayBuffer"));
        }
    }

    private static JsValue Arg(JsValue[] args, int i) => args.Length > i ? args[i] : JsValue.Undefined;

    /// <summary>Clamps a relative index (already ToIntegerOrInfinity) to [0, len].</summary>
    private static int Clamp(double relative, int len)
    {
        if (relative < 0)
        {
            return (int)Math.Max(len + relative, 0);
        }

        return (int)Math.Min(relative, len);
    }

    private static int RelativeIndex(JsRealm realm, JsValue v, int len, bool defaultEnd = false)
    {
        if (v.IsUndefined)
        {
            return defaultEnd ? len : 0;
        }

        return Clamp(AbstractOperations.ToIntegerOrInfinity(realm, v), len);
    }

    /// <summary>ToNumber or ToBigInt by the content type of <paramref name="ta"/>.</summary>
    private static JsValue ToElementValue(JsRealm realm, JsTypedArray ta, JsValue value)
    {
        if (ta.IsBigIntKind)
        {
            return JsValue.BigInt(AbstractOperations.ToBigInt(realm, value));
        }

        value = AbstractOperations.ToNumeric(realm, value);
        if (value.IsBigInt)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a BigInt value to a number"));
        }

        return value;
    }

    private static JsValue At(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var relative = AbstractOperations.ToIntegerOrInfinity(realm, Arg(args, 0));
        var k = relative >= 0 ? relative : len + relative;
        return k < 0 || k >= len ? JsValue.Undefined : ta.ElementOrUndefined(k);
    }

    private static JsValue Fill(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        // Immutable ArrayBuffer proposal — mutability is checked before any
        // argument is read.
        var ta = ThisMutableTA(realm, thisV);

        // §23.2.3.9 step 3 — the relative indices use the length at entry, even
        // when a coercion below resizes the buffer.
        var len = ta.Length;
        // Steps 4-5 — coerce the value once, before start and end are read.
        var value = ToElementValue(realm, ta, Arg(args, 0));
        var start = RelativeIndex(realm, Arg(args, 1), len);
        var end = RelativeIndex(realm, Arg(args, 2), len, defaultEnd: true);
        // Steps 12-14 — the coercions may have detached or shrunk the buffer:
        // re-validate, then clamp the end to the current length.
        ValidateBounds(realm, ta);
        end = Math.Min(end, ta.Length);
        if (start >= end)
        {
            return thisV;
        }

        if (ta.Buffer.IsShared)
        {
            // Another agent can overwrite an element between writes.
            for (var i = start; i < end; i++)
            {
                ta.SetElement(i, value, realm);
            }
            return thisV;
        }

        ta.SetElement(start, value, realm);
        var size = ta.BytesPerElement;
        var bytes = ta.Buffer.GetSpan(ta.ByteOffset + start * size, (end - start) * size);
        switch (size)
        {
            case 1: bytes.Fill(bytes[0]); break;
            case 2: FillElements<ushort>(bytes); break;
            case 4: FillElements<uint>(bytes); break;
            case 8: FillElements<ulong>(bytes); break;
        }
        return thisV;
    }

    private static void FillElements<T>(Span<byte> bytes) where T : unmanaged
    {
        var elements = MemoryMarshal.Cast<byte, T>(bytes);
        elements.Fill(elements[0]);
    }

    /// <summary>§23.2.3.6 %TypedArray%.prototype.copyWithin.</summary>
    private static JsValue CopyWithin(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisMutableTA(realm, thisV);
        var len = ta.Length;
        var to = RelativeIndex(realm, Arg(args, 0), len);
        var from = RelativeIndex(realm, Arg(args, 1), len);
        var final = RelativeIndex(realm, Arg(args, 2), len, defaultEnd: true);
        var count = Math.Min(final - from, len - to);
        if (count <= 0)
        {
            return thisV;
        }

        // The coercions may have shrunk the buffer: copy only what still fits.
        ValidateBounds(realm, ta);
        len = ta.Length;
        count = Math.Min(count, Math.Min(len - from, len - to));
        if (count > 0)
        {
            var size = ta.BytesPerElement;
            ta.Buffer.GetSpan(ta.ByteOffset + from * size, count * size)
                .CopyTo(ta.Buffer.GetSpan(ta.ByteOffset + to * size, count * size));
        }

        return thisV;
    }

    /// <summary>§23.2.3.26 %TypedArray%.prototype.set.</summary>
    private static JsValue Set(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsTypedArray target)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.prototype.set called on incompatible receiver"));
        }

        if (target.Buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("Cannot write into a TypedArray backed by an immutable ArrayBuffer"));
        }

        var source = Arg(args, 0);
        var targetOffset = AbstractOperations.ToIntegerOrInfinity(realm, Arg(args, 1));
        if (targetOffset < 0)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray.prototype.set offset must not be negative"));
        }

        if (source.IsObject && source.AsObject is JsTypedArray src)
        {
            SetFromTypedArray(realm, target, targetOffset, src);
        }
        else
        {
            SetFromArrayLike(realm, target, targetOffset, source);
        }

        return JsValue.Undefined;
    }

    /// <summary>§23.2.3.26.1 SetTypedArrayFromTypedArray.</summary>
    private static void SetFromTypedArray(JsRealm realm, JsTypedArray target, double targetOffset, JsTypedArray source)
    {
        ValidateBounds(realm, target);
        var targetLength = target.Length;
        ValidateBounds(realm, source);
        var srcLength = source.Length;
        if (double.IsPositiveInfinity(targetOffset) || srcLength + targetOffset > targetLength)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray.prototype.set out of range"));
        }

        if (target.IsBigIntKind != source.IsBigIntKind)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.prototype.set content type mismatch"));
        }

        CopyElements(source, target, srcLength, (int)targetOffset);
    }

    private static void CopyElements(JsTypedArray source, JsTypedArray target, int count, int offset)
    {
        var sourceSize = source.BytesPerElement;
        var targetSize = target.BytesPerElement;
        var input = source.Buffer.GetSpan(source.ByteOffset, count * sourceSize);
        var output = target.Buffer.GetSpan(target.ByteOffset + offset * targetSize, count * targetSize);
        if (target.Kind == source.Kind || source.IsBigIntKind)
        {
            // Both BigInt kinds store the same low 64 bits. Span.CopyTo also
            // handles overlap and preserves floating-point NaN payloads.
            input.CopyTo(output);
            return;
        }

        if (!input.Overlaps(output))
        {
            ConvertElements(source, target, input, output);
            return;
        }

        // A change of element width or representation can overwrite unread bytes.
        byte[]? rented = null;
        Span<byte> snapshot = input.Length <= 512 ? stackalloc byte[input.Length] : (rented = ArrayPool<byte>.Shared.Rent(input.Length)).AsSpan(0, input.Length);
        try
        {
            input.CopyTo(snapshot);
            ConvertElements(source, target, snapshot, output);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void ConvertElements(JsTypedArray source, JsTypedArray target, ReadOnlySpan<byte> input, Span<byte> output)
    {
        var sourceSize = source.BytesPerElement;
        var targetSize = target.BytesPerElement;
        while (!input.IsEmpty)
        {
            target.WriteNumber(output, source.ReadElement(input).AsNumber);
            input = input[sourceSize..];
            output = output[targetSize..];
        }
    }

    /// <summary>§23.2.3.26.2 SetTypedArrayFromArrayLike.</summary>
    private static void SetFromArrayLike(JsRealm realm, JsTypedArray target, double targetOffset, JsValue source)
    {
        ValidateBounds(realm, target);
        var targetLength = target.Length;
        var src = AbstractOperations.ToObject(realm, source);
        var srcLength = LengthOfArrayLike(realm, src);
        if (double.IsPositiveInfinity(targetOffset) || srcLength + targetOffset > targetLength)
        {
            throw new JsThrow(realm.NewRangeError("TypedArray.prototype.set out of range"));
        }

        var offset = (int)targetOffset;
        var vm = realm.ActiveVm;
        for (var k = 0; k < srcLength; k++)
        {
            var value = AbstractOperations.Get(vm, src, ArrayBufferCtor.IndexKey(k));
            target.SetIntegerIndexed(offset + k, value, realm);
        }
    }

    /// <summary>§23.2.3.27 %TypedArray%.prototype.slice.</summary>
    private static JsValue Slice(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var srcLength = ta.Length;
        var start = RelativeIndex(realm, Arg(args, 0), srcLength);
        var end = RelativeIndex(realm, Arg(args, 1), srcLength, defaultEnd: true);
        var count = Math.Max(end - start, 0);
        var result = SpeciesCreate(realm, ta, new[] { JsValue.Number(count) }, forWrite: true);
        if (count > 0)
        {
            ValidateBounds(realm, ta);
            end = Math.Min(end, ta.Length);
            // The original start can now lie beyond the backing buffer.
            if (start >= end)
            {
                return JsValue.Object(result);
            }

            if (ta.Kind == result.Kind)
            {
                var size = ta.BytesPerElement;
                var bytes = (end - start) * size;
                var input = ta.Buffer.GetSpan(ta.ByteOffset + start * size, bytes);
                var output = result.Buffer.GetSpan(result.ByteOffset, bytes);
                if (input.Overlaps(output, out var distance) && distance > 0)
                {
                    // Species can return a later view into the same buffer.
                    // Slice observes earlier writes as it reads forward.
                    for (var i = 0; i < input.Length; i++)
                    {
                        output[i] = input[i];
                    }
                }
                else
                {
                    input.CopyTo(output);
                }
            }
            else
            {
                for (var n = 0; start < end; start++, n++)
                {
                    result.SetElement(n, ta.ElementOrUndefined(start), realm);
                }
            }
        }

        return JsValue.Object(result);
    }

    /// <summary>§23.2.3.30 %TypedArray%.prototype.subarray.</summary>
    private static JsValue Subarray(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsTypedArray ta)
        {
            throw new JsThrow(realm.NewTypeError("TypedArray.prototype.subarray called on incompatible receiver"));
        }

        var srcLength = ta.IsOutOfBounds ? 0 : ta.Length;
        var start = RelativeIndex(realm, Arg(args, 0), srcLength);
        var beginByteOffset = ta.ByteOffset + start * ta.BytesPerElement;
        var endArg = Arg(args, 1);
        JsValue[] ctorArgs;
        if (ta.IsLengthTracking && endArg.IsUndefined)
        {
            ctorArgs = new[] { JsValue.Object(ta.Buffer), JsValue.Number(beginByteOffset) };
        }
        else
        {
            var end = RelativeIndex(realm, endArg, srcLength, defaultEnd: true);
            var newLength = Math.Max(end - start, 0);
            ctorArgs = new[] { JsValue.Object(ta.Buffer), JsValue.Number(beginByteOffset), JsValue.Number(newLength) };
        }

        return JsValue.Object(SpeciesCreate(realm, ta, ctorArgs, forWrite: false));
    }

    private static JsValue Reverse(JsRealm realm, JsValue thisV)
    {
        var ta = ThisMutableTA(realm, thisV);
        var bytes = ta.Buffer.GetSpan(ta.ByteOffset, ta.ByteLength);
        switch (ta.BytesPerElement)
        {
            case 1: bytes.Reverse(); break;
            case 2: MemoryMarshal.Cast<byte, ushort>(bytes).Reverse(); break;
            case 4: MemoryMarshal.Cast<byte, uint>(bytes).Reverse(); break;
            case 8: MemoryMarshal.Cast<byte, ulong>(bytes).Reverse(); break;
        }
        if (ta.Kind is JsTypedArrayKind.Float16 or JsTypedArrayKind.Float32)
        {
            // The middle element of an odd-length view is never read or written.
            var half = ta.Length / 2 * ta.BytesPerElement;
            QuietNaNs(ta.Kind, bytes[..half]);
            QuietNaNs(ta.Kind, bytes[^half..]);
        }
        return thisV;
    }

    private static JsValue ToReversed(JsRealm realm, JsValue thisV)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var result = CreateSameType(realm, ta, len);
        var size = ta.BytesPerElement;
        var source = ta.Buffer.GetSpan(ta.ByteOffset, len * size);
        var target = result.Buffer.GetSpan();
        switch (size)
        {
            case 1: CopyReversed<byte>(source, target); break;
            case 2: CopyReversed<ushort>(source, target); break;
            case 4: CopyReversed<uint>(source, target); break;
            case 8: CopyReversed<ulong>(source, target); break;
        }
        QuietNaNs(ta.Kind, target);
        return JsValue.Object(result);
    }

    private static void CopyReversed<T>(ReadOnlySpan<byte> input, Span<byte> output) where T : unmanaged
    {
        var source = MemoryMarshal.Cast<byte, T>(input);
        var target = MemoryMarshal.Cast<byte, T>(output);
        for (var i = 0; i < source.Length; i++)
        {
            target[i] = source[^(i + 1)];
        }
    }

    // Reading a half or single as an ECMAScript Number and storing it again
    // sets the quiet bit of a signaling NaN. Keep its sign and payload. Raw
    // byte operations (set, slice and copyWithin) skip this conversion.
    private static void QuietNaNs(JsTypedArrayKind kind, Span<byte> bytes)
    {
        if (kind == JsTypedArrayKind.Float16)
        {
            bytes = QuietNaNVectors<ushort>(bytes, 0x7fff, 0x7c00, 0x0200);
            while (!bytes.IsEmpty)
            {
                if ((BinaryPrimitives.ReadUInt16LittleEndian(bytes) & 0x7fff) > 0x7c00)
                {
                    bytes[1] |= 0x02;
                }
                bytes = bytes[2..];
            }
        }
        else if (kind == JsTypedArrayKind.Float32)
        {
            bytes = QuietNaNVectors<uint>(bytes, 0x7fffffff, 0x7f800000, 0x00400000);
            while (!bytes.IsEmpty)
            {
                if ((BinaryPrimitives.ReadUInt32LittleEndian(bytes) & 0x7fffffff) > 0x7f800000)
                {
                    bytes[2] |= 0x40;
                }
                bytes = bytes[4..];
            }
        }
    }

    private static Span<byte> QuietNaNVectors<T>(Span<byte> bytes, T magnitudeMask, T infinity, T quietBit)
        where T : unmanaged
    {
        if (!Vector.IsHardwareAccelerated || !BitConverter.IsLittleEndian)
        {
            return bytes;
        }

        var vectors = MemoryMarshal.Cast<byte, Vector<T>>(bytes);
        var magnitude = new Vector<T>(magnitudeMask);
        var limit = new Vector<T>(infinity);
        var quiet = new Vector<T>(quietBit);
        foreach (ref var bits in vectors)
        {
            var nan = Vector.GreaterThan(bits & magnitude, limit);
            if (nan != Vector<T>.Zero)
            {
                bits |= nan & quiet;
            }
        }

        return bytes[(vectors.Length * Vector<byte>.Count)..];
    }

    private static JsValue RequireComparator(JsRealm realm, JsValue[] args)
    {
        // §23.2.3.29 step 1 — checked before the receiver.
        var compare = Arg(args, 0);
        if (!compare.IsUndefined && !AbstractOperations.IsCallable(compare))
        {
            throw new JsThrow(realm.NewTypeError("The comparison function must be either a function or undefined"));
        }

        return compare;
    }

    private static JsValue Sort(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var compare = RequireComparator(realm, args);
        var ta = ThisMutableTA(realm, thisV);
        SortInto(realm, ta, ta, ta.Length, compare);
        return thisV;
    }

    private static JsValue ToSorted(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var compare = RequireComparator(realm, args);
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var result = CreateSameType(realm, ta, len);
        SortInto(realm, ta, result, len, compare);
        return JsValue.Object(result);
    }

    private static void SortInto(JsRealm realm, JsTypedArray source, JsTypedArray target, int length, JsValue compare)
    {
        if (length == 0)
        {
            return;
        }

        // The default order runs no script. Shared storage still needs a
        // snapshot so other agents cannot change values during comparisons.
        if (compare.IsUndefined && BitConverter.IsLittleEndian && !target.Buffer.IsShared)
        {
            var size = length * source.BytesPerElement;
            var bytes = target.Buffer.GetSpan(target.ByteOffset, size);
            if (source.BytesPerElement == 1 && length >= 1024)
            {
                SortByteValues(source.Buffer.GetSpan(source.ByteOffset, size), bytes, source.Kind == JsTypedArrayKind.Int8);
                return;
            }
            if (!ReferenceEquals(source, target))
            {
                source.Buffer.GetSpan(source.ByteOffset, size).CopyTo(bytes);
            }
            SortBytes(bytes, source.Kind);
            QuietNaNs(source.Kind, bytes);
            return;
        }

        // A comparator can resize or detach the source. Capture every value
        // before the first call and check each write after the last one.
        var items = ArrayPool<JsValue>.Shared.Rent(length);
        try
        {
            for (var i = 0; i < length; i++)
            {
                items[i] = source.GetElement(i);
            }

            var scratch = ArrayPool<JsValue>.Shared.Rent(length / 2);
            try
            {
                MergeSort(realm, items.AsSpan(0, length), scratch, compare);
            }
            finally
            {
                ArrayPool<JsValue>.Shared.Return(scratch, clearArray: true);
            }

            for (var i = 0; i < length; i++)
            {
                target.SetElement(i, items[i], realm);
            }
        }
        finally
        {
            ArrayPool<JsValue>.Shared.Return(items, clearArray: true);
        }
    }

    // The 256 buckets have a fixed cost. Small views use Span.Sort instead.
    private static void SortByteValues(ReadOnlySpan<byte> source, Span<byte> destination, bool signed)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        foreach (var value in source)
        {
            counts[value]++;
        }

        var signBit = signed ? 0x80 : 0;
        for (var i = 0; i < counts.Length; i++)
        {
            var value = i ^ signBit;
            var count = counts[value];
            destination[..count].Fill((byte)value);
            destination = destination[count..];
        }
    }

    private static void SortBytes(Span<byte> bytes, JsTypedArrayKind kind)
    {
        switch (kind)
        {
            case JsTypedArrayKind.Int8: MemoryMarshal.Cast<byte, sbyte>(bytes).Sort(); break;
            case JsTypedArrayKind.Uint8:
            case JsTypedArrayKind.Uint8Clamped: bytes.Sort(); break;
            case JsTypedArrayKind.Int16: MemoryMarshal.Cast<byte, short>(bytes).Sort(); break;
            case JsTypedArrayKind.Uint16: MemoryMarshal.Cast<byte, ushort>(bytes).Sort(); break;
            case JsTypedArrayKind.Int32: MemoryMarshal.Cast<byte, int>(bytes).Sort(); break;
            case JsTypedArrayKind.Uint32: MemoryMarshal.Cast<byte, uint>(bytes).Sort(); break;
            case JsTypedArrayKind.BigInt64: MemoryMarshal.Cast<byte, long>(bytes).Sort(); break;
            case JsTypedArrayKind.BigUint64: MemoryMarshal.Cast<byte, ulong>(bytes).Sort(); break;
            case JsTypedArrayKind.Float16:
                MemoryMarshal.Cast<byte, Half>(bytes).Sort(static (a, b) => CompareNumbers((double)a, (double)b));
                break;
            case JsTypedArrayKind.Float32:
                MemoryMarshal.Cast<byte, float>(bytes).Sort(static (a, b) => CompareNumbers(a, b));
                break;
            case JsTypedArrayKind.Float64:
                MemoryMarshal.Cast<byte, double>(bytes).Sort(CompareNumbers);
                break;
        }
    }

    /// <summary>§23.2.4.7 Stable sort. Only the left run needs scratch space.</summary>
    private static void MergeSort(JsRealm realm, Span<JsValue> items, Span<JsValue> scratch, JsValue compare)
    {
        if (items.Length < 2)
        {
            return;
        }

        var mid = items.Length / 2;
        MergeSort(realm, items[..mid], scratch, compare);
        MergeSort(realm, items[mid..], scratch, compare);
        items[..mid].CopyTo(scratch);
        int left = 0, right = mid, next = 0;
        while (left < mid && right < items.Length)
        {
            items[next++] = CompareElements(realm, items[right], scratch[left], compare) < 0
                ? items[right++] : scratch[left++];
        }

        scratch[left..mid].CopyTo(items[next..]);
    }

    private static double CompareElements(JsRealm realm, JsValue x, JsValue y, JsValue compare)
    {
        if (compare.IsUndefined)
        {
            return x.IsBigInt ? x.AsBigInt.CompareTo(y.AsBigInt) : CompareNumbers(x.AsNumber, y.AsNumber);
        }

        var args = JsVm.RentArgs(2);
        try
        {
            args[0] = x;
            args[1] = y;
            var v = AbstractOperations.ToNumber(realm, AbstractOperations.Call(realm.ActiveVm, compare, JsValue.Undefined, args));
            return double.IsNaN(v) ? 0 : v;
        }
        finally
        {
            JsVm.ReturnArgs(args);
        }
    }

    /// <summary>NaN sorts last and -0 before +0.</summary>
    private static int CompareNumbers(double a, double b)
    {
        if (double.IsNaN(a))
        {
            return double.IsNaN(b) ? 0 : 1;
        }

        if (double.IsNaN(b))
        {
            return -1;
        }

        if (a == 0 && b == 0)
        {
            return (double.IsNegative(a) ? 0 : 1) - (double.IsNegative(b) ? 0 : 1);
        }

        return a.CompareTo(b);
    }

    private static JsValue Map(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        var result = SpeciesCreate(realm, ta, new[] { JsValue.Number(len) }, forWrite: true);
        for (var k = 0; k < len; k++)
        {
            var mapped = ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, ta.ElementOrUndefined(k), k, ta);
            result.SetElement(k, mapped, realm);
        }

        return JsValue.Object(result);
    }

    private static JsValue Filter(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        using var kept = new JsValueBuffer();
        for (var k = 0; k < len; k++)
        {
            var v = ta.ElementOrUndefined(k);
            if (JsValue.ToBoolean(ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, v, k, ta)))
            {
                kept.Add(v);
            }
        }

        var result = SpeciesCreate(realm, ta, new[] { JsValue.Number(kept.Count) }, forWrite: true);
        for (var n = 0; n < kept.Count; n++)
        {
            result.SetElement(n, kept.Values[n], realm);
        }

        return JsValue.Object(result);
    }

    private static JsValue ForEach(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        for (var k = 0; k < len; k++)
        {
            ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, ta.ElementOrUndefined(k), k, ta);
        }

        return JsValue.Undefined;
    }

    private static JsValue Every(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        for (var k = 0; k < len; k++)
        {
            if (!JsValue.ToBoolean(ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, ta.ElementOrUndefined(k), k, ta)))
            {
                return JsValue.False;
            }
        }

        return JsValue.True;
    }

    private static JsValue Some(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        for (var k = 0; k < len; k++)
        {
            if (JsValue.ToBoolean(ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, ta.ElementOrUndefined(k), k, ta)))
            {
                return JsValue.True;
            }
        }

        return JsValue.False;
    }

    private static JsValue Find(JsRealm realm, JsValue thisV, JsValue[] args, bool last, bool indexOnly)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        var thisArg = Arg(args, 1);
        var reuse = ArrayCtor.ReusableArgs(cb, 3);
        for (var step = 0; step < len; step++)
        {
            var k = last ? len - 1 - step : step;
            var v = ta.ElementOrUndefined(k);
            if (JsValue.ToBoolean(ArrayCtor.CallElementCallback(realm, cb, thisArg, reuse, v, k, ta)))
            {
                return indexOnly ? JsValue.Number(k) : v;
            }
        }

        return indexOnly ? JsValue.Number(-1) : JsValue.Undefined;
    }

    private static JsValue Reduce(JsRealm realm, JsValue thisV, JsValue[] args, bool right)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var cb = RequireCallback(realm, args);
        if (len == 0 && args.Length < 2)
        {
            throw new JsThrow(realm.NewTypeError("Reduce of empty TypedArray with no initial value"));
        }

        var step = right ? -1 : 1;
        var k = right ? len - 1 : 0;
        JsValue acc;
        if (args.Length > 1)
        {
            acc = args[1];
        }
        else
        {
            acc = ta.ElementOrUndefined(k);
            k += step;
        }

        var reuse = ArrayCtor.ReusableArgs(cb, 4);
        for (; right ? k >= 0 : k < len; k += step)
        {
            var callArgs = reuse ?? new JsValue[4];
            callArgs[0] = acc;
            callArgs[1] = ta.ElementOrUndefined(k);
            callArgs[2] = JsValue.Number(k);
            callArgs[3] = thisV;
            acc = AbstractOperations.Call(realm.ActiveVm, cb, JsValue.Undefined, callArgs);
        }

        return acc;
    }

    /// <summary>§23.2.3.16 %TypedArray%.prototype.includes.</summary>
    private static JsValue Includes(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        if (len == 0)
        {
            return JsValue.False;
        }

        var search = Arg(args, 0);
        var from = RelativeIndex(realm, Arg(args, 1), len);
        // Coercing fromIndex can shrink or detach the view. Includes reads
        // missing elements as undefined, while indexOf skips them.
        var end = Math.Min(ta.Length, len);
        if (search.IsUndefined)
        {
            return JsValue.Boolean(from < len && end < len);
        }

        return JsValue.Boolean(FindElement(ta, search, from, end, last: false) >= 0);
    }

    /// <summary>§23.2.3.17 indexOf and §23.2.3.20 lastIndexOf.</summary>
    private static JsValue IndexOf(JsRealm realm, JsValue thisV, JsValue[] args, bool last)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        if (len == 0)
        {
            return JsValue.Number(-1);
        }

        var search = Arg(args, 0);
        var start = 0;
        var end = len;
        if (last)
        {
            var n = args.Length > 1 ? AbstractOperations.ToIntegerOrInfinity(realm, args[1]) : len - 1;
            end = n >= 0 ? (int)Math.Min(n + 1, len) : (int)Math.Max(len + n + 1, 0);
        }
        else
        {
            start = RelativeIndex(realm, Arg(args, 1), len);
        }

        if (search.IsNumber && double.IsNaN(search.AsNumber))
        {
            return JsValue.Number(-1);
        }
        return JsValue.Number(FindElement(ta, search, start, Math.Min(end, ta.Length), last));
    }

    private static int FindElement(JsTypedArray ta, JsValue value, int start, int end, bool last)
    {
        if (start >= end || (ta.IsBigIntKind ? !value.IsBigInt : !value.IsNumber))
        {
            return -1;
        }

        if (!BitConverter.IsLittleEndian)
        {
            for (var i = last ? end - 1 : start; i >= start && i < end; i += last ? -1 : 1)
            {
                if (AbstractOperations.SameValueZero(ta.GetElement(i), value))
                {
                    return i;
                }
            }
            return -1;
        }

        var size = ta.BytesPerElement;
        var bytes = ta.Buffer.GetSpan(ta.ByteOffset + start * size, (end - start) * size);
        int found;
        if (ta.IsBigIntKind)
        {
            var n = value.AsBigInt;
            if (ta.Kind == JsTypedArrayKind.BigInt64)
            {
                found = n < long.MinValue || n > long.MaxValue ? -1 : FindValue(bytes, (long)n, last);
            }
            else
            {
                found = n < 0 || n > ulong.MaxValue ? -1 : FindValue(bytes, (ulong)n, last);
            }
        }
        else
        {
            var n = value.AsNumber;
            found = ta.Kind switch
            {
                JsTypedArrayKind.Int8 => FindNumber<sbyte>(bytes, n, last),
                JsTypedArrayKind.Uint8 or JsTypedArrayKind.Uint8Clamped => FindNumber<byte>(bytes, n, last),
                JsTypedArrayKind.Int16 => FindNumber<short>(bytes, n, last),
                JsTypedArrayKind.Uint16 => FindNumber<ushort>(bytes, n, last),
                JsTypedArrayKind.Int32 => FindNumber<int>(bytes, n, last),
                JsTypedArrayKind.Uint32 => FindNumber<uint>(bytes, n, last),
                JsTypedArrayKind.Float16 => FindNumber<Half>(bytes, n, last),
                JsTypedArrayKind.Float32 => FindNumber<float>(bytes, n, last),
                JsTypedArrayKind.Float64 => FindValue(bytes, n, last),
                _ => -1,
            };
        }
        return found < 0 ? -1 : start + found;
    }

    private static int FindNumber<T>(ReadOnlySpan<byte> bytes, double number, bool last) where T : unmanaged, INumberBase<T>
    {
        // Equality never rounds a search key to the element type. Double.Equals
        // also treats NaN as equal for includes.
        var key = T.CreateTruncating(number);
        return double.CreateTruncating(key).Equals(number) ? FindValue(bytes, key, last) : -1;
    }

    private static int FindValue<T>(ReadOnlySpan<byte> bytes, T key, bool last) where T : unmanaged, IEquatable<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(bytes);
        return last ? values.LastIndexOf(key) : values.IndexOf(key);
    }

    /// <summary>§23.2.3.32 %TypedArray%.prototype.toLocaleString (ECMA-402 §19.5.1).</summary>
    private static JsValue TypedToLocaleString(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var vm = realm.ActiveVm;
        var forwarded = new[] { Arg(args, 0), Arg(args, 1) };
        var sb = new System.Text.StringBuilder(16);
        var len = ta.Length;
        for (var k = 0; k < len; k++)
        {
            if (k > 0)
            {
                sb.Append(',');
            }

            var element = ta.ElementOrUndefined(k);
            if (element.IsNullish)
            {
                continue;
            }

            var fn = AbstractOperations.Get(vm, AbstractOperations.ToObject(realm, element), "toLocaleString");
            if (!AbstractOperations.IsCallable(fn))
            {
                throw new JsThrow(realm.NewTypeError("element toLocaleString is not callable"));
            }

            sb.Append(AbstractOperations.ToStringJs(vm, AbstractOperations.Call(vm, fn, element, forwarded)));
        }

        return JsValue.String(sb.ToString());
    }

    /// <summary>§23.2.3.18 %TypedArray%.prototype.join.</summary>
    private static JsValue Join(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var separator = Arg(args, 0);
        var sep = separator.IsUndefined ? "," : AbstractOperations.ToStringJs(realm.ActiveVm, separator);
        var sb = new System.Text.StringBuilder();
        for (var k = 0; k < len; k++)
        {
            if (k > 0)
            {
                sb.Append(sep);
            }

            var element = ta.ElementOrUndefined(k);
            if (!element.IsUndefined)
            {
                sb.Append(JsValue.ToStringValue(element));
            }
        }

        return JsValue.String(sb.ToString());
    }

    /// <summary>§23.2.3.36 %TypedArray%.prototype.with.</summary>
    private static JsValue With(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var ta = ThisTA(realm, thisV);
        var len = ta.Length;
        var relative = AbstractOperations.ToIntegerOrInfinity(realm, Arg(args, 0));
        var actual = relative >= 0 ? relative : len + relative;
        var value = ToElementValue(realm, ta, Arg(args, 1));
        if (!ta.IsValidIndex(actual))
        {
            throw new JsThrow(realm.NewRangeError("TypedArray.prototype.with index out of range"));
        }

        var result = CreateSameType(realm, ta, len);
        // Converting index or value may have changed a length-tracking view.
        var available = Math.Min(ta.Length, len);
        var size = ta.BytesPerElement;
        var copied = result.Buffer.GetSpan(0, available * size);
        ta.Buffer.GetSpan(ta.ByteOffset, copied.Length).CopyTo(copied);
        QuietNaNs(ta.Kind, copied);
        if (actual < len)
        {
            result.SetElement((int)actual, value, realm);
        }
        for (var k = available; k < len; k++)
        {
            result.SetElement(k, JsValue.Undefined, realm);
        }

        return JsValue.Object(result);
    }

    // §23.2.3.{19,36,7} keys / values / entries return a real Array Iterator
    // (%ArrayIteratorPrototype%) over the typed array, so the result has a
    // working `next` and is itself iterable — required for `for…of`, spread,
    // and destructuring to consume a typed array (the @@iterator alias of
    // `values`). ThisTA validates the receiver is a TypedArray first.
    private static JsValue Keys(JsRealm realm, JsValue thisV)
    {
        var ta = ThisTA(realm, thisV);
        return IteratorIntrinsics.CreateArrayIterator(realm, JsValue.Object(ta), ArrayIteratorKind.Key);
    }

    private static JsValue Values(JsRealm realm, JsValue thisV)
    {
        var ta = ThisTA(realm, thisV);
        return IteratorIntrinsics.CreateArrayIterator(realm, JsValue.Object(ta), ArrayIteratorKind.Value);
    }

    private static JsValue Entries(JsRealm realm, JsValue thisV)
    {
        var ta = ThisTA(realm, thisV);
        return IteratorIntrinsics.CreateArrayIterator(realm, JsValue.Object(ta), ArrayIteratorKind.KeyAndValue);
    }

    private static JsValue RequireCallback(JsRealm realm, JsValue[] args)
    {
        var cb = args.Length > 0 ? args[0] : JsValue.Undefined;
        if (!AbstractOperations.IsCallable(cb))
        {
            throw new JsThrow(realm.NewTypeError("callback must be callable"));
        }

        return cb;
    }
}
