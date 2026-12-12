// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Jit;

namespace Starling.Js.Runtime;

/// <summary>The baseline JIT's entry point (<see cref="OnLoopBackEdge"/>) and
/// the helpers compiled loop code calls. Helpers that can throw run after the
/// compiled code has stored the throwing instruction's resume offset in
/// <see cref="CallFrame.Ip"/>.</summary>
public sealed partial class JsVm
{
    [ThreadStatic] private static JsValue[]? t_jitScratch;

    /// <summary>Which tiers run hot loops in this VM.</summary>
    internal JitMode JitMode { get; set; } = JitTier.DefaultMode;

    /// <summary>Called by the dispatch loop after it takes a backward jump.
    /// <paramref name="ip"/> is the loop header and <paramref name="backEdgeEnd"/>
    /// the offset after the jump. Counts the back-edge, compiles the loop when it
    /// is hot, and runs compiled code from the header. On return the cached
    /// dispatch state names the instruction where the interpreter resumes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnLoopBackEdge(CallFrame frame, int backEdgeEnd, ref int ip, ref int sp, ref int maxSp, ref JsValue[] stack)
    {
        var region = JitChunkState.For(frame.Chunk).GetOrAdd(ip);
        var tier = region.Tier;
        if (ReferenceEquals(tier, LoopTier.Disabled))
        {
            return;
        }

        var compiled = tier as CompiledLoop;
        if (compiled is null || backEdgeEnd > compiled.End)
        {
            if (JitMode != JitMode.Eager && ++region.BackEdges < JitTier.DefaultThreshold)
            {
                return;
            }

            compiled = CompileLoop(region, frame, ip, backEdgeEnd, sp, tier);
            if (compiled is null)
            {
                return;
            }
        }

        if (sp != compiled.EntrySp)
        {
            return;
        }

        frame.Ip = ip;
        frame.Sp = sp;
        frame.MaxSp = maxSp;
        region.Entries++;
        long result;
        try
        {
            result = compiled.HasCalls ? RunCompiledLoopWithCalls(compiled.Body, frame) : compiled.Body(this, frame, null);
        }
        catch (InvalidProgramException)
        {
            // Raised by the JIT before the method's first instruction runs, so
            // the interpreter state is unchanged.
            region.Tier = LoopTier.Disabled;
            return;
        }
        catch (JsThrow)
        {
            // Values above the entry depth are dead: a handler resets sp to its
            // try's base, which lies at or below the entry depth.
            frame.Sp = compiled.EntrySp;
            ip = frame.Ip;
            sp = frame.Sp;
            maxSp = frame.MaxSp;
            stack = frame.Stack;
            throw;
        }

        var resume = (int)result;
        var backEdges = (int)(result >> 32);
        if (resume < 0)
        {
            // Compile again for the values seen now, with wider representations.
            resume = ~resume;
            if (region.Typing > LocalTyping.Values)
            {
                region.Typing--;
            }

            region.Tier = LoopTier.Interpreted;
        }

        ip = resume;
        sp = frame.Sp;
        maxSp = frame.MaxSp;
        stack = frame.Stack;
        if (backEdges > 0)
        {
            region.EmptyEntries = 0;
        }
        else if (++region.EmptyEntries >= JitRegion.MaxEmptyEntries)
        {
            region.Tier = LoopTier.Disabled;
        }
    }

    private CompiledLoop? CompileLoop(JitRegion region, CallFrame frame, int header, int backEdgeEnd, int entrySp, LoopTier previous)
    {
        var end = previous is CompiledLoop old ? Math.Max(old.End, backEdgeEnd) : backEdgeEnd;
        CompiledLoopBody? body = null;
        var hasCalls = false;
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            if (RuntimeFeature.IsDynamicCodeCompiled && region.Compilations < JitRegion.MaxCompilations)
            {
                region.Compilations++;
                body = LoopCompiler.TryCompile(this, frame, header, end, entrySp, MaxStack, region.Typing, out hasCalls, out _);
            }
        }

        if (body is null)
        {
            region.Tier = LoopTier.Disabled;
            return null;
        }

        var compiled = new CompiledLoop(body, entrySp, end, hasCalls);
        region.Tier = compiled;
        return compiled;
    }

    // ----- Helpers called by compiled code -----

    /// <summary>Grows the frame's operand stack to hold <paramref name="sp"/>
    /// slots, sets <see cref="CallFrame.Sp"/> and returns the stack. The slots
    /// below the depth the region was entered with are already in place.</summary>
    internal static JsValue[] JitExitStack(CallFrame frame, int sp)
    {
        var stack = frame.Stack;
        while (sp > stack.Length)
        {
            GrowStack(frame, ref stack, frame.Sp, frame.MaxSp);
        }

        frame.Sp = sp;
        if (sp > frame.MaxSp)
        {
            frame.MaxSp = sp;
        }

        return stack;
    }

    internal void JitCheckAbort() => _runtime.AbortToken.ThrowIfCancellationRequested();

    internal JsObject JitTdzSentinel() => _runtime.Realm.TdzSentinel;

    internal JsThrow JitTdzError()
        => new(_runtime.Realm.NewReferenceError("Cannot access a lexical binding before initialization"));

    internal static JsValue JitReadUpvalue(IReadOnlyList<JsValue> upvalues, int index)
    {
        var upV = upvalues is JsValue[] array ? array[index] : upvalues[index];
        return upV.IsObject && upV.AsObject is Cell c ? c.Value : upV;
    }

    internal static Cell JitUpvalueCell(IReadOnlyList<JsValue> upvalues, int index)
        => (Cell)(upvalues is JsValue[] array ? array[index] : upvalues[index]).AsObject;

    /// <summary>The upvalue's cell. An upvalue that is not a cell, which
    /// <see cref="JitReadUpvalue"/> reads as itself, gets a new cell with its
    /// value, which reads the same.</summary>
    internal static Cell JitUpvalueCellOrValue(IReadOnlyList<JsValue> upvalues, int index)
    {
        var upV = upvalues is JsValue[] array ? array[index] : upvalues[index];
        return upV.IsObject && upV.AsObject is Cell c ? c : new Cell(upV);
    }

    internal static int JitToInt32(double d) => DoubleToInt32(d);

    internal JsValue JitNewObject() => JsValue.Object(_runtime.Realm.NewOrdinaryObject());

    internal JsValue JitNewArray() => JsValue.Object(new JsArray(_runtime.Realm));

    internal JsValue JitAdd(JsValue a, JsValue b) => JsAdd(a, b);

    /// <summary>A numeric or bitwise operator through the interpreter's own
    /// implementation. The scratch stack never grows, and the operator pops
    /// its operands before it can re-enter script, so nested use is safe.</summary>
    internal JsValue JitArith(CallFrame frame, Opcode op, JsValue a, JsValue b)
    {
        var scratch = t_jitScratch ??= new JsValue[4];
        scratch[0] = a;
        scratch[1] = b;
        var sp = 2;
        var maxSp = 2;
        ExecArith(op, frame, ref scratch, ref sp, ref maxSp);
        return TakeScratchResult(scratch);
    }

    internal JsValue JitArith(CallFrame frame, Opcode op, JsValue v)
    {
        var scratch = t_jitScratch ??= new JsValue[4];
        scratch[0] = v;
        var sp = 1;
        var maxSp = 1;
        ExecArith(op, frame, ref scratch, ref sp, ref maxSp);
        return TakeScratchResult(scratch);
    }

    /// <summary>A comparison, <c>instanceof</c> or <c>in</c> through the
    /// interpreter's own implementation; see <see cref="JitArith(CallFrame, Opcode, JsValue, JsValue)"/>.</summary>
    internal JsValue JitCompare(CallFrame frame, Opcode op, JsValue a, JsValue b)
    {
        var scratch = t_jitScratch ??= new JsValue[4];
        scratch[0] = a;
        scratch[1] = b;
        var sp = 2;
        var maxSp = 2;
        ExecCompare(op, frame, ref scratch, ref sp, ref maxSp);
        return TakeScratchResult(scratch);
    }

    internal bool JitCompareBool(CallFrame frame, Opcode op, JsValue a, JsValue b)
        => JitCompare(frame, op, a, b).AsBool;

    internal JsValue JitTypeOf(CallFrame frame, JsValue v)
    {
        var scratch = t_jitScratch ??= new JsValue[4];
        scratch[0] = v;
        var sp = 1;
        var maxSp = 1;
        ExecCompare(Opcode.TypeOf, frame, ref scratch, ref sp, ref maxSp);
        return TakeScratchResult(scratch);
    }

    /// <summary>Runs a cold opcode through <see cref="DispatchCold"/> on the
    /// scratch stack holding its <paramref name="pops"/> operands, and returns
    /// the value it pushes (undefined when it pushes none). Only for opcodes
    /// that pop every operand before they can re-enter script.</summary>
    internal JsValue JitCold(CallFrame frame, Opcode op, int operandIp, int pops, JsValue a, JsValue b)
    {
        var scratch = t_jitScratch ??= new JsValue[4];
        scratch[0] = a;
        scratch[1] = b;
        var ip = operandIp;
        var sp = pops;
        var maxSp = pops;
        DispatchCold(op, frame, ref scratch, frame.Locals, ref ip, ref sp, ref maxSp);
        return sp > 0 ? TakeScratchResult(scratch) : default;
    }

    private static JsValue TakeScratchResult(JsValue[] scratch)
    {
        var result = scratch[0];
        scratch[0] = default;
        scratch[1] = default;
        return result;
    }

    internal JsValue JitToStringValue(JsValue v)
        => v.Kind == JsValueKind.String ? v : JsValue.String(AbstractOperations.ToStringJs(this, v));

    internal static JsValue[] JitRentArgs(int count) => RentArgs(count);

    // ----- Globals: one helper per opcode -----

    internal bool JitReadGlobalNumber(string name, out double number)
    {
        var realm = _runtime.Realm;
        if (!realm.GlobalLexicals.ContainsKey(name) && realm.GlobalObject is JsGlobalObject global
            && !global.IsDeferred(name) && global.GetOwnPropertyDescriptor(name) is { IsAccessor: false, Value.IsNumber: true } data)
        {
            number = data.Value.AsNumber;
            return true;
        }

        number = default;
        return false;
    }

    internal JsValue JitLoadGlobal(CallFrame frame, int nameIdx) => LoadGlobalUnchecked(frame, nameIdx);

    internal JsValue JitLoadGlobalChecked(CallFrame frame, int nameIdx) => LoadGlobalChecked(frame, nameIdx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitStoreGlobal(CallFrame frame, int nameIdx, JsValue value) => StoreGlobal(frame, nameIdx, value);

    /// <summary>Reads the free identifier at <paramref name="nameIdx"/> when it
    /// names an own data property of the global object that no eval var or
    /// global lexical binding shadows, and says whether compiled code may keep
    /// it in a local: until its next helper call for a writable property, and
    /// for good for a non-writable, non-configurable one, which no script can
    /// change or shadow (§9.1.1.4.14). A non-configurable accessor whose native
    /// getter holds its result is kept, read-only, until the next helper call,
    /// since only host code clears the held result. Like the interpreter's first
    /// read, this installs a deferred intrinsic.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CachedGlobalKind JitReadGlobalBinding(CallFrame frame, int nameIdx, out JsValue value)
    {
        // Calls invalidate the local value, not necessarily the property's slot.
        if (frame.FrameVarStore is null
            && frame.Chunk.GlobalBindingCaches?[nameIdx] is GlobalPropertyCache property
            && JitTryReadGlobalProperty(property, _runtime.Realm, out value, out var flags)
            && (flags & PropertyDescriptor.WritableFlag) != 0)
        {
            return CachedGlobalKind.Writable;
        }

        return JitReadGlobalBindingSlow(frame, nameIdx, out value);
    }

    private CachedGlobalKind JitReadGlobalBindingSlow(CallFrame frame, int nameIdx, out JsValue value)
    {
        var name = (string)frame.Constants[nameIdx]!;
        var realm = _runtime.Realm;
        if (frame.FrameVarStore is null
            && (realm.GlobalLexicals.Count == 0 || !realm.GlobalLexicals.ContainsKey(name))
            && realm.GlobalObject is JsGlobalObject global
            && global.GetOwnPropertyDescriptor(name) is { } descriptor)
        {
            if (descriptor.IsAccessor)
            {
                if (!descriptor.Configurable
                    && descriptor.Getter is JsNativeFunction { Result: { } result }
                    && result.TryGet(out value))
                {
                    return CachedGlobalKind.HeldAccessor;
                }

                value = default;
                return CachedGlobalKind.Unavailable;
            }

            value = descriptor.Value;
            if (descriptor.Writable)
            {
                CacheGlobalProperty(frame.Chunk, nameIdx, realm, name);
                return CachedGlobalKind.Writable;
            }

            if (!descriptor.Configurable)
            {
                return CachedGlobalKind.Immutable;
            }
        }

        value = default;
        return CachedGlobalKind.Unavailable;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool JitTryReadGlobalProperty(GlobalPropertyCache property, JsRealm realm, out JsValue value, out byte flags)
    {
        if (ReferenceEquals(property.Realm, realm)
            && property.Layout == property.Properties.Layout
            && property.LexicalCount == realm.GlobalLexicals.Count)
        {
            ref var entry = ref property.Properties.EntryAt(property.Index);
            flags = entry.Flags;
            if ((flags & (PropertyMap.Live | PropertyDescriptor.AccessorFlag)) == PropertyMap.Live)
            {
                value = entry.Value;
                return true;
            }
        }

        flags = default;
        value = default;
        return false;
    }

    /// <summary>The hit of <see cref="LoadGlobalChecked"/> and
    /// <see cref="LoadGlobalUnchecked"/> for a data property of the global
    /// object or an initialized global lexical binding, through the chunk's
    /// cache entry for the name. False when that read would call a getter,
    /// throw or fill the cache; the compiled code then takes the helper.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool JitTryReadGlobalData(CallFrame frame, int nameIdx, out JsValue value)
    {
        if (frame.FrameVarStore is null && frame.Chunk.GlobalBindingCaches is { } caches)
        {
            var realm = _runtime.Realm;
            var cache = caches[nameIdx];
            if (cache is GlobalPropertyCache property)
            {
                if (JitTryReadGlobalProperty(property, realm, out value, out _))
                {
                    _lastLoadName = property.Name;
                    return true;
                }
            }
            else if (cache is GlobalLexicalCache lexical && ReferenceEquals(lexical.Realm, realm) && lexical.Binding.Initialized)
            {
                _lastLoadName = lexical.Name;
                value = lexical.Binding.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Records the global read that compiled code last made from a
    /// local, for the interpreter's "not a function" hints.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitNoteGlobalLoad(CallFrame frame, int nameIdx, JitLoopClosure closure)
        => _lastLoadName = nameIdx == JitLoopClosure.InlineNameIndex ? closure.InlineLastName : (string)frame.Constants[nameIdx]!;

    internal void JitNotePropertyLoad(string name) => _lastLoadName = name;

    internal bool JitAbortRequested() => _runtime.AbortToken.IsCancellationRequested;

    // ----- Property access -----
    // The cache hits repeat the checks of the LoadProperty and StoreProperty arms
    // of Dispatch and must stay in step with them. Misses share the arms'
    // out-of-line methods.

    internal JsValue JitLoadProperty(CallFrame frame, JsValue obj, int nameIdx, int cacheId)
    {
        var chunk = frame.Chunk;
        var name = (string)frame.Constants[nameIdx]!;
        _lastLoadName = name;
        if (obj.IsObject)
        {
            var o = obj.AsObject;
            if (cacheId == 0xFFFF)
            {
                return AbstractOperations.Get(this, o, name);
            }

            var sh = o.Shape;
            ref readonly var ic = ref chunk.Caches[cacheId];
            if (sh is not null && ReferenceEquals(sh, ic.Shape) && o.SupportsInlineCache)
            {
                if (ic.Kind == InlineCacheKind.OwnSlot)
                {
                    return o.ReadSlot(ic.Slot);
                }

                if (ReferenceEquals(o.Prototype, ic.Proto) && ic.Epoch == JsObject.ProtoEpoch)
                {
                    if (ic.Kind == InlineCacheKind.ProtoSlot)
                    {
                        return ic.Target!.ReadSlot(ic.Slot);
                    }

                    if (ic.Kind == InlineCacheKind.ProtoGetter)
                    {
                        return AbstractOperations.Call(this, JsValue.Object(ic.Target!), obj, Array.Empty<JsValue>());
                    }
                }
            }

            return LoadPropertyOutOfLine(chunk, cacheId, nameIdx, o, name);
        }

        if (obj.IsNullish)
        {
            throw new JsThrow(_runtime.Realm.NewTypeError(
                "Cannot read properties of " + NullishLabel(obj) + " (reading '" + name + "')"));
        }

        if (obj.IsString && name == "length")
        {
            return JsValue.Number(obj.StringLength);
        }

        if (obj.IsString && JsArray.IsArrayIndex(name, out _))
        {
            return AbstractOperations.Get(this, AbstractOperations.ToObject(_runtime.Realm, obj), name, obj);
        }

        var proto = PrimitivePrototype(obj);
        return proto is not null
            ? AbstractOperations.Get(this, proto, name, obj)
            : AbstractOperations.Get(this, AbstractOperations.ToObject(_runtime.Realm, obj), name, obj);
    }

    internal void JitStoreProperty(CallFrame frame, JsValue obj, JsValue value, int nameIdx, int cacheId)
    {
        var chunk = frame.Chunk;
        var name = (string)frame.Constants[nameIdx]!;
        if (obj.IsObject)
        {
            var o = obj.AsObject;
            var sh = o.Shape;
            if (cacheId != 0xFFFF && sh is not null && o.SupportsInlineCache)
            {
                ref readonly var ic = ref chunk.Caches[cacheId];
                if (ReferenceEquals(sh, ic.Shape))
                {
                    if (ic.Kind == InlineCacheKind.StoreSlot)
                    {
                        o.WriteSlot(ic.Slot, value);
                        return;
                    }

                    if (ic.Kind == InlineCacheKind.StoreAdd
                        && ReferenceEquals(o.Prototype, ic.Proto) && ic.Epoch == JsObject.ProtoEpoch
                        && !o.HasUnshadowedNames)
                    {
                        o.FastAdd(ic.NextShape!, ic.Slot, value);
                        return;
                    }
                }

                StorePropertyOutOfLine(chunk, cacheId, o, sh, name, value, frame.FrameStrict);
                return;
            }

            if (!AbstractOperations.Set(this, o, name, value) && frame.FrameStrict)
            {
                throw new JsThrow(_runtime.Realm.NewTypeError(
                    "Cannot assign to read-only property '" + name + "'"));
            }

            return;
        }

        if (obj.IsNullish)
        {
            throw new JsThrow(_runtime.Realm.NewTypeError(
                "Cannot set property '" + name + "' of " + NullishLabel(obj)));
        }

        StoreOnPrimitive(obj, JsPropertyKey.String(name), value, frame.FrameStrict);
    }

    /// <summary>The DefineAdd hit of the DefineDataProperty arm of Dispatch.
    /// Defining an own property does not read the prototype chain, so the
    /// hit needs no prototype check. False on a miss.</summary>
    internal static bool JitDefineAdd(CallFrame frame, JsValue obj, JsValue value, int cacheId)
    {
        var o = obj.AsObject;
        ref readonly var ic = ref frame.Chunk.Caches[cacheId];
        if (ReferenceEquals(o.Shape, ic.Shape) && ic.Kind == InlineCacheKind.DefineAdd
            && o.SupportsInlineCache && !o.HasUnshadowedNames)
        {
            o.FastAdd(ic.NextShape!, ic.Slot, value);
            return true;
        }

        return false;
    }

    internal void JitDefineDataProperty(CallFrame frame, JsValue obj, JsValue value, int nameIdx, int cacheId)
        => DefineDataPropertyOutOfLine(frame.Chunk, cacheId, obj.AsObject, (string)frame.Constants[nameIdx]!, value);

    /// <summary>The ForOfStep hit: steps the record in
    /// <paramref name="handle"/> when it holds a built-in Array iterator with
    /// the realm's original <c>next</c> (the guard of
    /// <see cref="IteratorSteps.StepValue"/>) and the step reads a plain
    /// element or finds the iterator done. 1 with the value, 0 when done (the
    /// record is then Done), -1 with nothing changed otherwise.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int JitForOfStepPlain(JsValue handle, out JsValue value)
    {
        ref var record = ref ((JsIteratorRecordHandle)handle.AsObject).Record;
        if (record.Iterator.IsObject && record.Iterator.AsObject is JsArrayIterator iterator
            && record.NextMethod.IsObject && ReferenceEquals(record.NextMethod.AsObject, _runtime.Realm.ArrayIteratorNext))
        {
            var step = iterator.TryStepPlain(out value);
            if (step == 0)
            {
                record = record with { Done = true };
            }

            return step;
        }

        value = default;
        return -1;
    }

    /// <summary>The ForOfStep miss: <see cref="IteratorSteps.StepValue"/> on
    /// a built-in Array iterator with the realm's original <c>next</c>, which
    /// may read the prototype chain or throw, or a compiled generator step
    /// (<see cref="TryResumeCompiledGenerator"/>). 1 with the value, 0 when
    /// done, -1 for any other step, which the interpreter runs. A generator
    /// may then have run part of the step; it stays parked to finish it.</summary>
    internal int JitForOfStep(JsValue handle, out JsValue value)
    {
        var loop = (JsIteratorRecordHandle)handle.AsObject;
        ref var record = ref loop.Record;
        if (record.Iterator.IsObject && record.NextMethod.IsObject)
        {
            var next = record.NextMethod.AsObject;
            switch (record.Iterator.AsObject)
            {
                case JsArrayIterator when ReferenceEquals(next, _runtime.Realm.ArrayIteratorNext):
                    return IteratorSteps.StepValue(_runtime.Realm, this, ref record, out value) ? 1 : 0;
                case JsGenerator gen when ReferenceEquals(next, _runtime.Realm.GeneratorNext):
                    return TryResumeCompiledGenerator(gen, JsValue.Undefined, caller: null, loop, out value) ? 1 : -1;
            }
        }

        value = default;
        return -1;
    }

    internal JsValue JitLoadComputed(JsValue obj, JsValue key)
    {
        if (TryLoadIndexed(obj, key, out var indexed))
        {
            return indexed;
        }

        if (obj.IsNullish)
        {
            throw new JsThrow(_runtime.Realm.NewTypeError(
                "Cannot read properties of " + NullishLabel(obj) + " (reading computed key)"));
        }

        var propertyKey = AbstractOperations.ToPropertyKey(this, key);
        return obj.IsObject
            ? AbstractOperations.Get(this, obj.AsObject, propertyKey)
            : AbstractOperations.Get(this, AbstractOperations.ToObject(_runtime.Realm, obj), propertyKey, obj);
    }

    internal void JitStoreComputed(CallFrame frame, JsValue obj, JsValue key, JsValue value)
    {
        if (TryStoreIndexed(obj, key, value))
        {
            return;
        }

        var pk = AbstractOperations.ToPropertyKey(this, key);
        if (obj.IsNullish)
        {
            throw new JsThrow(_runtime.Realm.NewTypeError(
                "Cannot set property '" + pk + "' of " + NullishLabel(obj)));
        }

        if (obj.IsObject)
        {
            if (!AbstractOperations.Set(this, obj.AsObject, pk, value) && frame.FrameStrict)
            {
                throw new JsThrow(_runtime.Realm.NewTypeError(
                    "Cannot assign to read-only property '" + pk + "'"));
            }
        }
        else
        {
            StoreOnPrimitive(obj, pk, value, frame.FrameStrict);
        }
    }
}
