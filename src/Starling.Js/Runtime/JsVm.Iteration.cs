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
