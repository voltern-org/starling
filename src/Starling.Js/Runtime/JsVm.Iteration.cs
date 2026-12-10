// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>Iteration opcode arms, out of line so their locals do not enlarge
/// the dispatch loop's native frame.</summary>
public sealed partial class JsVm
{
    /// <summary><see cref="Bytecode.Opcode.ForOfStep"/>: steps the record in
    /// the loop's handle local and pushes the next value. False when the
    /// iterator is done.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ExecForOfStep(CallFrame frame, JsValue handleValue, ref JsValue[] stack, ref int sp, ref int maxSp)
    {
        var handle = (JsIteratorRecordHandle)handleValue.AsObject;
        if (!IteratorSteps.StepValue(_runtime.Realm, this, ref handle.Record, out var value))
        {
            return false;
        }

        Push(frame, ref stack, ref sp, ref maxSp, value);
        return true;
    }

    /// <summary><see cref="Bytecode.Opcode.IteratorBindNext"/>: §8.6.3
    /// IteratorBindingInitialization for one array-pattern element. Pops the
    /// record handle (the compiler reloads it from a local for each element).
    /// Once the record is Done, further elements bind undefined without
    /// calling next() again.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExecIteratorBindNext(CallFrame frame, ref JsValue[] stack, ref int sp, ref int maxSp)
    {
        var handle = PopRecordHandle(stack, ref sp);
        if (handle.Record.Done
            || !IteratorSteps.StepValue(_runtime.Realm, this, ref handle.Record, out var value))
        {
            value = JsValue.Undefined;
        }

        Push(frame, ref stack, ref sp, ref maxSp, value);
    }

    /// <summary><see cref="Bytecode.Opcode.RestObject"/>: §14.3.3.3
    /// RestBindingInitialization. Pops the excluded keys and the source and
    /// pushes a new object holding the source's other own enumerable
    /// properties (§7.3.25 CopyDataProperties).</summary>
    private void ExecRestObject(CallFrame frame, int excludedCount, ref JsValue[] stack, ref int sp, ref int maxSp)
    {
        var excluded = new JsPropertyKey[excludedCount];
        for (var i = 0; i < excludedCount; i++)
        {
            excluded[i] = AbstractOperations.ToPropertyKey(this, Pop(stack, ref sp));
        }

        var src = Pop(stack, ref sp);
        var result = _runtime.Realm.NewOrdinaryObject();
        if (!src.IsNullish)
        {
            var srcObj = src.IsObject ? src.AsObject : AbstractOperations.ToObject(_runtime.Realm, src);
            if (excludedCount > 8 || !TryCopyShapeDataProperties(result, srcObj, excluded))
            {
                // Walk [[OwnPropertyKeys]] (strings and symbols, in proxy-trap
                // order), consult each key's own descriptor (an observable trap
                // on proxies), and read values through [[Get]] so getters run.
                var excludedSet = excludedCount > 8 ? new HashSet<JsPropertyKey>(excluded) : null;
                foreach (var key in new List<JsPropertyKey>(srcObj.OwnPropertyKeys))
                {
                    if (excludedSet?.Contains(key) ?? System.Array.IndexOf(excluded, key) >= 0)
                    {
                        continue;
                    }

                    if (srcObj.GetOwnPropertyDescriptor(key) is { Enumerable: true })
                    {
                        result.DefineOwnProperty(key, PropertyDescriptor.Data(
                            AbstractOperations.Get(this, srcObj, key),
                            writable: true, enumerable: true, configurable: true));
                    }
                }
            }
        }

        Push(frame, ref stack, ref sp, ref maxSp, JsValue.Object(result));
    }

    /// <summary>§7.3.25 CopyDataProperties from an ordinary object whose own
    /// properties are all string-keyed data properties in its shape, none an
    /// array index. Its [[OwnPropertyKeys]] is then the shape's creation
    /// order, and reading each descriptor and value runs no user code. False,
    /// with nothing copied, when the source needs the generic steps.</summary>
    private static bool TryCopyShapeDataProperties(JsObject target, JsObject source, JsPropertyKey[] excluded)
    {
        if (source.GetType() != typeof(JsObject) || !source.SupportsInlineCache || source.HasUnshadowedNames
            || source.Shape is not { } shape
            || !System.Linq.Enumerable.TryGetNonEnumeratedCount(source.SymbolKeys, out var symbolCount)
            || symbolCount != 0)
        {
            return false;
        }

        var keys = shape.OrderedKeys();
        foreach (var key in keys)
        {
            if (JsArray.IsArrayIndex(key, out _))
            {
                return false;
            }
        }

        var props = shape.OrderedProps();
        for (var i = 0; i < keys.Count; i++)
        {
            if (!props[i].Enumerable || IsExcluded(excluded, keys[i]))
            {
                continue;
            }

            target.DefineOwnProperty(keys[i], PropertyDescriptor.Data(
                source.ReadSlot(props[i].Slot), writable: true, enumerable: true, configurable: true));
        }

        return true;
    }

    private static bool IsExcluded(JsPropertyKey[] excluded, string key)
    {
        foreach (var k in excluded)
        {
            if (k.IsString && string.Equals(k.AsString, key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static JsIteratorRecordHandle PopRecordHandle(JsValue[] stack, ref int sp)
    {
        var top = Pop(stack, ref sp);
        if (!top.IsObject || top.AsObject is not JsIteratorRecordHandle handle)
        {
            throw new InvalidOperationException("expected an iterator-record handle on the stack");
        }

        return handle;
    }
}
