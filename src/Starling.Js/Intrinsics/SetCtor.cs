using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §24.2 The Set constructor + Set.prototype + %SetIteratorPrototype%.
/// Includes the ES2025 (Stage 4) set-theoretic methods: union, intersection,
/// difference, symmetricDifference, isSubsetOf, isSupersetOf, isDisjointFrom.
/// </summary>
/// <remarks>
/// <para>The set-method "other" argument is a <i>SetLike</i> per spec — an
/// object exposing <c>size</c> (number), <c>has</c> (callable), and
/// <c>keys</c> (callable returning an iterator). We probe those three slots
/// up front and surface a TypeError if any are missing/incorrect, then
/// dispatch into the matching algorithm.</para>
/// </remarks>
public static class SetCtor
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.SetPrototype;
        var iterProto = realm.SetIteratorPrototype;

        // §24.2.1.1 Set([iterable]). §24.2.1.1 step 1: requires `new`.
        var ctor = new JsNativeFunction(realm, "Set", length: 0,
            (newTarget, args) =>
            {
                if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
                {
                    throw new JsThrow(realm.NewTypeError("Constructor Set requires 'new'"));
                }

                var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, r => r.SetPrototype);
                return JsValue.Object(Construct(realm, instProto, args));
            },
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));

        var speciesGetter = new JsNativeFunction(realm, "get [Symbol.species]", 0,
            (thisV, _) => thisV, isConstructor: false);
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(speciesGetter, null, enumerable: false, configurable: true));

        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Set"), writable: false, enumerable: false, configurable: true));

        var sizeGetter = new JsNativeFunction(realm, "get size", 0,
            (thisV, _) => JsValue.Number(ThisSet(realm, thisV).Count), isConstructor: false);
        proto.DefineOwnProperty("size",
            PropertyDescriptor.Accessor(sizeGetter, null, enumerable: false, configurable: true));

        IntrinsicHelpers.DefineMethod(realm, proto, "add", 1, (thisV, args) =>
        {
            ThisSet(realm, thisV).Add(args.Length > 0 ? args[0] : JsValue.Undefined);
            return thisV;
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "has", 1, (thisV, args) =>
            JsValue.Boolean(ThisSet(realm, thisV).Has(args.Length > 0 ? args[0] : JsValue.Undefined)));
        IntrinsicHelpers.DefineMethod(realm, proto, "delete", 1, (thisV, args) =>
            JsValue.Boolean(ThisSet(realm, thisV).Delete(args.Length > 0 ? args[0] : JsValue.Undefined)));
        IntrinsicHelpers.DefineMethod(realm, proto, "clear", 0, (thisV, _) =>
        {
            ThisSet(realm, thisV).Clear();
            return JsValue.Undefined;
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "forEach", 1, (thisV, args) => ForEach(realm, thisV, args));

        var values = IntrinsicHelpers.DefineMethod(realm, proto, "values", 0, (thisV, _) =>
            JsValue.Object(new JsSetIterator(realm, ThisSet(realm, thisV), SetIteratorKind.Value)));
        // §24.2.3.8: Set.prototype.keys is the same function as values.
        proto.DefineOwnProperty("keys",
            PropertyDescriptor.BuiltinMethod(JsValue.Object(values)));
        IntrinsicHelpers.DefineMethod(realm, proto, "entries", 0, (thisV, _) =>
            JsValue.Object(new JsSetIterator(realm, ThisSet(realm, thisV), SetIteratorKind.KeyAndValue)));
        // §24.2.3.11 [@@iterator] is the same function as values.
        proto.DefineOwnProperty(SymbolCtor.Iterator,
            PropertyDescriptor.BuiltinMethod(JsValue.Object(values)));

        // -------- ES2025 set-theoretic operations.
        IntrinsicHelpers.DefineMethod(realm, proto, "union", 1, (thisV, args) => Union(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "intersection", 1, (thisV, args) => Intersection(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "difference", 1, (thisV, args) => Difference(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "symmetricDifference", 1, (thisV, args) => SymmetricDifference(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "isSubsetOf", 1, (thisV, args) => IsSubsetOf(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "isSupersetOf", 1, (thisV, args) => IsSupersetOf(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "isDisjointFrom", 1, (thisV, args) => IsDisjointFrom(realm, thisV, args));

        // -------- %SetIteratorPrototype%
        var iterNext = new JsNativeFunction(realm, "next", 0,
            (thisV, _) => SetIteratorNext(realm, thisV), isConstructor: false);
        iterNext.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String("next"), writable: false, enumerable: false, configurable: true));
        iterProto.DefineOwnProperty("next",
            PropertyDescriptor.BuiltinMethod(JsValue.Object(iterNext)));
        realm.SetIteratorNext = iterNext;
        iterProto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Set Iterator"), writable: false, enumerable: false, configurable: true));

        realm.SetConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("Set",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static JsSet Construct(JsRealm realm, JsObject instProto, JsValue[] args)
    {
        var set = new JsSet(realm);
        if (!ReferenceEquals(instProto, realm.SetPrototype))
        {
            set.SetPrototypeOf(instProto);
        }

        if (args.Length == 0 || args[0].IsNullish)
        {
            return set;
        }

        var adder = AbstractOperations.Get(realm.ActiveVm, set, "add");
        if (!AbstractOperations.IsCallable(adder))
        {
            throw new JsThrow(realm.NewTypeError("Set constructor add method is not callable"));
        }

        var iterable = args[0];
        var record = AbstractOperations.GetIterator(realm, realm.ActiveVm, iterable);
        while (true)
        {
            var next = AbstractOperations.IteratorStep(realm, realm.ActiveVm, ref record);
            if (next is null)
            {
                break;
            }

            // §7.4.8 IteratorStepValue: a throwing `value` getter ends the
            // iteration without closing the iterator.
            var value = AbstractOperations.IteratorValue(realm.ActiveVm, next.Value);
            try
            {
                AbstractOperations.Call(realm.ActiveVm, adder, JsValue.Object(set), new[] { value });
            }
            catch
            {
                AbstractOperations.IteratorClose(realm.ActiveVm, record, isThrowing: true);
                throw;
            }
        }
        return set;
    }

    private static JsSet ThisSet(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is JsSet s)
        {
            return s;
        }

        throw new JsThrow(realm.NewTypeError("Set.prototype method called on incompatible receiver"));
    }

    private static JsValue SetIteratorNext(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsSetIterator it)
        {
            throw new JsThrow(realm.NewTypeError("Set Iterator.prototype.next called on incompatible receiver"));
        }

        return it.Next(realm);
    }

    private static JsValue ForEach(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var set = ThisSet(realm, thisV);
        if (args.Length == 0 || !AbstractOperations.IsCallable(args[0]))
        {
            throw new JsThrow(realm.NewTypeError("Set.prototype.forEach requires a callback"));
        }

        var cb = args[0];
        var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
        foreach (var v in set.LiveValues())
        {
            AbstractOperations.Call(realm.ActiveVm, cb, thisArg, new[] { v, v, thisV });
        }
        return JsValue.Undefined;
    }

    // ------------------------------------------------------------------
    //                         Set-theoretic algorithms
    // ------------------------------------------------------------------

    /// <summary>§24.2.1.2 GetSetRecord — resolves the SetLike contract.</summary>
    private readonly struct SetRecord
    {
        public readonly JsObject Other;
        public readonly double Size;
        public readonly JsValue HasFn;
        public readonly JsValue KeysFn;
        public SetRecord(JsObject other, double size, JsValue has, JsValue keys)
        {
            Other = other; Size = size; HasFn = has; KeysFn = keys;
        }
    }

    private static SetRecord GetSetRecord(JsRealm realm, JsValue other)
    {
        if (!other.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("set-like argument must be an object"));
        }

        var vm = realm.ActiveVm;
        var obj = other.AsObject;
        var numSize = AbstractOperations.ToNumber(realm, AbstractOperations.Get(vm, obj, "size"));
        if (double.IsNaN(numSize))
        {
            throw new JsThrow(realm.NewTypeError("set-like.size must be a number"));
        }

        var size = AbstractOperations.IntegerOrInfinity(numSize);
        if (size < 0)
        {
            throw new JsThrow(realm.NewRangeError("set-like.size must not be negative"));
        }

        var has = AbstractOperations.Get(vm, obj, "has");
        if (!AbstractOperations.IsCallable(has))
        {
            throw new JsThrow(realm.NewTypeError("set-like.has must be callable"));
        }

        var keys = AbstractOperations.Get(vm, obj, "keys");
        if (!AbstractOperations.IsCallable(keys))
        {
            throw new JsThrow(realm.NewTypeError("set-like.keys must be callable"));
        }

        return new SetRecord(obj, size, has, keys);
    }

    private static IteratorRecord OpenKeysIterator(JsRealm realm, SetRecord rec)
    {
        var iter = AbstractOperations.Call(realm.ActiveVm, rec.KeysFn, JsValue.Object(rec.Other), Array.Empty<JsValue>());
        if (!iter.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("set-like.keys() did not return an object"));
        }

        var next = AbstractOperations.Get(realm.ActiveVm, iter.AsObject, "next");
        return new IteratorRecord(iter, next, Done: false);
    }

    /// <summary>§7.4.8 IteratorStepValue; returns false when the iterator is done.</summary>
    private static bool StepValue(JsRealm realm, ref IteratorRecord record, out JsValue value)
    {
        var next = AbstractOperations.IteratorStep(realm, realm.ActiveVm, ref record);
        if (next is null)
        {
            value = JsValue.Undefined;
            return false;
        }

        value = AbstractOperations.IteratorValue(realm.ActiveVm, next.Value);
        return true;
    }

    private static bool OtherHas(JsRealm realm, SetRecord rec, JsValue v)
        => JsValue.ToBoolean(AbstractOperations.Call(realm.ActiveVm, rec.HasFn, JsValue.Object(rec.Other), new[] { v }));

    private static JsSet Copy(JsRealm realm, JsSet source)
    {
        var result = new JsSet(realm);
        foreach (var v in source.LiveValues())
        {
            result.Add(v);
        }

        return result;
    }

    // The spec walks O.[[SetData]] by index and rereads its length after every
    // `has` call, so elements that the callback appends are visited too.
    private static bool NextLive(JsSet set, ref int index, out JsValue value)
    {
        while (index < set.SlotCount)
        {
            if (set.TryGetSlot(index++, out value))
            {
                return true;
            }
        }

        value = JsValue.Undefined;
        return false;
    }

    private static JsValue Union(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var record = OpenKeysIterator(realm, rec);
        var result = Copy(realm, self);
        while (StepValue(realm, ref record, out var v))
        {
            result.Add(v);
        }

        return JsValue.Object(result);
    }

    private static JsValue Intersection(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var result = new JsSet(realm);
        if (self.Count <= rec.Size)
        {
            var index = 0;
            while (NextLive(self, ref index, out var v))
            {
                if (OtherHas(realm, rec, v))
                {
                    result.Add(v);
                }
            }
        }
        else
        {
            var record = OpenKeysIterator(realm, rec);
            while (StepValue(realm, ref record, out var v))
            {
                if (self.Has(v))
                {
                    result.Add(v);
                }
            }
        }

        return JsValue.Object(result);
    }

    private static JsValue Difference(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var result = Copy(realm, self);
        if (self.Count <= rec.Size)
        {
            // Walk the copy, not O: the callback may mutate O.
            foreach (var v in result.LiveValues().ToArray())
            {
                if (OtherHas(realm, rec, v))
                {
                    result.Delete(v);
                }
            }
        }
        else
        {
            var record = OpenKeysIterator(realm, rec);
            while (StepValue(realm, ref record, out var v))
            {
                result.Delete(v);
            }
        }

        return JsValue.Object(result);
    }

    private static JsValue SymmetricDifference(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var record = OpenKeysIterator(realm, rec);
        var result = Copy(realm, self);
        while (StepValue(realm, ref record, out var v))
        {
            // Membership in O decides, not membership in the result.
            if (self.Has(v))
            {
                result.Delete(v);
            }
            else
            {
                result.Add(v);
            }
        }

        return JsValue.Object(result);
    }

    private static JsValue IsSubsetOf(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        if (self.Count > rec.Size)
        {
            return JsValue.False;
        }

        var index = 0;
        while (NextLive(self, ref index, out var v))
        {
            if (!OtherHas(realm, rec, v))
            {
                return JsValue.False;
            }
        }

        return JsValue.True;
    }

    private static JsValue IsSupersetOf(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        if (self.Count < rec.Size)
        {
            return JsValue.False;
        }

        var record = OpenKeysIterator(realm, rec);
        while (StepValue(realm, ref record, out var v))
        {
            if (!self.Has(v))
            {
                AbstractOperations.IteratorClose(realm.ActiveVm, record);
                return JsValue.False;
            }
        }

        return JsValue.True;
    }

    private static JsValue IsDisjointFrom(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var self = ThisSet(realm, thisV);
        var rec = GetSetRecord(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        if (self.Count <= rec.Size)
        {
            var index = 0;
            while (NextLive(self, ref index, out var v))
            {
                if (OtherHas(realm, rec, v))
                {
                    return JsValue.False;
                }
            }
        }
        else
        {
            var record = OpenKeysIterator(realm, rec);
            while (StepValue(realm, ref record, out var v))
            {
                if (self.Has(v))
                {
                    AbstractOperations.IteratorClose(realm.ActiveVm, record);
                    return JsValue.False;
                }
            }
        }

        return JsValue.True;
    }
}
