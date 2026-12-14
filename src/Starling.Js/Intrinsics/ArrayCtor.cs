using System.Buffers;
using System.Globalization;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §23.1 The Array constructor and §23.1.3 Array.prototype. Backed by the
/// dense <see cref="JsArray"/> exotic object.
/// </summary>
/// <remarks>
/// <para>All prototype methods are generic: lengths are §7.1.20 LengthOfArrayLike
/// values (up to 2^53-1, held in <c>long</c>), element traffic goes through
/// HasProperty-gated reads / throwing writes and deletes, and fresh results
/// come from §7.3.22 ArraySpeciesCreate. The <see cref="JsArray"/> dense fast
/// paths (<c>TryGetDense</c>/<c>TrySetDense</c>) keep the common case
/// allocation-free.</para>
/// </remarks>
public static class ArrayCtor
{
    private const long MaxSafeLength = 9007199254740991; // 2^53 - 1
    private const long MaxArrayLength = 4294967295;      // 2^32 - 1

    [ThreadStatic] private static HashSet<JsObject>? s_joinStack;

    /// <summary>The arrays whose join or toLocaleString is running on this thread.</summary>
    internal static HashSet<JsObject>? JoinStack
    {
        get => s_joinStack;
        set => s_joinStack = value;
    }

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.ArrayPrototype;

        // -------- Constructor (callable + constructible). §23.1.1.1. Array may
        // be called as a function or constructed; when derived via
        // `class X extends Array {}`, super() threads X as new.target so the
        // result is X-prototyped (a real exotic Array with the right chain).
        var ctor = new JsNativeFunction(realm, "Array", length: 1,
            (newTarget, args) =>
            {
                var arr = ConstructArray(realm, args);
                var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, static r => r.ArrayPrototype);
                if (!ReferenceEquals(instProto, proto))
                {
                    arr.SetPrototypeOf(instProto);
                }

                return JsValue.Object(arr);
            },
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));

        // -------- Statics
        IntrinsicHelpers.DefineMethod(realm, ctor, "isArray", 1, (_, args) =>
            JsValue.Boolean(args.Length > 0 && JsArray.IsArray(args[0], realm)));
        IntrinsicHelpers.DefineMethod(realm, ctor, "of", 0, (thisV, args) => Of(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, ctor, "from", 1, (thisV, args) => From(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, ctor, "fromAsync", 1, (thisV, args) => FromAsync(realm, thisV, args));

        // Bulk-install constructor + every string-keyed prototype method by
        // adopting one precomputed shape. Order (and thus getOwnPropertyNames
        // order) is unchanged: constructor, mutating methods, non-mutating
        // methods, ES2023 immutable methods, then the iterator trio
        // (values/keys/entries). All are string-keyed builtin data properties, so
        // the result is byte-identical to the prior sequential DefineMethod chain.
        var speciesGetter = new JsNativeFunction(realm, "get [Symbol.species]", 0,
            (thisV, _) => thisV, isConstructor: false);
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(speciesGetter, null, enumerable: false, configurable: true));

        IntrinsicHelpers.BulkInstallBuiltins(realm, proto, new[]
        {
            new IntrinsicHelpers.BulkMember("constructor", 0, null, JsValue.Object(ctor)),
            new IntrinsicHelpers.BulkMember("push", 1, (thisV, args) => Push(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("pop", 0, (thisV, _) => Pop(realm, thisV)),
            new IntrinsicHelpers.BulkMember("shift", 0, (thisV, _) => Shift(realm, thisV)),
            new IntrinsicHelpers.BulkMember("unshift", 1, (thisV, args) => Unshift(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("splice", 2, (thisV, args) => Splice(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("reverse", 0, (thisV, _) => Reverse(realm, thisV)),
            new IntrinsicHelpers.BulkMember("sort", 1, (thisV, args) => Sort(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("fill", 1, (thisV, args) => Fill(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("copyWithin", 2, (thisV, args) => CopyWithin(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("concat", 1, (thisV, args) => Concat(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("slice", 2, (thisV, args) => Slice(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("join", 1, (thisV, args) => Join(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("toString", 0, (thisV, _) => ToString(realm, thisV)),
            new IntrinsicHelpers.BulkMember("toLocaleString", 0, (thisV, args) => ToLocaleString(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("indexOf", 1, (thisV, args) => IndexOf(realm, thisV, args, fromEnd: false)),
            new IntrinsicHelpers.BulkMember("lastIndexOf", 1, (thisV, args) => IndexOf(realm, thisV, args, fromEnd: true)),
            new IntrinsicHelpers.BulkMember("includes", 1, (thisV, args) => Includes(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("at", 1, (thisV, args) => At(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("forEach", 1, (thisV, args) => ForEach(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("map", 1, (thisV, args) => Map(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("filter", 1, (thisV, args) => Filter(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("reduce", 1, (thisV, args) => Reduce(realm, thisV, args, fromRight: false)),
            new IntrinsicHelpers.BulkMember("reduceRight", 1, (thisV, args) => Reduce(realm, thisV, args, fromRight: true)),
            new IntrinsicHelpers.BulkMember("every", 1, (thisV, args) => Every(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("some", 1, (thisV, args) => Some(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("find", 1, (thisV, args) => Find(realm, thisV, args, fromEnd: false, indexOnly: false)),
            new IntrinsicHelpers.BulkMember("findIndex", 1, (thisV, args) => Find(realm, thisV, args, fromEnd: false, indexOnly: true)),
            new IntrinsicHelpers.BulkMember("findLast", 1, (thisV, args) => Find(realm, thisV, args, fromEnd: true, indexOnly: false)),
            new IntrinsicHelpers.BulkMember("findLastIndex", 1, (thisV, args) => Find(realm, thisV, args, fromEnd: true, indexOnly: true)),
            new IntrinsicHelpers.BulkMember("flat", 0, (thisV, args) => Flat(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("flatMap", 1, (thisV, args) => FlatMap(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("toReversed", 0, (thisV, _) => ToReversed(realm, thisV)),
            new IntrinsicHelpers.BulkMember("toSorted", 1, (thisV, args) => ToSorted(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("toSpliced", 2, (thisV, args) => ToSpliced(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("with", 2, (thisV, args) => With(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("values", 0, (thisV, _) => IteratorIntrinsics.CreateArrayIterator(realm, thisV, ArrayIteratorKind.Value)),
            new IntrinsicHelpers.BulkMember("keys", 0, (thisV, _) => IteratorIntrinsics.CreateArrayIterator(realm, thisV, ArrayIteratorKind.Key)),
            new IntrinsicHelpers.BulkMember("entries", 0, (thisV, _) => IteratorIntrinsics.CreateArrayIterator(realm, thisV, ArrayIteratorKind.KeyAndValue)),
        });
        // §23.1.3.36 Array.prototype[@@iterator] is the SAME function object as
        // Array.prototype.values per spec. Symbol-keyed — install via the
        // dictionary path AFTER the string-method shape is adopted.
        var values = proto.Get("values");
        proto.DefineOwnProperty(SymbolCtor.Iterator,
            PropertyDescriptor.BuiltinMethod(values));
        ((JsArray)proto).SetIntrinsicValues(values.AsObject);

        // §23.1.3.38 Array.prototype[@@unscopables] — an ordinary null-proto
        // object marking the post-ES6 additions invisible to `with` blocks.
        var unscopables = new JsObject((JsObject?)null);
        foreach (var name in new[]
        {
            "at", "copyWithin", "entries", "fill", "find", "findIndex",
            "findLast", "findLastIndex", "flat", "flatMap", "includes",
            "keys", "toReversed", "toSorted", "toSpliced", "values",
        })
        {
            unscopables.DefineOwnProperty(name,
                PropertyDescriptor.Data(JsValue.True, writable: true, enumerable: true, configurable: true));
        }

        proto.DefineOwnProperty(SymbolCtor.Unscopables,
            PropertyDescriptor.Data(JsValue.Object(unscopables), writable: false, enumerable: false, configurable: true));

        realm.ArrayConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("Array",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    // ============================================================
    //                   Constructor helper
    // ============================================================
    private static JsArray ConstructArray(JsRealm realm, JsValue[] args)
    {
        if (args.Length == 1 && args[0].IsNumber)
        {
            var n = args[0].AsNumber;
            var len = (uint)n;
            if (n != len || double.IsNaN(n) || double.IsInfinity(n))
            {
                throw new JsThrow(realm.NewRangeError("Invalid array length"));
            }

            var arr = new JsArray(realm);
            var lengthDesc = PropertyDescriptor.Data(JsValue.Number(len), writable: true, enumerable: false, configurable: false);
            arr.DefineOwnProperty("length", lengthDesc);
            return arr;
        }
        return new JsArray(realm, args);
    }

    // ============================================================
    //                       Helpers
    // ============================================================

    /// <summary>Coerce <c>this</c> into an array-like host object. Falls back
    /// to ToObject so generic prototype methods can be called on plain objects
    /// (the spec convention — every Array.prototype method works on any
    /// <c>{ length, 0, 1, ... }</c> shape).</summary>
    private static JsObject ThisObject(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsNullish)
        {
            throw new JsThrow(realm.NewTypeError("Array.prototype method called on null or undefined"));
        }

        return thisV.IsObject ? thisV.AsObject : AbstractOperations.ToObject(realm, thisV);
    }

    /// <summary>§7.1.20 LengthOfArrayLike — 0 … 2^53-1.</summary>
    private static long ToLength(JsRealm realm, JsObject obj)
    {
        // An array's length is an own data property: reading it runs no code.
        if (obj is JsArray array)
        {
            return array.LengthLong;
        }

        var vm = realm.ActiveVm;
        var v = AbstractOperations.Get(vm, obj, "length");
        var prim = AbstractOperations.ToPrimitive(vm, v, "number");
        if (prim.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a number"));
        }

        var n = prim.IsBigInt
            ? throw new JsThrow(realm.NewTypeError("Cannot convert a BigInt to array length"))
            : JsValue.ToNumber(prim);
        if (double.IsNaN(n) || n <= 0)
        {
            return 0;
        }

        var t = Math.Truncate(n);
        return t >= MaxSafeLength ? MaxSafeLength : (long)t;
    }

    /// <summary>§7.1.5 ToIntegerOrInfinity — keeps ±∞, so relative-index
    /// clamping can distinguish them.</summary>
    private static double ToIntegerOrInfinity(JsRealm realm, JsValue v)
    {
        var prim = AbstractOperations.ToPrimitive(realm.ActiveVm, v, "number");
        if (prim.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a number"));
        }

        if (prim.IsBigInt)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a BigInt value to a number"));
        }

        var n = JsValue.ToNumber(prim);
        if (double.IsNaN(n))
        {
            return 0;
        }

        return double.IsInfinity(n) ? n : Math.Truncate(n);
    }

    /// <summary>The shared start/end clamp: negative counts back from
    /// <paramref name="len"/>, both directions saturate to [0, len].</summary>
    private static long ClampRelative(double relative, long len)
    {
        if (relative < 0)
        {
            var r = len + relative;
            return r < 0 ? 0 : (long)r;
        }

        return relative > len ? len : (long)relative;
    }

    private static string IndexKey(long i) => i.ToString(CultureInfo.InvariantCulture);

    /// <summary>VM-aware [[Get]] for an index — getters on array-likes fire.</summary>
    private static JsValue GetElement(JsRealm realm, JsObject obj, long i)
    {
        if (obj is JsArray ja && ja.TryGetDense(i, out var fast))
        {
            return fast;
        }

        return AbstractOperations.Get(realm.ActiveVm, obj, IndexKey(i));
    }

    /// <summary>The §23.1.3 iteration protocol read: HasProperty(O, k) first
    /// (a HOLE that the prototype chain fills IS visited; a true hole is
    /// skipped), then a VM-aware [[Get]] so accessors fire. Returns false for
    /// a skipped hole.</summary>
    private static bool TryGetElement(JsRealm realm, JsObject obj, long i, out JsValue v)
    {
        if (obj is JsArray ja && ja.TryGetDense(i, out v))
        {
            return true;
        }

        var key = IndexKey(i);
        if (!obj.Has(key))
        {
            v = JsValue.Undefined;
            return false;
        }

        v = AbstractOperations.Get(realm.ActiveVm, obj, key);
        return true;
    }

    /// <summary>§7.3.4 Set(O, P, V, true) — a rejected write is a TypeError.
    /// Only in-range dense overwrites bypass the generic path: an APPEND is a
    /// prototype-chain-observable [[Set]] (a setter at that index fires).</summary>
    private static void SetElementThrow(JsRealm realm, JsObject obj, long i, JsValue v)
    {
        if (obj is JsArray ja && ja.TryOverwriteDense(i, v))
        {
            return;
        }

        if (!AbstractOperations.Set(realm.ActiveVm, obj, IndexKey(i), v))
        {
            throw new JsThrow(realm.NewTypeError($"Cannot assign to read only property '{i}'"));
        }
    }

    private static void SetLengthThrow(JsRealm realm, JsObject obj, long len)
    {
        if (obj is JsArray array && array.TrySetLength(len))
        {
            return;
        }

        if (!AbstractOperations.Set(realm.ActiveVm, obj, "length", JsValue.Number(len)))
        {
            throw new JsThrow(realm.NewTypeError("Cannot assign to read only property 'length'"));
        }
    }

    /// <summary>§7.3.10 DeletePropertyOrThrow.</summary>
    private static void DeleteThrow(JsRealm realm, JsObject obj, long i)
    {
        if (!obj.Delete(IndexKey(i)))
        {
            throw new JsThrow(realm.NewTypeError($"Cannot delete property '{i}'"));
        }
    }

    /// <summary>§7.3.7 CreateDataPropertyOrThrow for an index key.</summary>
    private static void CreateIndexPropertyThrow(JsRealm realm, JsObject target, long index, JsValue value)
    {
        if (target is JsArray fast && fast.TrySetDense(index, value))
        {
            return;
        }

        if (!target.DefineOwnProperty(IndexKey(index),
                PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true)))
        {
            throw new JsThrow(realm.NewTypeError($"Cannot define property '{index}'"));
        }
    }

    /// <summary>§10.4.2.2 ArrayCreate — RangeError above 2^32-1; the length is
    /// virtual (no slot materialization).</summary>
    private static JsArray ArrayCreate(JsRealm realm, long length)
    {
        if (length > MaxArrayLength)
        {
            throw new JsThrow(realm.NewRangeError("Invalid array length"));
        }

        var arr = new JsArray(realm);
        if (length > 0)
        {
            arr.DefineOwnProperty("length",
                PropertyDescriptor.Data(JsValue.Number(length), writable: true, enumerable: false, configurable: false));
        }

        return arr;
    }

    // ============================================================
    //                       Statics: from / of
    // ============================================================

    private static JsValue From(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var vm = realm.ActiveVm;
        var items = args.Length > 0 ? args[0] : JsValue.Undefined;
        var mapFn = args.Length > 1 ? args[1] : JsValue.Undefined;
        var thisArg = args.Length > 2 ? args[2] : JsValue.Undefined;
        var mapping = !mapFn.IsUndefined;
        if (mapping && !AbstractOperations.IsCallable(mapFn))
        {
            throw new JsThrow(realm.NewTypeError("Array.from: map fn must be callable"));
        }

        var mapArgs = mapping ? ReusableArgs(mapFn, 2) : null;
        var usingIterator = AbstractOperations.GetMethod(vm, items, SymbolCtor.Iterator);
        if (!usingIterator.IsUndefined)
        {
            var target = AbstractOperations.IsConstructor(thisV)
                ? ConstructTarget(realm, thisV, Array.Empty<JsValue>())
                : ArrayCreate(realm, 0);
            var iterator = AbstractOperations.Call(vm, usingIterator, items, Array.Empty<JsValue>());
            if (!iterator.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Result of the Symbol.iterator method is not an object"));
            }

            var next = AbstractOperations.Get(vm, iterator.AsObject, "next");
            var record = new IteratorRecord(iterator, next, false);
            long k = 0;
            while (true)
            {
                var step = AbstractOperations.IteratorStep(realm, vm, ref record);
                if (step is null)
                {
                    SetLengthThrow(realm, target, k);
                    return JsValue.Object(target);
                }

                var value = AbstractOperations.IteratorValue(vm, step.Value);
                JsValue elem;
                try
                {
                    elem = mapping
                        ? CallMapFn(vm, mapFn, thisArg, mapArgs, value, k)
                        : value;
                    CreateIndexPropertyThrow(realm, target, k, elem);
                }
                catch (JsThrow)
                {
                    AbstractOperations.IteratorClose(vm, record, isThrowing: true);
                    throw;
                }
                k++;
            }
        }

        // Array-like fallback (length + indexed access). NOT a TypeError for
        // non-iterable primitives — ToObject wraps them (len then reads 0).
        var arrayLike = AbstractOperations.ToObject(realm, items);
        var len = ToLength(realm, arrayLike);
        var arr = AbstractOperations.IsConstructor(thisV)
            ? ConstructTarget(realm, thisV, new[] { JsValue.Number(len) })
            : ArrayCreate(realm, len);
        for (long i = 0; i < len; i++)
        {
            var elem = GetElement(realm, arrayLike, i);
            if (mapping)
            {
                elem = CallMapFn(vm, mapFn, thisArg, mapArgs, elem, i);
            }

            CreateIndexPropertyThrow(realm, arr, i, elem);
        }

        SetLengthThrow(realm, arr, len);
        return JsValue.Object(arr);
    }

    private static JsValue Of(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var len = args.Length;
        var target = AbstractOperations.IsConstructor(thisV)
            ? ConstructTarget(realm, thisV, new[] { JsValue.Number(len) })
            : ArrayCreate(realm, len);
        for (var i = 0; i < len; i++)
        {
            CreateIndexPropertyThrow(realm, target, i, args[i]);
        }

        SetLengthThrow(realm, target, len);
        return JsValue.Object(target);
    }

    private static JsObject ConstructTarget(JsRealm realm, JsValue ctor, JsValue[] args)
    {
        var created = AbstractOperations.ConstructInRealm(realm, ctor, args, newTarget: null);
        if (!created.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Constructor did not produce an object"));
        }

        return created.AsObject;
    }

    /// <summary>Lightweight check whether <paramref name="value"/> has an
    /// <c>@@iterator</c> method without invoking it.</summary>
    internal static bool HasIteratorMethod(JsRealm realm, JsValue value)
    {
        if (value.IsString)
        {
            return true;
        }

        if (!value.IsObject)
        {
            return false;
        }

        var v = AbstractOperations.Get((JsVm?)null, value.AsObject, JsPropertyKey.Symbol(SymbolCtor.Iterator));
        return AbstractOperations.IsCallable(v);
    }

    // ============================================================
    //                       Mutators
    // ============================================================

    private static JsValue Push(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (thisV.IsObject && thisV.AsObject is JsArray dense && dense.TryPushDense(args))
        {
            return JsValue.Number(dense.LengthLong);
        }

        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len + args.Length > MaxSafeLength)
        {
            throw new JsThrow(realm.NewTypeError("Pushing would exceed the maximum array-like length"));
        }

        foreach (var v in args)
        {
            SetElementThrow(realm, obj, len, v);
            len++;
        }
        SetLengthThrow(realm, obj, len);
        return JsValue.Number(len);
    }

    private static JsValue Pop(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is JsArray dense && dense.TryPopDense(out var last))
        {
            return last;
        }

        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len == 0)
        {
            SetLengthThrow(realm, obj, 0);
            return JsValue.Undefined;
        }
        var idx = len - 1;
        var v = GetElement(realm, obj, idx);
        DeleteThrow(realm, obj, idx);
        SetLengthThrow(realm, obj, idx);
        return v;
    }

    private static JsValue Shift(JsRealm realm, JsValue thisV)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len == 0)
        {
            SetLengthThrow(realm, obj, 0);
            return JsValue.Undefined;
        }

        if (obj is JsArray dense && dense.TryShiftDense(out var shifted))
        {
            return shifted;
        }

        var first = GetElement(realm, obj, 0);
        for (long i = 1; i < len; i++)
        {
            if (TryGetElement(realm, obj, i, out var v))
            {
                SetElementThrow(realm, obj, i - 1, v);
            }
            else
            {
                DeleteThrow(realm, obj, i - 1);
            }
        }

        DeleteThrow(realm, obj, len - 1);
        SetLengthThrow(realm, obj, len - 1);
        return first;
    }

    private static JsValue Unshift(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        long count = args.Length;
        if (count > 0)
        {
            if (len + count > MaxSafeLength)
            {
                throw new JsThrow(realm.NewTypeError("Unshifting would exceed the maximum array-like length"));
            }

            if (obj is JsArray dense && dense.TrySpliceDense(len, 0, 0, args))
            {
                return JsValue.Number(dense.LengthLong);
            }

            for (var i = len - 1; i >= 0; i--)
            {
                if (TryGetElement(realm, obj, i, out var v))
                {
                    SetElementThrow(realm, obj, i + count, v);
                }
                else
                {
                    DeleteThrow(realm, obj, i + count);
                }
            }

            for (long i = 0; i < count; i++)
            {
                SetElementThrow(realm, obj, i, args[i]);
            }
        }
        var newLen = len + count;
        SetLengthThrow(realm, obj, newLen);
        return JsValue.Number(newLen);
    }

    private static JsValue Splice(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var start = args.Length > 0 ? ClampRelative(ToIntegerOrInfinity(realm, args[0]), len) : 0;
        long deleteCount;
        if (args.Length < 1)
        {
            deleteCount = 0;
        }
        else if (args.Length < 2)
        {
            deleteCount = len - start;
        }
        else
        {
            var dc = ToIntegerOrInfinity(realm, args[1]);
            deleteCount = dc <= 0 ? 0 : (dc >= len - start ? len - start : (long)dc);
        }

        long insertCount = Math.Max(0, args.Length - 2);
        if (len + insertCount - deleteCount > MaxSafeLength)
        {
            throw new JsThrow(realm.NewTypeError("Splicing would exceed the maximum array-like length"));
        }

        var removed = SpeciesCreateArray(realm, obj, deleteCount);
        for (long i = 0; i < deleteCount; i++)
        {
            if (TryGetElement(realm, obj, start + i, out var rv))
            {
                CreateIndexPropertyThrow(realm, removed, i, rv);
            }
        }

        SetLengthThrow(realm, removed, deleteCount);

        var newLen = len - deleteCount + insertCount;
        if (obj is JsArray dense
            && dense.TrySpliceDense(len, start, deleteCount, args.Length > 2 ? args.AsSpan(2) : default))
        {
            return JsValue.Object(removed);
        }

        if (insertCount < deleteCount)
        {
            for (var i = start; i < len - deleteCount; i++)
            {
                if (TryGetElement(realm, obj, i + deleteCount, out var v))
                {
                    SetElementThrow(realm, obj, i + insertCount, v);
                }
                else
                {
                    DeleteThrow(realm, obj, i + insertCount);
                }
            }

            for (var i = len; i > newLen; i--)
            {
                DeleteThrow(realm, obj, i - 1);
            }
        }
        else if (insertCount > deleteCount)
        {
            for (var i = len - deleteCount - 1; i >= start; i--)
            {
                if (TryGetElement(realm, obj, i + deleteCount, out var v))
                {
                    SetElementThrow(realm, obj, i + insertCount, v);
                }
                else
                {
                    DeleteThrow(realm, obj, i + insertCount);
                }
            }
        }
        for (long i = 0; i < insertCount; i++)
        {
            SetElementThrow(realm, obj, start + i, args[2 + i]);
        }

        SetLengthThrow(realm, obj, newLen);
        return JsValue.Object(removed);
    }

    private static JsValue Reverse(JsRealm realm, JsValue thisV)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var middle = len / 2;
        for (long lower = 0; lower < middle; lower++)
        {
            var upper = len - lower - 1;
            var lowerPresent = TryGetElement(realm, obj, lower, out var lowerV);
            var upperPresent = TryGetElement(realm, obj, upper, out var upperV);
            if (lowerPresent && upperPresent)
            {
                SetElementThrow(realm, obj, lower, upperV);
                SetElementThrow(realm, obj, upper, lowerV);
            }
            else if (upperPresent)
            {
                SetElementThrow(realm, obj, lower, upperV);
                DeleteThrow(realm, obj, upper);
            }
            else if (lowerPresent)
            {
                DeleteThrow(realm, obj, lower);
                SetElementThrow(realm, obj, upper, lowerV);
            }
        }
        return JsValue.Object(obj);
    }

    private static JsValue Sort(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var cmpV = args.Length > 0 ? args[0] : JsValue.Undefined;
        if (!cmpV.IsUndefined && !AbstractOperations.IsCallable(cmpV))
        {
            throw new JsThrow(realm.NewTypeError("Array.prototype.sort: comparator must be a function"));
        }

        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);

        // §23.1.3.30.1 SortIndexedProperties (skip-holes): only PRESENT
        // elements are read, sorted, and written back; the hole tail is
        // deleted afterwards.
        using var items = new JsValueBuffer();
        if (obj is JsArray dense && dense.TryGetDenseSpan(out var values) && values.Length == len)
        {
            items.AddRange(values);
        }
        else
        {
            for (long i = 0; i < len; i++)
            {
                if (TryGetElement(realm, obj, i, out var v))
                {
                    items.Add(v);
                }
            }
        }

        var sorted = items.Values;
        StableSort(realm, sorted, cmpV);
        if (obj is not JsArray target || !target.TryOverwriteDensePrefix(sorted))
        {
            for (var i = 0; i < sorted.Length; i++)
            {
                SetElementThrow(realm, obj, i, sorted[i]);
            }
        }

        for (long i = sorted.Length; i < len; i++)
        {
            DeleteThrow(realm, obj, i);
        }

        return JsValue.Object(obj);
    }

    // SortCompare needs only an ordering decision. A NaN callback result
    // is a tie, so it takes the left element just like zero.
    private interface ISortOrder<T>
    {
        bool InOrder(in T left, in T right);
    }

    private readonly struct ValueComparer(JsRealm realm, JsValue callback, JsValue[]? reuse) : ISortOrder<JsValue>
    {
        public bool InOrder(in JsValue left, in JsValue right)
        {
            if (left.IsUndefined || right.IsUndefined)
            {
                return right.IsUndefined;
            }

            var args = reuse ?? new JsValue[2];
            args[0] = left;
            args[1] = right;
            var vm = realm.ActiveVm;
            var result = vm is not null && callback.AsObject is JsFunction fn
                ? vm.CallFunction(fn, JsValue.Undefined, args)
                : AbstractOperations.Call(vm, callback, JsValue.Undefined, args);
            var value = result.IsNumber ? result.AsNumber
                : JsValue.ToNumber(AbstractOperations.ToPrimitive(realm.ActiveVm, result, "number"));
            return !(value > 0);
        }
    }

    /// <summary>Cache the sort key only when conversion is unobservable.</summary>
    private readonly record struct SortEntry(JsValue Value, string? Key);

    private readonly struct KeyComparer(JsRealm realm) : ISortOrder<SortEntry>
    {
        public bool InOrder(in SortEntry left, in SortEntry right)
        {
            if (left.Value.IsUndefined || right.Value.IsUndefined)
            {
                return right.Value.IsUndefined;
            }

            return string.CompareOrdinal(
                left.Key ?? AbstractOperations.ToStringJs(realm.ActiveVm, left.Value),
                right.Key ?? AbstractOperations.ToStringJs(realm.ActiveVm, right.Value)) <= 0;
        }
    }

    private static void StableSort(JsRealm realm, Span<JsValue> items, JsValue cmpFn)
    {
        var n = items.Length;
        if (n < 2)
        {
            return;
        }

        if (!cmpFn.IsUndefined)
        {
            // A normal JS function's frame does not keep its argument array
            // after it returns, so one array serves every comparison.
            var callArgs = ReusableArgs(cmpFn, 2);
            MergeSort(items, new ValueComparer(realm, cmpFn, callArgs));
            return;
        }

        var rented = ArrayPool<SortEntry>.Shared.Rent(n);
        try
        {
            var entries = rented.AsSpan(0, n);
            for (var i = 0; i < n; i++)
            {
                var v = items[i];
                var key = v.IsObject || v.IsSymbol || v.IsUndefined ? null : AbstractOperations.ToStringJs(realm.ActiveVm, v);
                entries[i] = new SortEntry(v, key);
            }

            MergeSort(entries, new KeyComparer(realm));
            for (var i = 0; i < n; i++)
            {
                items[i] = entries[i].Value;
            }
        }
        finally
        {
            ArrayPool<SortEntry>.Shared.Return(rented, clearArray: true);
        }
    }

    /// <summary>Bottom-up merge sort is stable and tolerates inconsistent script comparators.</summary>
    private static void MergeSort<T, TComparer>(Span<T> items, TComparer comparer) where TComparer : struct, ISortOrder<T>
    {
        var n = items.Length;
        var buffer = ArrayPool<T>.Shared.Rent(n);
        try
        {
            var src = items;
            var dst = buffer.AsSpan(0, n);
            var inBuffer = false;
            for (var width = 1; width < n; width *= 2)
            {
                for (var lo = 0; lo < n; lo += 2 * width)
                {
                    var mid = Math.Min(lo + width, n);
                    var hi = Math.Min(lo + 2 * width, n);
                    int i = lo, j = mid, k = lo;
                    while (i < mid && j < hi)
                    {
                        dst[k++] = comparer.InOrder(src[i], src[j]) ? src[i++] : src[j++];
                    }

                    while (i < mid)
                    {
                        dst[k++] = src[i++];
                    }
                    while (j < hi)
                    {
                        dst[k++] = src[j++];
                    }
                }
                var previous = src;
                src = dst;
                dst = previous;
                inBuffer = !inBuffer;
            }
            if (inBuffer)
            {
                src.CopyTo(items);
            }
        }
        finally
        {
            ArrayPool<T>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static JsValue Fill(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var value = args.Length > 0 ? args[0] : JsValue.Undefined;
        var start = args.Length > 1 ? ClampRelative(ToIntegerOrInfinity(realm, args[1]), len) : 0;
        var end = args.Length > 2 && !args[2].IsUndefined ? ClampRelative(ToIntegerOrInfinity(realm, args[2]), len) : len;
        for (var i = start; i < end; i++)
        {
            SetElementThrow(realm, obj, i, value);
        }

        return JsValue.Object(obj);
    }

    private static JsValue CopyWithin(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var to = args.Length > 0 ? ClampRelative(ToIntegerOrInfinity(realm, args[0]), len) : 0;
        var from = args.Length > 1 ? ClampRelative(ToIntegerOrInfinity(realm, args[1]), len) : 0;
        var final = args.Length > 2 && !args[2].IsUndefined ? ClampRelative(ToIntegerOrInfinity(realm, args[2]), len) : len;
        var count = Math.Min(final - from, len - to);
        long direction = 1;
        if (count > 0 && from < to && to < from + count)
        {
            direction = -1;
            from += count - 1;
            to += count - 1;
        }
        while (count > 0)
        {
            if (TryGetElement(realm, obj, from, out var v))
            {
                SetElementThrow(realm, obj, to, v);
            }
            else
            {
                DeleteThrow(realm, obj, to);
            }

            from += direction;
            to += direction;
            count--;
        }
        return JsValue.Object(obj);
    }

    /// <summary>§7.3.22 ArraySpeciesCreate — reads the receiver's
    /// `constructor` and its @@species (both observable) and constructs the
    /// result through it; ArrayCreate otherwise. Used by the methods that
    /// return fresh arrays (map/filter/slice/splice/concat).</summary>
    private static JsObject SpeciesCreateArray(JsRealm realm, JsObject original, long length)
    {
        var vm = realm.ActiveVm;
        if (!JsArray.IsArray(JsValue.Object(original), realm))
        {
            return ArrayCreate(realm, length);
        }

        var ctorV = AbstractOperations.Get(vm, original, "constructor");
        // §7.3.22 step 3.b — a FOREIGN realm's %Array% constructor counts as
        // "no constructor": the result is a plain current-realm array and the
        // foreign @@species is never read.
        if (ctorV.IsObject && AbstractOperations.IsConstructor(ctorV)
            && IntrinsicHelpers.FunctionRealm(ctorV.AsObject, realm) is { } fnRealm
            && !ReferenceEquals(fnRealm, realm)
            && ReferenceEquals(ctorV.AsObject, fnRealm.ArrayConstructor))
        {
            ctorV = JsValue.Undefined;
        }

        JsValue species = ctorV;
        if (ctorV.IsObject)
        {
            species = AbstractOperations.Get(vm, ctorV.AsObject, JsPropertyKey.Symbol(SymbolCtor.Species));
            if (species.IsNull)
            {
                species = JsValue.Undefined;
            }
        }

        if (species.IsUndefined
            || (species.IsObject && ReferenceEquals(species.AsObject, realm.ArrayConstructor)))
        {
            return ArrayCreate(realm, length);
        }

        if (!AbstractOperations.IsConstructor(species))
        {
            throw new JsThrow(realm.NewTypeError("@@species is not a constructor"));
        }

        var created = AbstractOperations.ConstructInRealm(realm, species, new[] { JsValue.Number(length) }, newTarget: null);
        if (!created.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("@@species did not construct an object"));
        }

        return created.AsObject;
    }

    // ============================================================
    //                       Non-mutators
    // ============================================================

    private static JsValue Concat(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var result = SpeciesCreateArray(realm, obj, 0);
        long n = 0;
        AppendConcat(realm, result, JsValue.Object(obj), ref n);
        foreach (var a in args)
        {
            AppendConcat(realm, result, a, ref n);
        }

        // §23.1.3.1 step 6 — the final length write is part of the contract
        // (holes at the tail must still extend length).
        SetLengthThrow(realm, result, n);
        return JsValue.Object(result);
    }

    private static void AppendConcat(JsRealm realm, JsObject target, JsValue v, ref long n)
    {
        if (IsConcatSpreadable(realm, v))
        {
            var source = v.AsObject;
            var len = ToLength(realm, source);
            if (n + len > MaxSafeLength)
            {
                throw new JsThrow(realm.NewTypeError("Concat result would exceed the maximum array-like length"));
            }

            if (source is JsArray src && target is JsArray dst && !ReferenceEquals(src, dst)
                && src.TryGetDenseSpan(out var items) && items.Length == len
                && dst.TryCreateDenseRange(n, items))
            {
                n += len;
                return;
            }

            for (long i = 0; i < len; i++)
            {
                if (TryGetElement(realm, source, i, out var el))
                {
                    CreateIndexPropertyThrow(realm, target, n, el);
                }

                n++; // holes advance the write cursor without materializing
            }
        }
        else
        {
            if (n >= MaxSafeLength)
            {
                throw new JsThrow(realm.NewTypeError("Concat result would exceed the maximum array-like length"));
            }

            CreateIndexPropertyThrow(realm, target, n++, v);
        }
    }

    private static bool IsConcatSpreadable(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            return false;
        }

        var spreadable = AbstractOperations.Get(realm.ActiveVm, value.AsObject,
            JsPropertyKey.Symbol(SymbolCtor.IsConcatSpreadable));
        return spreadable.IsUndefined ? JsArray.IsArray(value, realm) : JsValue.ToBoolean(spreadable);
    }

    private static JsValue Slice(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var start = args.Length > 0 ? ClampRelative(ToIntegerOrInfinity(realm, args[0]), len) : 0;
        var end = args.Length > 1 && !args[1].IsUndefined ? ClampRelative(ToIntegerOrInfinity(realm, args[1]), len) : len;
        var result = SpeciesCreateArray(realm, obj, Math.Max(0, end - start));
        long to = 0;
        // Every index in the range is an own plain element, so the reads run
        // no code and skip nothing.
        if (start < end && obj is JsArray src && result is JsArray dst && !ReferenceEquals(src, dst)
            && src.TryGetDenseSpan(out var items) && end <= items.Length
            && dst.TryCreateDenseRange(0, items[(int)start..(int)end]))
        {
            to = end - start;
            start = end;
        }

        for (var i = start; i < end; i++)
        {
            if (TryGetElement(realm, obj, i, out var v))
            {
                CreateIndexPropertyThrow(realm, result, to, v);
            }

            to++;
        }

        SetLengthThrow(realm, result, to);
        return JsValue.Object(result);
    }

    private static JsValue Join(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var sep = args.Length > 0 && !args[0].IsUndefined
            ? AbstractOperations.ToStringJs(realm.ActiveVm, args[0])
            : ",";
        var sb = new System.Text.StringBuilder();
        var stack = s_joinStack ??= new HashSet<JsObject>();
        if (!stack.Add(obj))
        {
            return JsValue.String(string.Empty);
        }

        try
        {
            for (long i = 0; i < len; i++)
            {
                if (i > 0)
                {
                    sb.Append(sep);
                }

                var v = GetElement(realm, obj, i);
                if (v.IsNullish)
                {
                    continue;
                }

                if (v.IsObject && stack.Contains(v.AsObject))
                {
                    continue;
                }

                sb.Append(AbstractOperations.ToStringJs(realm.ActiveVm, v));
            }
        }
        finally
        {
            stack.Remove(obj);
        }
        return JsValue.String(sb.ToString());
    }

    private static JsValue ToString(JsRealm realm, JsValue thisV)
    {
        var obj = ThisObject(realm, thisV);
        var join = AbstractOperations.Get(realm.ActiveVm, obj, "join");
        if (AbstractOperations.IsCallable(join))
        {
            return AbstractOperations.Call(realm.ActiveVm, join, JsValue.Object(obj), Array.Empty<JsValue>());
        }

        // §23.1.3.36 step 3 — the fallback is the %Object.prototype.toString%
        // INTRINSIC, not a live Get (the property may be deleted).
        return AbstractOperations.Call(realm.ActiveVm, realm.ObjectProtoToString, JsValue.Object(obj), Array.Empty<JsValue>());
    }

    /// <summary>§23.1.3.32 (+ ECMA-402 §13.4.1) — every non-nullish element is
    /// asked for ITS toLocaleString (locales/options forwarded), comma-joined.</summary>
    private static JsValue ToLocaleString(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var vm = realm.ActiveVm;
        var sb = new System.Text.StringBuilder();
        var stack = s_joinStack ??= new HashSet<JsObject>();
        if (!stack.Add(obj))
        {
            return JsValue.String(string.Empty);
        }

        // ECMA-402 §19.5.1: each element receives exactly (locales, options).
        JsValue[] elementArgs = [args.Length > 0 ? args[0] : JsValue.Undefined, args.Length > 1 ? args[1] : JsValue.Undefined];
        try
        {
            for (long i = 0; i < len; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                var v = GetElement(realm, obj, i);
                if (v.IsNullish)
                {
                    continue;
                }

                if (v.IsObject && stack.Contains(v.AsObject))
                {
                    continue;
                }

                var target = AbstractOperations.ToObject(realm, v);
                // GetV — an accessor toLocaleString sees the PRIMITIVE receiver.
                var method = AbstractOperations.Get(vm, target, "toLocaleString", v);
                if (!AbstractOperations.IsCallable(method))
                {
                    throw new JsThrow(realm.NewTypeError("toLocaleString is not callable"));
                }

                var s = AbstractOperations.Call(vm, method, v, elementArgs);
                sb.Append(AbstractOperations.ToStringJs(vm, s));
            }
        }
        finally
        {
            stack.Remove(obj);
        }
        return JsValue.String(sb.ToString());
    }

    private static JsValue IndexOf(JsRealm realm, JsValue thisV, JsValue[] args, bool fromEnd)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len == 0)
        {
            return JsValue.Number(-1);
        }

        var target = args.Length > 0 ? args[0] : JsValue.Undefined;
        long from;
        if (args.Length > 1)
        {
            var n = ToIntegerOrInfinity(realm, args[1]);
            if (fromEnd)
            {
                if (double.IsNegativeInfinity(n))
                {
                    return JsValue.Number(-1);
                }

                from = n >= 0 ? (long)Math.Min(n, len - 1) : len + (long)n;
            }
            else
            {
                if (double.IsPositiveInfinity(n))
                {
                    return JsValue.Number(-1);
                }

                from = n >= 0 ? (long)n : Math.Max(0, len + (long)n);
            }
        }
        else
        {
            from = fromEnd ? len - 1 : 0;
        }
        // The coercions above may have run user code, so the array is checked
        // now. Every index below length is then an own plain element.
        if (obj is JsArray dense && dense.TryGetDenseSpan(out var items) && items.Length == len)
        {
            var found = fromEnd ? LastIndexOfStrict(items, target, from) : IndexOfStrict(items, target, from);
            return JsValue.Number(found);
        }

        if (fromEnd)
        {
            for (var i = from; i >= 0; i--)
            {
                if (TryGetElement(realm, obj, i, out var el) && JsValue.StrictEquals(el, target))
                {
                    return JsValue.Number(i);
                }
            }
        }
        else
        {
            for (var i = from; i < len; i++)
            {
                if (TryGetElement(realm, obj, i, out var el) && JsValue.StrictEquals(el, target))
                {
                    return JsValue.Number(i);
                }
            }
        }
        return JsValue.Number(-1);
    }

    /// <summary>IsStrictlyEqual search over plain elements from
    /// <paramref name="from"/> up; -1 when absent.</summary>
    private static long IndexOfStrict(ReadOnlySpan<JsValue> items, JsValue target, long from)
    {
        if (target.IsNumber)
        {
            var d = target.AsNumber;
            for (var i = from; i < items.Length; i++)
            {
                if (items[(int)i].IsNumber && items[(int)i].AsNumber == d)
                {
                    return i;
                }
            }

            return -1;
        }

        for (var i = from; i < items.Length; i++)
        {
            if (JsValue.StrictEquals(items[(int)i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static long LastIndexOfStrict(ReadOnlySpan<JsValue> items, JsValue target, long from)
    {
        for (var i = from; i >= 0; i--)
        {
            if (JsValue.StrictEquals(items[(int)i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static JsValue Includes(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len == 0)
        {
            return JsValue.False;
        }

        var target = args.Length > 0 ? args[0] : JsValue.Undefined;
        var n = args.Length > 1 ? ToIntegerOrInfinity(realm, args[1]) : 0;
        if (double.IsPositiveInfinity(n))
        {
            return JsValue.False;
        }

        var from = n >= 0 ? (long)n : Math.Max(0, len + (long)Math.Max(n, -9007199254740991d));
        if (obj is JsArray dense && dense.TryGetDenseSpan(out var items) && items.Length == len)
        {
            for (var i = from; i < len; i++)
            {
                if (AbstractOperations.SameValueZero(items[(int)i], target))
                {
                    return JsValue.True;
                }
            }

            return JsValue.False;
        }

        for (var i = from; i < len; i++)
        {
            if (AbstractOperations.SameValueZero(GetElement(realm, obj, i), target))
            {
                return JsValue.True;
            }
        }

        return JsValue.False;
    }

    private static JsValue At(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var rel = args.Length > 0 ? ToIntegerOrInfinity(realm, args[0]) : 0;
        var k = rel >= 0 ? rel : len + rel;
        if (k < 0 || k >= len)
        {
            return JsValue.Undefined;
        }

        return GetElement(realm, obj, (long)k);
    }

    private static (JsValue fn, JsValue thisArg) ParseCallback(JsRealm realm, JsValue[] args, string methodName)
    {
        if (args.Length == 0 || !AbstractOperations.IsCallable(args[0]))
        {
            throw new JsThrow(realm.NewTypeError($"Array.prototype.{methodName}: callback must be a function"));
        }

        return (args[0], args.Length > 1 ? args[1] : JsValue.Undefined);
    }

    /// <summary>One argument array for every call of <paramref name="fn"/>, or
    /// null to allocate one per call. A normal JS function's frame does not
    /// keep its argument array after it returns.</summary>
    internal static JsValue[]? ReusableArgs(JsValue fn, int count)
        => fn.AsObject is JsFunction { Kind: JsFunctionKind.Normal } ? new JsValue[count] : null;

    internal static JsValue CallMapFn(JsVm? vm, JsValue fn, JsValue thisArg, JsValue[]? reuse, JsValue value, long index)
    {
        var args = reuse ?? new JsValue[2];
        args[0] = value;
        args[1] = JsValue.Number(index);
        return AbstractOperations.Call(vm, fn, thisArg, args);
    }

    internal static JsValue CallElementCallback(JsRealm realm, JsValue fn, JsValue thisArg, JsValue[]? reuse,
        JsValue value, long index, JsObject obj)
    {
        var a = reuse ?? new JsValue[3];
        a[0] = value;
        a[1] = JsValue.Number(index);
        a[2] = JsValue.Object(obj);
        return AbstractOperations.Call(realm.ActiveVm, fn, thisArg, a);
    }

    private static JsValue ForEach(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "forEach");
        var reuse = ReusableArgs(fn, 3);
        for (long i = 0; i < len; i++)
        {
            if (!TryGetElement(realm, obj, i, out var v))
            {
                continue; // true hole — skipped per §23.1.3.15 step 6.b
            }

            CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
        }
        return JsValue.Undefined;
    }

    private static JsValue Map(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "map");
        var reuse = ReusableArgs(fn, 3);
        var result = SpeciesCreateArray(realm, obj, len);
        for (long i = 0; i < len; i++)
        {
            if (!TryGetElement(realm, obj, i, out var v))
            {
                continue; // hole stays a hole in the result
            }

            var mapped = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
            CreateIndexPropertyThrow(realm, result, i, mapped);
        }

        return JsValue.Object(result);
    }

    private static JsValue Filter(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "filter");
        var reuse = ReusableArgs(fn, 3);
        var result = SpeciesCreateArray(realm, obj, 0);
        long to = 0;
        for (long i = 0; i < len; i++)
        {
            if (!TryGetElement(realm, obj, i, out var v))
            {
                continue;
            }

            var keep = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
            if (JsValue.ToBoolean(keep))
            {
                CreateIndexPropertyThrow(realm, result, to++, v);
            }
        }
        return JsValue.Object(result);
    }

    private static JsValue Reduce(JsRealm realm, JsValue thisV, JsValue[] args, bool fromRight)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (args.Length == 0 || !AbstractOperations.IsCallable(args[0]))
        {
            throw new JsThrow(realm.NewTypeError("Array.prototype.reduce: callback must be a function"));
        }

        var fn = args[0];
        var reuse = ReusableArgs(fn, 4);
        var hasInitial = args.Length > 1;
        JsValue acc;
        long i;
        if (hasInitial)
        {
            acc = args[1];
            i = fromRight ? len - 1 : 0;
        }
        else
        {
            if (len == 0)
            {
                throw new JsThrow(realm.NewTypeError("Reduce of empty array with no initial value"));
            }

            // §23.1.3.24 step 8 — scan for the FIRST present element (holes
            // don't count; all-holes throws).
            i = fromRight ? len - 1 : 0;
            var found = false;
            acc = JsValue.Undefined;
            while (fromRight ? i >= 0 : i < len)
            {
                if (TryGetElement(realm, obj, i, out acc))
                {
                    found = true;
                    i += fromRight ? -1 : 1;
                    break;
                }

                i += fromRight ? -1 : 1;
            }

            if (!found)
            {
                throw new JsThrow(realm.NewTypeError("Reduce of empty array with no initial value"));
            }
        }
        if (fromRight)
        {
            for (; i >= 0; i--)
            {
                if (!TryGetElement(realm, obj, i, out var v))
                {
                    continue; // hole — not visited (§23.1.3.25 step 9.b)
                }

                var ra = reuse ?? new JsValue[4];
                ra[0] = acc;
                ra[1] = v;
                ra[2] = JsValue.Number(i);
                ra[3] = JsValue.Object(obj);
                acc = AbstractOperations.Call(realm.ActiveVm, fn, JsValue.Undefined, ra);
            }
        }
        else
        {
            for (; i < len; i++)
            {
                if (!TryGetElement(realm, obj, i, out var v))
                {
                    continue;
                }

                var ra = reuse ?? new JsValue[4];
                ra[0] = acc;
                ra[1] = v;
                ra[2] = JsValue.Number(i);
                ra[3] = JsValue.Object(obj);
                acc = AbstractOperations.Call(realm.ActiveVm, fn, JsValue.Undefined, ra);
            }
        }
        return acc;
    }

    private static JsValue Every(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "every");
        var reuse = ReusableArgs(fn, 3);
        for (long i = 0; i < len; i++)
        {
            if (!TryGetElement(realm, obj, i, out var v))
            {
                continue;
            }

            var r = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
            if (!JsValue.ToBoolean(r))
            {
                return JsValue.False;
            }
        }
        return JsValue.True;
    }

    private static JsValue Some(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "some");
        var reuse = ReusableArgs(fn, 3);
        for (long i = 0; i < len; i++)
        {
            if (!TryGetElement(realm, obj, i, out var v))
            {
                continue;
            }

            var r = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
            if (JsValue.ToBoolean(r))
            {
                return JsValue.True;
            }
        }
        return JsValue.False;
    }

    private static JsValue Find(JsRealm realm, JsValue thisV, JsValue[] args, bool fromEnd, bool indexOnly)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var name = fromEnd ? (indexOnly ? "findLastIndex" : "findLast") : (indexOnly ? "findIndex" : "find");
        var (fn, thisArg) = ParseCallback(realm, args, name);
        var reuse = ReusableArgs(fn, 3);
        if (fromEnd)
        {
            for (var i = len - 1; i >= 0; i--)
            {
                var v = GetElement(realm, obj, i);
                var r = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
                if (JsValue.ToBoolean(r))
                {
                    return indexOnly ? JsValue.Number(i) : v;
                }
            }
        }
        else
        {
            for (long i = 0; i < len; i++)
            {
                var v = GetElement(realm, obj, i);
                var r = CallElementCallback(realm, fn, thisArg, reuse, v, i, obj);
                if (JsValue.ToBoolean(r))
                {
                    return indexOnly ? JsValue.Number(i) : v;
                }
            }
        }
        return indexOnly ? JsValue.Number(-1) : JsValue.Undefined;
    }

    private static JsValue Flat(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var depth = 1d;
        if (args.Length > 0 && !args[0].IsUndefined)
        {
            depth = ToIntegerOrInfinity(realm, args[0]);
        }

        var result = SpeciesCreateArray(realm, obj, 0);
        FlattenIntoArray(realm, result, obj, len, 0, depth, JsValue.Undefined, JsValue.Undefined);
        return JsValue.Object(result);
    }

    private static JsValue FlatMap(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var (fn, thisArg) = ParseCallback(realm, args, "flatMap");
        var result = SpeciesCreateArray(realm, obj, 0);
        FlattenIntoArray(realm, result, obj, len, 0, 1, fn, thisArg);
        return JsValue.Object(result);
    }

    /// <summary>§23.1.3.13.1 FlattenIntoArray — HasProperty-gated, proxy-aware
    /// IsArray recursion, CreateDataPropertyOrThrow writes.</summary>
    private static long FlattenIntoArray(JsRealm realm, JsObject target, JsObject source,
        long sourceLen, long start, double depth, JsValue mapper, JsValue thisArg)
    {
        var targetIndex = start;
        for (long sourceIndex = 0; sourceIndex < sourceLen; sourceIndex++)
        {
            if (!TryGetElement(realm, source, sourceIndex, out var element))
            {
                continue;
            }

            if (!mapper.IsUndefined)
            {
                element = AbstractOperations.Call(realm.ActiveVm, mapper, thisArg,
                    new[] { element, JsValue.Number(sourceIndex), JsValue.Object(source) });
            }

            if (depth > 0 && JsArray.IsArray(element, realm))
            {
                var elementLen = ToLength(realm, element.AsObject);
                targetIndex = FlattenIntoArray(realm, target, element.AsObject, elementLen,
                    targetIndex, depth - 1, JsValue.Undefined, JsValue.Undefined);
            }
            else
            {
                if (targetIndex >= MaxSafeLength)
                {
                    throw new JsThrow(realm.NewTypeError("Flattening would exceed the maximum array-like length"));
                }

                CreateIndexPropertyThrow(realm, target, targetIndex, element);
                targetIndex++;
            }
        }
        return targetIndex;
    }

    // ============================================================
    //                       Immutable variants (ES2023)
    // ============================================================

    private static JsValue ToReversed(JsRealm realm, JsValue thisV)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var result = ArrayCreate(realm, len);
        for (long i = 0; i < len; i++)
        {
            CreateIndexPropertyThrow(realm, result, i, GetElement(realm, obj, len - i - 1));
        }

        return JsValue.Object(result);
    }

    private static JsValue ToSorted(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var cmpV = args.Length > 0 ? args[0] : JsValue.Undefined;
        if (!cmpV.IsUndefined && !AbstractOperations.IsCallable(cmpV))
        {
            throw new JsThrow(realm.NewTypeError("Array.prototype.toSorted: comparator must be a function"));
        }

        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        if (len > MaxArrayLength)
        {
            throw new JsThrow(realm.NewRangeError("Invalid array length"));
        }

        // §23.1.3.34 uses SortIndexedProperties in read-through-holes mode:
        // every index is read (holes become undefined and sort to the end).
        var items = new JsValue[len];
        if (obj is JsArray dense && dense.TryGetDenseSpan(out var values) && values.Length == len)
        {
            values.CopyTo(items);
        }
        else
        {
            for (long i = 0; i < len; i++)
            {
                items[i] = GetElement(realm, obj, i);
            }
        }

        StableSort(realm, items, cmpV);
        return JsValue.Object(JsArray.FromOwnedElements(realm, items));
    }

    private static JsValue ToSpliced(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var start = args.Length > 0 ? ClampRelative(ToIntegerOrInfinity(realm, args[0]), len) : 0;
        long skipCount;
        if (args.Length < 1)
        {
            skipCount = 0;
        }
        else if (args.Length < 2)
        {
            skipCount = len - start;
        }
        else
        {
            var dc = ToIntegerOrInfinity(realm, args[1]);
            skipCount = dc <= 0 ? 0 : (dc >= len - start ? len - start : (long)dc);
        }

        long insertCount = Math.Max(0, args.Length - 2);
        var newLen = len + insertCount - skipCount;
        if (newLen > MaxSafeLength)
        {
            throw new JsThrow(realm.NewTypeError("Spliced length exceeds the maximum array-like length"));
        }

        if (newLen > MaxArrayLength)
        {
            throw new JsThrow(realm.NewRangeError("Invalid array length"));
        }

        var result = ArrayCreate(realm, newLen);
        long i = 0;
        var r = start + skipCount;
        for (; i < start; i++)
        {
            CreateIndexPropertyThrow(realm, result, i, GetElement(realm, obj, i));
        }

        for (long j = 2; j < args.Length; j++)
        {
            CreateIndexPropertyThrow(realm, result, i++, args[j]);
        }

        for (; i < newLen; i++, r++)
        {
            CreateIndexPropertyThrow(realm, result, i, GetElement(realm, obj, r));
        }

        return JsValue.Object(result);
    }

    private static JsValue With(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var obj = ThisObject(realm, thisV);
        var len = ToLength(realm, obj);
        var rel = args.Length > 0 ? ToIntegerOrInfinity(realm, args[0]) : 0;
        var idx = rel >= 0 ? rel : len + rel;
        if (idx < 0 || idx >= len)
        {
            throw new JsThrow(realm.NewRangeError("Invalid index"));
        }

        if (len > MaxArrayLength)
        {
            throw new JsThrow(realm.NewRangeError("Invalid array length"));
        }

        var value = args.Length > 1 ? args[1] : JsValue.Undefined;
        var actual = (long)idx;
        var result = ArrayCreate(realm, len);
        for (long i = 0; i < len; i++)
        {
            CreateIndexPropertyThrow(realm, result, i, i == actual ? value : GetElement(realm, obj, i));
        }

        return JsValue.Object(result);
    }

    // ============================================================
    //                       Statics: fromAsync
    // ============================================================

    /// <summary>Array.fromAsync. The algorithm is an async function: the steps
    /// before the first Await run here, and the rest run as
    /// <see cref="NativeAwait"/> continuations in a <see cref="FromAsyncRun"/>.</summary>
    private static JsValue FromAsync(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        try
        {
            var vm = realm.ActiveVm;
            var items = args.Length > 0 ? args[0] : JsValue.Undefined;
            var mapFn = args.Length > 1 ? args[1] : JsValue.Undefined;
            var thisArg = args.Length > 2 ? args[2] : JsValue.Undefined;
            if (!mapFn.IsUndefined && !AbstractOperations.IsCallable(mapFn))
            {
                throw new JsThrow(realm.NewTypeError("Array.fromAsync: map fn must be callable"));
            }

            var usingAsync = AbstractOperations.GetMethod(vm, items, SymbolCtor.AsyncIterator);
            var usingSync = usingAsync.IsUndefined
                ? AbstractOperations.GetMethod(vm, items, SymbolCtor.Iterator)
                : JsValue.Undefined;
            if (!usingAsync.IsUndefined || !usingSync.IsUndefined)
            {
                var sync = usingAsync.IsUndefined;
                var iterator = AbstractOperations.Call(vm, sync ? usingSync : usingAsync, items, []);
                if (!iterator.IsObject)
                {
                    throw new JsThrow(realm.NewTypeError("Result of the iterator method is not an object"));
                }

                var next = AbstractOperations.Get(vm, iterator.AsObject, "next");
                var target = AbstractOperations.IsConstructor(thisV)
                    ? ConstructTarget(realm, thisV, [])
                    : ArrayCreate(realm, 0);
                new FromAsyncIteratorRun(realm, promise, mapFn, thisArg, target, iterator.AsObject, next, sync).Step();
            }
            else
            {
                var arrayLike = AbstractOperations.ToObject(realm, items);
                var length = ToLength(realm, arrayLike);
                var target = AbstractOperations.IsConstructor(thisV)
                    ? ConstructTarget(realm, thisV, [JsValue.Number(length)])
                    : ArrayCreate(realm, length);
                new FromAsyncArrayLikeRun(realm, promise, mapFn, thisArg, target, arrayLike, length).Step();
            }
        }
        catch (JsThrow ex)
        {
            PromiseCtor.Reject(realm, promise, ex.Value);
        }

        return JsValue.Object(promise);
    }

    /// <summary>The Array.fromAsync loop after its first Await: map, define
    /// and settle. Subclasses read the elements and decide what an abrupt
    /// completion after a read does.</summary>
    private abstract class FromAsyncRun
    {
        private readonly JsPromise _promise;
        private readonly JsValue _mapFn;
        private readonly JsValue _thisArg;
        private readonly JsObject _target;
        private readonly Action<JsValue> _define;
        private readonly Action<JsValue> _abort;
        private long _index;

        protected FromAsyncRun(JsRealm realm, JsPromise promise, JsValue mapFn, JsValue thisArg, JsObject target)
        {
            Realm = realm;
            _promise = promise;
            _mapFn = mapFn;
            _thisArg = thisArg;
            _target = target;
            _define = Define;
            _abort = Abort;
            Fail = Reject;
        }

        protected JsRealm Realm { get; }

        protected long Index => _index;

        /// <summary>Rejects the result promise. Cached for use as a continuation.</summary>
        protected Action<JsValue> Fail { get; }

        /// <summary>Reads the next element and passes it to <see cref="Accept"/>,
        /// or calls <see cref="Finish"/>.</summary>
        internal abstract void Step();

        /// <summary>Handles an abrupt map, Await of the mapped value or define.</summary>
        protected abstract void Abort(JsValue error);

        /// <summary>Applies the map function, awaits its result and defines the
        /// element. Without a map function the value passes through with no Await.</summary>
        protected void Accept(JsValue value)
        {
            if (_mapFn.IsUndefined)
            {
                Define(value);
                return;
            }

            JsValue mapped;
            try
            {
                mapped = AbstractOperations.Call(Realm.ActiveVm, _mapFn, _thisArg, [value, JsValue.Number(_index)]);
            }
            catch (JsThrow ex)
            {
                Abort(ex.Value);
                return;
            }

            Await(mapped, _define, _abort);
        }

        protected void Finish()
        {
            try
            {
                SetLengthThrow(Realm, _target, _index);
                PromiseCtor.Resolve(Realm, _promise, JsValue.Object(_target));
            }
            catch (JsThrow ex)
            {
                Reject(ex.Value);
            }
        }

        /// <summary>An abrupt Await takes the same path as a rejection. Each
        /// <paramref name="onRejected"/> here ends the run, so this does not recurse.</summary>
        protected void Await(JsValue value, Action<JsValue> onFulfilled, Action<JsValue> onRejected)
        {
            try
            {
                NativeAwait.Await(Realm, value, onFulfilled, onRejected);
            }
            catch (JsThrow ex)
            {
                onRejected(ex.Value);
            }
        }

        private void Define(JsValue value)
        {
            try
            {
                CreateIndexPropertyThrow(Realm, _target, _index, value);
            }
            catch (JsThrow ex)
            {
                Abort(ex.Value);
                return;
            }

            _index++;
            Step();
        }

        private void Reject(JsValue error) => PromiseCtor.Reject(Realm, _promise, error);
    }

    /// <summary>Iterable input. A sync iterator is read through the steps of
    /// %AsyncFromSyncIteratorPrototype% <c>next</c> and <c>return</c>, which
    /// CreateAsyncFromSyncIterator would wrap it in.</summary>
    private sealed class FromAsyncIteratorRun : FromAsyncRun
    {
        private readonly JsObject _iterator;
        private readonly JsValue _next;
        private readonly bool _sync;
        private readonly Action<JsValue> _onNextResult;

        internal FromAsyncIteratorRun(JsRealm realm, JsPromise promise, JsValue mapFn, JsValue thisArg, JsObject target,
            JsObject iterator, JsValue next, bool sync)
            : base(realm, promise, mapFn, thisArg, target)
        {
            _iterator = iterator;
            _next = next;
            _sync = sync;
            _onNextResult = OnNextResult;
        }

        internal override void Step()
        {
            if (Index >= MaxSafeLength)
            {
                Abort(Realm.NewTypeError("Array.fromAsync: too many elements"));
                return;
            }

            JsValue nextResult;
            if (_sync)
            {
                nextResult = JsValue.Object(SyncNext());
            }
            else
            {
                try
                {
                    nextResult = AbstractOperations.Call(Realm.ActiveVm, _next, JsValue.Object(_iterator), []);
                }
                catch (JsThrow ex)
                {
                    Fail(ex.Value);
                    return;
                }
            }

            Await(nextResult, _onNextResult, Fail);
        }

        private void OnNextResult(JsValue result)
        {
            var vm = Realm.ActiveVm;
            JsValue value;
            try
            {
                if (!result.IsObject)
                {
                    throw new JsThrow(Realm.NewTypeError("Iterator result is not an object"));
                }

                if (AbstractOperations.IteratorComplete(vm, result))
                {
                    Finish();
                    return;
                }

                value = AbstractOperations.IteratorValue(vm, result);
            }
            catch (JsThrow ex)
            {
                Fail(ex.Value);
                return;
            }

            Accept(value);
        }

        /// <summary>AsyncIteratorClose with a throw completion, then rejects
        /// with <paramref name="error"/>.</summary>
        protected override void Abort(JsValue error)
        {
            JsValue result;
            if (_sync)
            {
                result = JsValue.Object(SyncReturn());
            }
            else
            {
                try
                {
                    var ret = AbstractOperations.GetMethod(Realm.ActiveVm, JsValue.Object(_iterator), "return");
                    if (ret.IsUndefined)
                    {
                        Fail(error);
                        return;
                    }

                    result = AbstractOperations.Call(Realm.ActiveVm, ret, JsValue.Object(_iterator), []);
                }
                catch (JsThrow)
                {
                    Fail(error);
                    return;
                }
            }

            Await(result, _ => Fail(error), _ => Fail(error));
        }

        /// <summary>%AsyncFromSyncIteratorPrototype%.next: every abrupt step
        /// becomes a rejected promise.</summary>
        private JsPromise SyncNext()
        {
            JsValue result;
            try
            {
                result = AbstractOperations.Call(Realm.ActiveVm, _next, JsValue.Object(_iterator), []);
                if (!result.IsObject)
                {
                    throw new JsThrow(Realm.NewTypeError("Iterator result is not an object"));
                }
            }
            catch (JsThrow ex)
            {
                return Rejected(ex.Value);
            }

            return SyncContinuation(result, closeOnRejection: true);
        }

        /// <summary>%AsyncFromSyncIteratorPrototype%.return with no argument.</summary>
        private JsPromise SyncReturn()
        {
            JsValue result;
            try
            {
                var ret = AbstractOperations.GetMethod(Realm.ActiveVm, JsValue.Object(_iterator), "return");
                if (ret.IsUndefined)
                {
                    var promise = new JsPromise(Realm.PromisePrototype);
                    PromiseCtor.Resolve(Realm, promise, IteratorIntrinsics.MakeResult(Realm, JsValue.Undefined, done: true));
                    return promise;
                }

                result = AbstractOperations.Call(Realm.ActiveVm, ret, JsValue.Object(_iterator), []);
                if (!result.IsObject)
                {
                    throw new JsThrow(Realm.NewTypeError("Iterator result is not an object"));
                }
            }
            catch (JsThrow ex)
            {
                return Rejected(ex.Value);
            }

            return SyncContinuation(result, closeOnRejection: false);
        }

        /// <summary>AsyncFromSyncIteratorContinuation: a promise for the result
        /// with its value awaited. With <paramref name="closeOnRejection"/>, a
        /// rejected value closes the sync iterator.</summary>
        private JsPromise SyncContinuation(JsValue result, bool closeOnRejection)
        {
            var vm = Realm.ActiveVm;
            bool done;
            JsPromise valueWrapper;
            try
            {
                done = AbstractOperations.IteratorComplete(vm, result);
                var value = AbstractOperations.IteratorValue(vm, result);
                try
                {
                    valueWrapper = (JsPromise)PromiseCtor.PromiseResolve(Realm, JsValue.Object(Realm.PromiseConstructor!), value).AsObject;
                }
                catch (JsThrow)
                {
                    if (!done && closeOnRejection)
                    {
                        CloseSyncIterator();
                    }

                    throw;
                }
            }
            catch (JsThrow ex)
            {
                return Rejected(ex.Value);
            }

            var wrapped = new JsPromise(Realm.PromisePrototype);
            var closeOnReject = !done && closeOnRejection;
            var onFulfilled = new JsNativeFunction(Realm, "", 1, (_, a) =>
            {
                PromiseCtor.Resolve(Realm, wrapped, IteratorIntrinsics.MakeResult(Realm, a.Length > 0 ? a[0] : JsValue.Undefined, done));
                return JsValue.Undefined;
            }, isConstructor: false);
            var onRejected = new JsNativeFunction(Realm, "", 1, (_, a) =>
            {
                if (closeOnReject)
                {
                    CloseSyncIterator();
                }

                PromiseCtor.Reject(Realm, wrapped, a.Length > 0 ? a[0] : JsValue.Undefined);
                return JsValue.Undefined;
            }, isConstructor: false);
            PromiseCtor.PerformPromiseThen(Realm, valueWrapper, JsValue.Object(onFulfilled), JsValue.Object(onRejected),
                PromiseCtor.NewPromiseCapability(Realm));
            return wrapped;
        }

        /// <summary>IteratorClose with a throw completion: errors from
        /// <c>return</c> are dropped in favour of the original error.</summary>
        private void CloseSyncIterator()
        {
            try
            {
                var ret = AbstractOperations.GetMethod(Realm.ActiveVm, JsValue.Object(_iterator), "return");
                if (!ret.IsUndefined)
                {
                    AbstractOperations.Call(Realm.ActiveVm, ret, JsValue.Object(_iterator), []);
                }
            }
            catch (JsThrow)
            {
            }
        }

        private JsPromise Rejected(JsValue error)
        {
            var promise = new JsPromise(Realm.PromisePrototype);
            PromiseCtor.Reject(Realm, promise, error);
            return promise;
        }
    }

    /// <summary>Array-like input. An abrupt completion rejects; there is no
    /// iterator to close.</summary>
    private sealed class FromAsyncArrayLikeRun : FromAsyncRun
    {
        private readonly JsObject _arrayLike;
        private readonly long _length;
        private readonly Action<JsValue> _accept;

        internal FromAsyncArrayLikeRun(JsRealm realm, JsPromise promise, JsValue mapFn, JsValue thisArg, JsObject target,
            JsObject arrayLike, long length)
            : base(realm, promise, mapFn, thisArg, target)
        {
            _arrayLike = arrayLike;
            _length = length;
            _accept = Accept;
        }

        internal override void Step()
        {
            if (Index >= _length)
            {
                Finish();
                return;
            }

            JsValue element;
            try
            {
                element = AbstractOperations.Get(Realm.ActiveVm, _arrayLike, IndexKey(Index));
            }
            catch (JsThrow ex)
            {
                Fail(ex.Value);
                return;
            }

            Await(element, _accept, Fail);
        }

        protected override void Abort(JsValue error) => Fail(error);
    }
}
