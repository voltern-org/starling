// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>§7.4.8 IteratorStepValue with a fast path for the built-in
/// iterators.</summary>
/// <remarks>
/// When the record's cached <c>next</c> is the realm's original
/// %ArrayIteratorPrototype%, %StringIteratorPrototype%, %MapIteratorPrototype%,
/// %SetIteratorPrototype% or %GeneratorPrototype% <c>next</c>, and the
/// iterator is that kind, the step runs the method's own steps. The method
/// would return a fresh result object with own data properties
/// <c>value</c> and <c>done</c> (§7.4.14), so reading them runs no user code,
/// and skipping the object and the call is unobservable.
/// </remarks>
internal static class IteratorSteps
{
    /// <summary>§7.4.8 IteratorStepValue: true with the next value, or false
    /// when the iterator is done. A throw from <c>next</c> or from reading
    /// <c>done</c> or <c>value</c> marks the record done, so a surrounding
    /// IteratorClose does not call <c>return</c>.</summary>
    internal static bool StepValue(JsRealm realm, JsVm? vm, ref IteratorRecord record, out JsValue value)
        => Step(realm, vm, ref record, readDoneValue: false, out value);

    /// <summary>The step of §27.1.6.2.1 %AsyncFromSyncIteratorPrototype%.next:
    /// <see cref="StepValue"/>, except that a done result's <c>value</c> is
    /// read too, because §27.1.6.4 AsyncFromSyncIteratorContinuation awaits it
    /// whether or not the iterator is done.</summary>
    internal static bool StepWithDoneValue(JsRealm realm, JsVm? vm, ref IteratorRecord record, out JsValue value)
        => Step(realm, vm, ref record, readDoneValue: true, out value);

    private static bool Step(JsRealm realm, JsVm? vm, ref IteratorRecord record, bool readDoneValue, out JsValue value)
    {
        bool hasValue;
        try
        {
            hasValue = TryBuiltinStep(realm, vm, record, readDoneValue, out value, out var handled)
                || (!handled && GenericStep(realm, vm, record, readDoneValue, out value));
        }
        catch
        {
            record = record with { Done = true };
            throw;
        }

        if (!hasValue)
        {
            record = record with { Done = true };
        }

        return hasValue;
    }

    /// <summary>Whether §7.4.11 IteratorClose would find no <c>return</c>
    /// method: the iterator is a built-in Array, Map, Set or String iterator
    /// without own string-keyed properties, and no object on its prototype
    /// chain has a <c>return</c> key. Adding a string key to an object used as
    /// a prototype or relinking one bumps <see cref="JsObject.ProtoEpoch"/>,
    /// so a chain checked at the current epoch still has no such key. Writes
    /// to an existing key do not bump it, so the chain must lack the key, not
    /// only hold undefined.</summary>
    internal static bool LacksReturnMethod(JsRealm realm, JsValue iterator)
    {
        if (!iterator.IsObject
            || iterator.AsObject is not (JsArrayIterator or JsMapIterator or JsSetIterator or JsStringIterator)
            || iterator.AsObject.Shape is not { SlotCount: 0 }
            || iterator.AsObject.Prototype is not { } proto)
        {
            return false;
        }

        var epoch = Volatile.Read(ref JsObject.ProtoEpoch);
        if (realm.NoReturnChain is { } checkedChain && ReferenceEquals(checkedChain.Prototype, proto)
            && checkedChain.Epoch == epoch)
        {
            return true;
        }

        for (var o = proto; o is not null; o = o.Prototype)
        {
            if (!o.SupportsInlineCache || o.HasUnshadowedNames || o.GetOwnPropertyDescriptor("return") is not null)
            {
                return false;
            }
        }

        realm.NoReturnChain = new NoReturnChain(proto, epoch);
        return true;
    }

    private static bool GenericStep(JsRealm realm, JsVm? vm, IteratorRecord record, bool readDoneValue, out JsValue value)
    {
        var result = AbstractOperations.IteratorNext(realm, vm, record);
        if (AbstractOperations.IteratorComplete(vm, result))
        {
            value = readDoneValue ? AbstractOperations.IteratorValue(vm, result) : JsValue.Undefined;
            return false;
        }

        value = AbstractOperations.IteratorValue(vm, result);
        return true;
    }

    /// <summary>Steps a built-in iterator whose <c>next</c> is original.
    /// <paramref name="handled"/> is false when the record does not qualify
    /// and the caller must take the generic step.</summary>
    private static bool TryBuiltinStep(JsRealm realm, JsVm? vm, IteratorRecord record, bool readDoneValue, out JsValue value, out bool handled)
    {
        handled = true;
        if (record.NextMethod.IsObject && record.Iterator.IsObject)
        {
            var next = record.NextMethod.AsObject;
            switch (record.Iterator.AsObject)
            {
                case JsArrayIterator array when ReferenceEquals(next, realm.ArrayIteratorNext):
                    return array.TryNext(realm, out value);
                case JsMapIterator map when ReferenceEquals(next, realm.MapIteratorNext):
                    return map.TryNext(realm, out value);
                case JsSetIterator set when ReferenceEquals(next, realm.SetIteratorNext):
                    return set.TryNext(realm, out value);
                case JsStringIterator str when ReferenceEquals(next, realm.StringIteratorNext):
                    return str.TryNext(out value);
                case JsGenerator gen when ReferenceEquals(next, realm.GeneratorNext):
                    if (vm is not null && vm.TryResumeCompiledGenerator(gen, JsValue.Undefined, caller: null, loop: null, out value))
                    {
                        return true;
                    }

                    switch (GeneratorIntrinsics.ResumeNext(realm, gen, JsValue.Undefined, out value))
                    {
                        case GeneratorStep.Yield:
                            return true;
                        case GeneratorStep.Done:
                            if (!readDoneValue)
                            {
                                value = JsValue.Undefined;
                            }

                            return false;
                        default:
                            // yield* passed the inner result object on: read it
                            // as IteratorComplete and IteratorValue would.
                            if (AbstractOperations.IteratorComplete(vm, value))
                            {
                                value = readDoneValue ? AbstractOperations.IteratorValue(vm, value) : JsValue.Undefined;
                                return false;
                            }

                            value = AbstractOperations.IteratorValue(vm, value);
                            return true;
                    }
            }
        }

        handled = false;
        value = JsValue.Undefined;
        return false;
    }
}

/// <summary>A prototype whose chain had no <c>return</c> key at
/// <see cref="Epoch"/>; see <see cref="IteratorSteps.LacksReturnMethod"/>.</summary>
internal sealed record NoReturnChain(JsObject Prototype, int Epoch);
