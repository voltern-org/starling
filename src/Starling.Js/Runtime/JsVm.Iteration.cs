// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>Iteration opcode arms, out of line so their locals do not enlarge
/// the dispatch loop's native frame.</summary>
public sealed partial class JsVm
{
    /// <summary><see cref="Bytecode.Opcode.ForOfStep"/>: steps the record in
    /// the loop's handle local and pushes the next value. A parked generator
    /// with the original <c>next</c> runs its compiled body when it has one,
    /// or else becomes the current frame, and its next yield or return
    /// finishes the step.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ForOfStepOutcome ExecForOfStep(CallFrame frame, JsValue handleValue, int ip,
        ref JsValue[] stack, ref int sp, ref int maxSp)
    {
        var handle = (JsIteratorRecordHandle)handleValue.AsObject;
        var realm = _runtime.Realm;
        if (handle.Record.Iterator.IsObject && handle.Record.Iterator.AsObject is JsGenerator gen
            && handle.Record.NextMethod.IsObject && ReferenceEquals(handle.Record.NextMethod.AsObject, realm.GeneratorNext))
        {
            frame.Ip = ip;
            if (TryResumeCompiledGenerator(gen, JsValue.Undefined, frame, handle, out var yielded))
            {
                Push(frame, ref stack, ref sp, ref maxSp, yielded);
                return ForOfStepOutcome.Value;
            }

            if (TryResumeGeneratorInline(gen, JsValue.Undefined, frame, ip, sp, maxSp, FrameDisposition.InlineForOfStep))
            {
                return ForOfStepOutcome.Resumed;
            }
        }

        if (!IteratorSteps.StepValue(realm, this, ref handle.Record, out var value))
        {
            return ForOfStepOutcome.Done;
        }

        Push(frame, ref stack, ref sp, ref maxSp, value);
        return ForOfStepOutcome.Value;
    }

    /// <summary>A <c>CallMethod</c> of the realm's original
    /// %GeneratorPrototype%.next on a parked generator: runs its compiled
    /// body when it has one, or else makes the generator's frame current, as
    /// a trampolined call does. False, with nothing
    /// consumed, when the call must take the native path.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryResumeGeneratorNext(JsValue receiver, JsValue[] args, CallFrame caller, int ip, int sp, int maxSp)
    {
        if (!receiver.IsObject || receiver.AsObject is not JsGenerator gen)
        {
            return false;
        }

        var sent = args.Length > 0 ? args[0] : JsValue.Undefined;
        caller.Ip = ip;
        caller.Sp = sp;
        caller.MaxSp = maxSp;
        if (TryResumeCompiledGenerator(gen, sent, caller, loop: null, out var yielded))
        {
            // The caller stays current and reloads its state from the frame.
            PushFrame(caller, IteratorIntrinsics.MakeResult(_runtime.Realm, yielded, done: false));
            ReturnArgs(args);
            return true;
        }

        if (!TryResumeGeneratorInline(gen, sent, caller, ip, sp, maxSp, FrameDisposition.InlineGeneratorNext))
        {
            return false;
        }

        ReturnArgs(args);
        return true;
    }

    /// <summary>§27.5.3.3 GeneratorResume for a generator parked at a plain
    /// <c>yield</c>: pushes <paramref name="sent"/> as the yield's value and
    /// links the parked frame above <paramref name="caller"/>. The first
    /// resume, a resume inside <c>yield*</c> and a generator another VM runs
    /// take the native path, which also raises the already-running error.</summary>
    private bool TryResumeGeneratorInline(JsGenerator gen, JsValue sent, CallFrame caller,
        int ip, int sp, int maxSp, FrameDisposition disposition)
    {
        var suspension = gen.Frame;
        if (gen.Done || !gen.Started || suspension.Parked is not { } parked
            || suspension.ResumeAction != ContinuationResumeAction.PushResume
            || !ReferenceEquals(suspension.Vm, this) || t_frameDepth >= MaxFrameDepth
            || !gen.TryEnterResume())
        {
            return false;
        }

        suspension.ClearContinuation();
        PushFrame(parked, sent);
        caller.Ip = ip;
        caller.Sp = sp;
        caller.MaxSp = maxSp;
        parked.Caller = caller;
        parked.IsBarrier = false;
        parked.Disposition = disposition;
        parked.JitBase = Jit.JitFrameStack.Current?.Depth ?? 0;
        t_current = parked;
        t_frameDepth++;
        return true;
    }

    /// <summary>A generator resumed inside the loop parked again: pops it and
    /// pushes what its <c>next</c> step gives on the caller's stack. Returns
    /// the caller. <paramref name="unwrapResult"/> is true when a
    /// <c>yield*</c> passed on an inner result object for a
    /// <see cref="Bytecode.Opcode.ForOfStep"/>; the caller reads it with
    /// <see cref="UnwrapForOfResult"/>, since that can run user code.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private CallFrame LeaveParkedInline(CallFrame frame, CallFrame caller, out bool unwrapResult)
    {
        var suspension = frame.Suspension!;
        var disposition = frame.Disposition;
        frame.Caller = null;
        frame.Disposition = FrameDisposition.Call;
        t_frameDepth--;
        t_current = caller;
        suspension.Generator!.ExitResume();
        unwrapResult = false;
        if (disposition == FrameDisposition.InlineGeneratorNext)
        {
            PushFrame(caller, suspension.YieldResult(_runtime.Realm));
        }
        else
        {
            unwrapResult = suspension.SuspendKind == SuspendedFrame.DelegatedResultKind;
            PushFrame(caller, suspension.YieldedValue);
        }

        return caller;
    }

    /// <summary>A generator resumed inside the loop returned
    /// <paramref name="value"/>; its frame is already released. Completes the
    /// generator and finishes the caller's step: <c>next</c> pushes the done
    /// result, and <see cref="Bytecode.Opcode.ForOfStep"/> marks the record
    /// done and takes its done jump.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CompleteInline(CallFrame popped, CallFrame caller, JsValue value)
    {
        var suspension = popped.Suspension!;
        var gen = suspension.Generator!;
        var disposition = popped.Disposition;
        popped.Caller = null;
        popped.Disposition = FrameDisposition.Call;
        suspension.SetReturnValue(value);
        gen.Done = true;
        gen.ExitResume();
        if (disposition == FrameDisposition.InlineGeneratorNext)
        {
            PushFrame(caller, IteratorIntrinsics.MakeResult(_runtime.Realm, value, done: true));
            return;
        }

        var handle = ForOfHandle(caller);
        handle.Record = handle.Record with { Done = true };
        caller.Ip += ForOfDoneOffset(caller);
    }

    /// <summary>An abort is unwinding a barrier whose caller was
    /// <paramref name="barrierCaller"/>. Generators and async bodies that the
    /// barrier resumed in place, or through compiled steps, are still linked
    /// above it and marked running; ends each of them, so the abort reaches
    /// the host as a cancellation and leaves no generator stuck running.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AbandonResumedBodies(CallFrame? barrierCaller)
    {
        for (var frame = t_current; frame is not null && !ReferenceEquals(frame, barrierCaller); frame = frame.Caller)
        {
            if (frame.Suspension is { Completed: false } suspension)
            {
                suspension.Abandon();
            }
        }
    }

    /// <summary>A throw left a generator resumed inside the loop; its frame is
    /// already released. Completes the generator as thrown and, for
    /// <see cref="Bytecode.Opcode.ForOfStep"/>, marks the record done so the
    /// loop does not call <c>return</c> (§7.4.8).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AbandonInline(CallFrame frame, JsValue thrown)
    {
        var suspension = frame.Suspension!;
        var gen = suspension.Generator!;
        var caller = frame.Caller!;
        var disposition = frame.Disposition;
        frame.Caller = null;
        frame.Disposition = FrameDisposition.Call;
        suspension.SetThrew(thrown);
        gen.Done = true;
        gen.ExitResume();
        if (disposition == FrameDisposition.InlineForOfStep)
        {
            var handle = ForOfHandle(caller);
            handle.Record = handle.Record with { Done = true };
        }
    }

    /// <summary>Finishes a <see cref="Bytecode.Opcode.ForOfStep"/> whose
    /// generator passed on an inner result object from <c>yield*</c>: pops it
    /// and reads it as IteratorComplete and IteratorValue would. Runs in the
    /// loop's frame, so a throw unwinds from there. False when the result is
    /// done; the caller then takes the done jump.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool UnwrapForOfResult(CallFrame frame, ref JsValue[] stack, ref int sp, ref int maxSp)
    {
        var result = Pop(stack, ref sp);
        var handle = ForOfHandle(frame);
        try
        {
            if (AbstractOperations.IteratorComplete(this, result))
            {
                handle.Record = handle.Record with { Done = true };
                return false;
            }

            Push(frame, ref stack, ref sp, ref maxSp, AbstractOperations.IteratorValue(this, result));
            return true;
        }
        catch (JsThrow)
        {
            handle.Record = handle.Record with { Done = true };
            throw;
        }
    }

    // ForOfStep is [op][u16 handleSlot][i32 doneOffset]. The frame that ran
    // it has its flushed ip just past the operands.
    private static JsIteratorRecordHandle ForOfHandle(CallFrame frame)
        => (JsIteratorRecordHandle)frame.Locals[frame.Code[frame.Ip - 6] | (frame.Code[frame.Ip - 5] << 8)].AsObject;

    private static int ForOfDoneOffset(CallFrame caller)
    {
        var ip = caller.Ip - 4;
        return ReadI32(caller.Code, ref ip);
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

/// <summary>How <see cref="Bytecode.Opcode.ForOfStep"/> ended.</summary>
internal enum ForOfStepOutcome : byte
{
    Done,
    Value,
    /// <summary>A parked generator is now the current frame.</summary>
    Resumed,
}

/// <summary>§27.1.6.4 AsyncFromSyncIteratorContinuation's onFulfilled: the
/// awaited value becomes an iterator result.</summary>
internal sealed record AsyncFromSyncFulfill(JsPromise Target, JsRealm Realm, bool Done)
    : NativeThenReaction(PromiseReactionType.Fulfill, Target)
{
    internal override JsValue Run(JsValue argument) => IteratorIntrinsics.MakeResult(Realm, argument, Done);
}

/// <summary>§27.1.6.4 AsyncFromSyncIteratorContinuation's onRejected: closes
/// the sync iterator when <see cref="Close"/> names one, then passes the
/// rejection on.</summary>
internal sealed record AsyncFromSyncReject(JsPromise Target, JsRealm Realm, IteratorRecord? Close)
    : NativeThenReaction(PromiseReactionType.Reject, Target)
{
    internal override JsValue Run(JsValue argument)
    {
        if (Close is { } record)
        {
            AbstractOperations.IteratorClose(Realm.ActiveVm, record, isThrowing: true);
        }

        throw new JsThrow(argument);
    }
}
