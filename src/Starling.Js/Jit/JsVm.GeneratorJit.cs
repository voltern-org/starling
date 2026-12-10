// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Jit;

namespace Starling.Js.Runtime;

/// <summary>Compiled sync generator bodies: a resumed generator runs its
/// compiled code from the yield it is parked at to its next yield, on its own
/// parked <see cref="CallFrame"/>.</summary>
/// <remarks>The code keeps the frame's locals in IL locals while it runs and
/// writes them back before it returns. Anything it does not compile, such as
/// a return, a try statement or <c>yield*</c>, leaves the generator parked
/// mid-step for the interpreter to finish.</remarks>
public sealed partial class JsVm
{
    /// <summary>§27.5.3.3 GeneratorResume with a normal completion of
    /// <paramref name="sent"/>, through the generator's compiled body. True
    /// when the body reached a plain <c>yield</c>: <paramref name="yielded"/>
    /// is its value and the generator is parked there. False when the
    /// caller must finish the step with
    /// <see cref="Intrinsics.GeneratorIntrinsics.ResumeNext"/> and the same
    /// <paramref name="sent"/>: the body may have run part of the step and
    /// then stays parked to continue at its current instruction. A throw
    /// completes the generator, as an uncaught throw in its body does, and
    /// marks <paramref name="loop"/>'s record done when a for-of loop steps
    /// the generator, so the loop does not call <c>return</c> (§7.4.8).
    /// <paramref name="caller"/> is the running frame when the caller knows
    /// it, else null.</summary>
    /// <remarks>Runs only for a generator of this VM parked at a plain yield
    /// outside any try statement, and only within the frame-depth and native
    /// stack limits; the call must come from script this VM runs.</remarks>
    internal bool TryResumeCompiledGenerator(JsGenerator gen, JsValue sent, CallFrame? caller, JsIteratorRecordHandle? loop,
        out JsValue yielded)
    {
        yielded = default;
        var suspension = gen.Frame;
        if (JitMode == JitMode.Off || gen.Done || suspension.Parked is not { } frame
            || suspension.ResumeAction != ContinuationResumeAction.PushResume
            || !ReferenceEquals(suspension.Vm, this) || frame.TryStack is { Count: > 0 })
        {
            return false;
        }

        var state = JitChunkState.For(frame.Chunk).GeneratorState();
        var compiled = state.Compiled;
        if (compiled is null || !compiled.Starts(frame.Ip))
        {
            compiled = PrepareGenerator(state, frame);
            if (compiled is null)
            {
                return false;
            }
        }

        if ((compiled.HasCalls && t_frameDepth >= MaxFrameDepth)
            || !RuntimeHelpers.TryEnsureSufficientExecutionStack() || !gen.TryEnterResume())
        {
            return false;
        }

        // The suspension still names the parked frame while the body runs.
        // The running flag stops every other resume first, and a step that
        // yields again leaves the generator parked as it found it.
        PushFrame(frame, sent);
        // The frame joins the thread's frame chain, so script the body runs
        // sees it below its own frames, after the compiled-function records
        // that run beneath it. Only a body with call sites can nest deeply,
        // so only it counts in the frame depth.
        var prevCurrent = caller ?? t_current;
        frame.Caller = prevCurrent;
        frame.JitBase = JitFrameStack.Current?.Depth ?? 0;
        t_current = frame;
        var prevFrameDepth = 0;
        if (compiled.HasCalls)
        {
            prevFrameDepth = t_frameDepth;
            t_frameDepth = prevFrameDepth + 1;
        }

        // No finally: an abort leaves the thread's frame chain to the
        // barrier below it, which ends this generator and restores the chain.
        long result;
        try
        {
            result = compiled.HasCalls ? RunCompiledLoopWithCalls(compiled.Body, frame) : compiled.Body(this, frame, null);
        }
        catch (InvalidProgramException)
        {
            // Raised by the JIT before the method's first instruction runs.
            state.Disabled = true;
            state.Compiled = null;
            result = frame.Ip;
        }
        catch (JsThrow ex)
        {
            t_current = prevCurrent;
            if (compiled.HasCalls)
            {
                t_frameDepth = prevFrameDepth;
            }

            gen.ExitResume();
            suspension.ClearContinuation();
            CaptureJsStack(ex, frame.Chunk, frame.JitIp, frame.CurrentFunction);
            frame.Caller = null;
            // ReleaseFrame counts the frame off the depth it never joined.
            ReleaseFrame(frame, frame.Stack, frame.MaxSp);
            t_frameDepth++;
            suspension.SetThrew(ex.Value);
            gen.Done = true;
            if (loop is not null)
            {
                loop.Record = loop.Record with { Done = true };
            }

            throw;
        }

        t_current = prevCurrent;
        if (compiled.HasCalls)
        {
            t_frameDepth = prevFrameDepth;
        }

        gen.ExitResume();
        frame.Caller = null;
        var resume = (int)result;
        if (resume < 0)
        {
            // Compile again for the values seen now, with wider representations.
            resume = ~resume;
            if (state.Typing > LocalTyping.Values)
            {
                state.Typing--;
            }

            state.Compiled = null;
        }
        else if (frame.Code[resume] == (byte)Opcode.Suspend && frame.Code[resume + 1] == 0)
        {
            yielded = frame.Stack[--frame.Sp];
            frame.Ip = resume + 2;
            return true;
        }

        frame.Ip = resume;
        suspension.Suspend(frame, JsValue.Undefined, 0, ContinuationResumeAction.None);
        return false;
    }

    /// <summary>Counts a resume of the generator parked in
    /// <paramref name="frame"/> and compiles its chunk when the resume makes
    /// it hot. Returns the code when it can start where the frame is parked.</summary>
    private CompiledGenerator? PrepareGenerator(GeneratorJitState state, CallFrame frame)
    {
        if (state.Disabled || (JitMode != JitMode.Eager && ++state.Resumes < JitTier.FunctionThreshold))
        {
            return null;
        }

        CompiledLoopBody? body = null;
        var hasCalls = false;
        int[] entries = [];
        if (RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled
            && state.Compilations < GeneratorJitState.MaxCompilations)
        {
            state.Compilations++;
            body = LoopCompiler.TryCompileGenerator(this, frame, MaxStack, state.Typing, out hasCalls, out entries, out _);
        }

        if (body is null)
        {
            state.Disabled = true;
            state.Compiled = null;
            return null;
        }

        var compiled = new CompiledGenerator(body, hasCalls, entries);
        state.Compiled = compiled;
        return compiled;
    }

    /// <summary>Whether the interpreter runs a call of
    /// <paramref name="callee"/> on a trampolined frame.</summary>
    internal bool JitIsScriptCallee(JsValue callee) => IsTrampolinable(callee, out _);

    /// <summary>The throw of the last compiled generator step that returned
    /// 2 from <see cref="JitForOfStepGenerator"/>.</summary>
    private JsThrow? _generatorThrow;

    /// <summary>The ForOfStep of a compiled loop whose handle held a
    /// generator when the loop compiled: <see cref="TryResumeCompiledGenerator"/>
    /// when the record still holds a generator with the original
    /// <c>next</c>. 1 with the value; 0 when the interpreter must run the
    /// step; 2 when the step threw, which <see cref="JitTakeGeneratorThrow"/>
    /// returns.</summary>
    internal int JitForOfStepGenerator(CallFrame frame, JsValue handle, out JsValue value)
    {
        var loop = (JsIteratorRecordHandle)handle.AsObject;
        if (loop.Record.Iterator.IsObject && loop.Record.Iterator.AsObject is JsGenerator gen
            && loop.Record.NextMethod.IsObject && ReferenceEquals(loop.Record.NextMethod.AsObject, _runtime.Realm.GeneratorNext))
        {
            try
            {
                return TryResumeCompiledGenerator(gen, JsValue.Undefined, frame, loop, out value) ? 1 : 0;
            }
            catch (JsThrow ex)
            {
                _generatorThrow = ex;
                value = default;
                return 2;
            }
        }

        value = default;
        return 0;
    }

    internal JsThrow JitTakeGeneratorThrow()
    {
        var thrown = _generatorThrow!;
        _generatorThrow = null;
        return thrown;
    }
}
