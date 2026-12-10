// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Jit;

namespace Starling.Js.Runtime;

/// <summary>The function JIT: counting calls, compiling hot function chunks,
/// the slow call helper of compiled call sites, deoptimization, and the entry
/// stub around compiled code.</summary>
/// <remarks>Compiled functions push no <see cref="CallFrame"/>. Each pushes a
/// <see cref="JitFrameRecord"/> instead. The interpreter's frame depth
/// (<c>t_frameDepth</c>) does not count records; code that leaves compiled
/// code for the interpreter adds the records not yet counted while the
/// interpreter runs (<see cref="FoldJitRecords"/>).</remarks>
public sealed partial class JsVm
{
    [ThreadStatic] private static int t_functionCompilations;
    [ThreadStatic] private static int t_functionDeopts;

    /// <summary>Function JIT activity on this thread since it started, for
    /// tests and diagnostics: compiled-function calls, compilations and
    /// deoptimizations. Compare two readings to count one script's activity.</summary>
    internal static FunctionJitCounters FunctionJitCountersOnThread
        => new(JitFrameStack.Current?.Calls ?? 0, t_functionCompilations, t_functionDeopts);

    // ----- Counting and compiling -----

    /// <summary>Counts an interpreted call of <paramref name="fn"/> and
    /// compiles its chunk when the call makes it hot. True when the call can
    /// run the compiled body through <see cref="TryRunCompiledFunction"/>.</summary>
    /// <remarks>Only the outermost stub on a thread starts from the
    /// interpreter. Compiled code that falls back to the interpreter, at its
    /// stack budget for one, would otherwise start a new stub at each
    /// recursion step and use native stack that the interpreter's own
    /// trampolined calls do not.</remarks>
    private bool CountInterpretedCall(JsFunction fn, JsValue[] args)
    {
        var state = JitChunkState.For(fn.Body).FunctionState();
        return !state.Disabled && PrepareCompiled(fn, state, args) is not null
            && JitFrameStack.ForThread().Nest == 0;
    }

    /// <summary>The entry stub for a call from the interpreter or native code:
    /// runs <paramref name="fn"/>'s compiled body when it has one for
    /// <paramref name="args"/> and the native stack and nesting allow. Like a
    /// barrier, it makes this VM the running one and counts as a JavaScript
    /// execution context.</summary>
    private bool TryRunCompiledFunction(JsFunction fn, JsValue thisValue, JsValue[] args, out JsValue result)
    {
        result = default;
        if (fn.ConstructorKind != ClassConstructorKind.None
            || (fn.Realm is { } realm && !ReferenceEquals(realm, _runtime.Realm)))
        {
            return false;
        }

        var state = JitChunkState.For(fn.Body).FunctionState();
        if (state.Disabled || PrepareCompiled(fn, state, args) is not { } entry)
        {
            return false;
        }

        var frames = JitFrameStack.ForThread();
        if (frames.Nest >= JitFrameStack.MaxNest || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        var saved = frames.Enter(t_frameDepth, MaxFrameDepth, allowCalls: true);
        var prevVm = _runtime.Realm.ActiveVm;
        _runtime.Realm.ActiveVm = this;
        var prevActiveOnThread = t_activeOnThread;
        t_activeOnThread = this;
        t_barrierDepth++;
        JsThrow? thrown;
        try
        {
            return TryInvokeCompiled(entry, state, frames, fn, thisValue, args, out result);
        }
        catch (JsThrow ex)
        {
            AppendJitRecords(ex, frames, saved.Depth);
            thrown = ex;
        }
        finally
        {
            t_barrierDepth--;
            t_activeOnThread = prevActiveOnThread;
            _runtime.Realm.ActiveVm = prevVm;
            frames.Leave(saved);
        }

        throw thrown;
    }

    /// <summary>Counts a call of <paramref name="fn"/> with
    /// <paramref name="args"/>, compiles its chunk for that argument count
    /// when it is hot, and admits the instance. Returns the entry when the
    /// instance may run the compiled body now.</summary>
    private JitFunctionEntry? PrepareCompiled(JsFunction fn, JitFunctionState state, JsValue[] args)
    {
        var entry = state.Entry;
        if (!entry.Has(args.Length))
        {
            if (JitMode != JitMode.Eager && ++state.Calls < JitTier.FunctionThreshold)
            {
                return null;
            }

            if (!CompileFunction(state, fn.Body, args))
            {
                return null;
            }
        }

        if (fn.JitEntry is null && fn.Kind == JsFunctionKind.Normal && fn.ConstructorKind == ClassConstructorKind.None
            && fn.CapturedWith is null && fn.CapturedEvalVarStore is null && fn.CapturedEvalScope is null)
        {
            fn.JitEntry = entry;
        }

        return ReferenceEquals(fn.JitEntry, entry) ? entry : null;
    }

    private bool CompileFunction(JitFunctionState state, Bytecode.Chunk chunk, JsValue[] args)
    {
        if (state.Disabled || JitMode == JitMode.Off)
        {
            return false;
        }

        Delegate? body = null;
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            if (RuntimeFeature.IsDynamicCodeCompiled && state.Compilations < JitFunctionState.MaxCompilations)
            {
                state.Compilations++;
                state.Context ??= JitFunctionState.NewContext(chunk);
                body = LoopCompiler.TryCompileFunction(chunk, state, args, out _);
            }
        }

        if (body is null)
        {
            state.Disabled = true;
            state.Entry.Clear();
            return false;
        }

        t_functionCompilations++;
        state.Entry.Set(args.Length, body);
        return true;
    }

    /// <summary>Records a deoptimization. <paramref name="retype"/> means a
    /// value did not fit the typing the code was compiled for: the chunk then
    /// compiles again one typing level lower at its next call.</summary>
    private static void NoteDeopt(JitFunctionState state, bool retype)
    {
        t_functionDeopts++;
        if (++state.Deopts >= JitFunctionState.MaxDeopts)
        {
            state.Disabled = true;
            state.Entry.Clear();
            return;
        }

        if (retype)
        {
            if (state.Typing > LocalTyping.Values)
            {
                state.Typing--;
            }

            state.Entry.Clear();
        }
    }

    // ----- Calls from compiled code -----

    internal JsRealm JitRealm() => _runtime.Realm;

    /// <summary>§10.2.1.2 OrdinaryCallBindThis for a sloppy function: a
    /// nullish receiver binds the global object, another primitive its wrapper.</summary>
    internal JsValue JitCoerceThis(JsValue thisV)
    {
        if (thisV.IsObject)
        {
            return thisV;
        }

        return thisV.IsNullish
            ? JsValue.Object(_runtime.Realm.GlobalObject)
            : JsValue.Object(AbstractOperations.ToObject(_runtime.Realm, thisV));
    }

    /// <summary>The call a compiled function's call site makes when the callee
    /// has no compiled entry it can call directly. Takes ownership of
    /// <paramref name="args"/>. <paramref name="context"/> and
    /// <paramref name="ip"/> place the TypeError for a callee that is not
    /// callable, as the interpreter's Call arm does.</summary>
    internal JsValue JitCallSlow(JitFrameStack frames, CallFrame context, int ip, bool method,
        JsValue callee, JsValue thisV, JsValue[] args)
    {
        if (!IsCallableValue(callee))
        {
            ReturnArgs(args);
            throw new JsThrow(_runtime.Realm.NewTypeError(AtPos(context.Chunk, ip,
                method
                    ? $"not a function: {JsValue.ToStringValue(callee)} (method hint: '{_lastLoadName}')"
                    : $"not a function: {JsValue.ToStringValue(callee)} (callee hint: '{_lastLoadName}')")));
        }

        if (IsTrampolinable(callee, out var fn) && fn.ConstructorKind == ClassConstructorKind.None)
        {
            frames.Records[frames.Depth - 1].CallIp = ip;
            return CallScriptFromCompiled(frames, fn, thisV, args);
        }

        return CallOtherFromCompiled(frames, callee, thisV, args);
    }

    /// <summary>The slow call of a compiled loop's call site. Returns false,
    /// so the region exits to the interpreter before the call, for a callee
    /// that is not callable or is a class constructor, which the interpreter
    /// rejects, and for a script function while the region's entry stub
    /// allows no compiled calls: then the interpreter runs the call on a
    /// trampolined frame instead of a native barrier.</summary>
    internal bool JitLoopCall(JitFrameStack frames, JsValue callee, JsValue thisV, JsValue[] args, out JsValue result)
    {
        if (IsTrampolinable(callee, out var fn))
        {
            if (fn.ConstructorKind != ClassConstructorKind.None || frames.LogicalLimit <= frames.Depth)
            {
                ReturnArgs(args);
                result = default;
                return false;
            }

            result = CallScriptFromCompiled(frames, fn, thisV, args);
            return true;
        }

        if (!IsCallableValue(callee))
        {
            ReturnArgs(args);
            result = default;
            return false;
        }

        result = CallOtherFromCompiled(frames, callee, thisV, args);
        return true;
    }

    /// <summary>Calls a same-realm ordinary script function from compiled
    /// code: its compiled body when the call makes one ready and the limits
    /// allow, else the interpreter through a barrier.</summary>
    private JsValue CallScriptFromCompiled(JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue[] args)
    {
        var state = JitChunkState.For(fn.Body).FunctionState();
        if (!state.Disabled && PrepareCompiled(fn, state, args) is { } entry
            && (frames.Depth < frames.Limit || frames.TryGrow()) && frames.HasStackRoom()
            && TryInvokeCompiled(entry, state, frames, fn, thisV, args, out var compiled))
        {
            ReturnArgs(args);
            return compiled;
        }

        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return CallFunctionLocal(fn, thisV, args, mayRunCompiled: false);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
            ReturnArgs(args);
        }
    }

    private JsValue CallOtherFromCompiled(JitFrameStack frames, JsValue callee, JsValue thisV, JsValue[] args)
    {
        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return AbstractOperations.Call(this, callee, thisV, args);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
            ReturnArgs(args);
        }
    }

    /// <summary>Runs a call whose compiled body cannot run it here: past the
    /// record capacity, the native stack budget or the frame-depth limit, or,
    /// with <paramref name="mismatch"/>, with arguments that do not fit the
    /// typing the body was compiled for. Runs the body after growing the
    /// record array when that is the only limit, else the interpreter. With
    /// <paramref name="ownsArgs"/> the array returns to the pool afterwards.</summary>
    internal JsValue JitEnterInterpreted(JitFunctionClosure closure, JitFrameStack frames, JsFunction fn,
        JsValue thisV, JsValue[] args, bool ownsArgs, bool mismatch)
    {
        try
        {
            if (mismatch)
            {
                NoteDeopt(closure.State, retype: true);
            }
            else if (frames.TryGrow() && frames.HasStackRoom() && closure.State.Entry.Has(args.Length))
            {
                return closure.State.Entry.Invoke(this, frames, fn, thisV, args);
            }

            var (savedDepth, savedCounted) = FoldJitRecords(frames);
            try
            {
                return CallFunctionLocal(fn, thisV, args, mayRunCompiled: false);
            }
            finally
            {
                t_frameDepth = savedDepth;
                frames.Counted = savedCounted;
            }
        }
        finally
        {
            if (ownsArgs)
            {
                ReturnArgs(args);
            }
        }
    }

    /// <summary>Runs the compiled body for <paramref name="args"/>. False,
    /// before any script runs, when the body is gone or the runtime rejects its
    /// IL, which disables the chunk.</summary>
    private bool TryInvokeCompiled(JitFunctionEntry entry, JitFunctionState state, JitFrameStack frames,
        JsFunction fn, JsValue thisV, JsValue[] args, out JsValue result)
    {
        try
        {
            switch (args.Length)
            {
                case 0 when entry.Arity0 is { } f0:
                    result = f0(this, frames, fn, thisV);
                    return true;
                case 1 when entry.Arity1 is { } f1:
                    result = f1(this, frames, fn, thisV, args[0]);
                    return true;
                case 2 when entry.Arity2 is { } f2:
                    result = f2(this, frames, fn, thisV, args[0], args[1]);
                    return true;
                case 3 when entry.Arity3 is { } f3:
                    result = f3(this, frames, fn, thisV, args[0], args[1], args[2]);
                    return true;
                case 4 when entry.Arity4 is { } f4:
                    result = f4(this, frames, fn, thisV, args[0], args[1], args[2], args[3]);
                    return true;
                case > JitFunctionEntry.MaxFixedArity when entry.ArrayForm is { } fn5:
                    result = fn5(this, frames, fn, thisV, args);
                    return true;
            }
        }
        catch (InvalidProgramException)
        {
            // Raised by the JIT before the body's first instruction runs.
            state.Disabled = true;
            state.Entry.Clear();
        }

        result = default;
        return false;
    }

    /// <summary>Counts the compiled-frame records not yet in the interpreter's
    /// frame depth into it, for code that leaves compiled code for the
    /// interpreter. Returns what the caller restores afterwards.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int FrameDepth, int Counted) FoldJitRecords(JitFrameStack frames)
    {
        var saved = (t_frameDepth, frames.Counted);
        if (frames.Depth > frames.Counted)
        {
            t_frameDepth += frames.Depth - frames.Counted;
            frames.Counted = frames.Depth;
        }

        return saved;
    }

    // ----- Deoptimization -----

    /// <summary>Starts finishing a compiled activation in the interpreter:
    /// pops its record at <paramref name="record"/> and returns a frame for its
    /// chunk that resumes at <paramref name="resume"/> (complemented when a
    /// value did not fit its typing). The compiled code then writes its locals
    /// and operand stack to the frame and calls <see cref="JitDeoptFinish"/>.</summary>
    internal CallFrame JitDeoptBegin(JitFunctionClosure closure, JitFrameStack frames, int record,
        JsFunction fn, JsValue thisV, int resume)
    {
        NoteDeopt(closure.State, resume < 0);
        frames.Depth = record;
        if (!fn.IsStrict)
        {
            thisV = JitCoerceThis(thisV);
        }

        var frame = CreateFrame(fn.Body, [], thisV, fn.Upvalues, fn, newTarget: null, constructCallerRealm: null,
            suspension: null, evalScope: null, frameVarStore: fn.CapturedEvalVarStore);
        frame.Ip = resume < 0 ? ~resume : resume;
        frame.Disposition = FrameDisposition.Call;
        return frame;
    }

    /// <summary>Runs <paramref name="frame"/> from <see cref="JitDeoptBegin"/>
    /// to completion as a barrier and returns the activation's result.</summary>
    internal JsValue JitDeoptFinish(JitFrameStack frames, CallFrame frame)
    {
        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return RunPreparedBarrier(frame);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }

    /// <summary><see cref="RunBarrier"/> for a frame that is already built.</summary>
    private JsValue RunPreparedBarrier(CallFrame frame)
    {
        if (t_barrierDepth >= MaxBarrierDepth || t_frameDepth >= MaxFrameDepth
            || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new JsThrow(_runtime.Realm.NewRangeError("Maximum call stack size exceeded"));
        }

        var prevVm = _runtime.Realm.ActiveVm;
        _runtime.Realm.ActiveVm = this;
        var prevActiveOnThread = t_activeOnThread;
        t_activeOnThread = this;
        var prevCurrent = t_current;
        var prevFrameDepth = t_frameDepth;
        t_barrierDepth++;
        try
        {
            frame.Caller = prevCurrent;
            frame.IsBarrier = true;
            t_current = frame;
            t_frameDepth++;
            return Dispatch(frame);
        }
        finally
        {
            t_barrierDepth--;
            t_frameDepth = prevFrameDepth;
            t_current = prevCurrent;
            t_activeOnThread = prevActiveOnThread;
            _runtime.Realm.ActiveVm = prevVm;
        }
    }

    // ----- Entry stubs -----

    /// <summary>Runs a compiled loop region that has call sites. Sets the
    /// limits for compiled calls it makes, adds the compiled frames a throw
    /// unwinds to the throw's stack, and restores the record depth however
    /// the region ends.</summary>
    private long RunCompiledLoopWithCalls(CompiledLoopBody body, CallFrame frame)
    {
        var frames = JitFrameStack.ForThread();
        var allowCalls = frames.Nest < JitFrameStack.MaxNest && RuntimeHelpers.TryEnsureSufficientExecutionStack();
        var saved = frames.Enter(t_frameDepth, MaxFrameDepth, allowCalls);
        JsThrow? thrown;
        try
        {
            return body(this, frame, frames);
        }
        catch (JsThrow ex)
        {
            AppendJitRecords(ex, frames, saved.Depth);
            thrown = ex;
        }
        finally
        {
            frames.Leave(saved);
        }

        // Thrown outside the catch block, so the native frames of the throw
        // are gone before the interpreter's handler runs.
        throw thrown;
    }

    /// <summary>Adds the compiled frames above <paramref name="baseDepth"/> to
    /// the throw's stack, innermost first, as the interpreter's unwinder adds
    /// one entry per frame.</summary>
    private void AppendJitRecords(JsThrow ex, JitFrameStack frames, int baseDepth)
    {
        if (frames.Depth <= baseDepth)
        {
            return;
        }

        for (var i = frames.Depth - 1; i >= baseDepth; i--)
        {
            var record = frames.Records[i];
            ex.AddStackFrame(StackFrameAt(record.Function.Body, record.Ip, record.Function));
        }

        AttachGeneratedStack(ex);
    }
}

/// <summary>A reading of <see cref="JsVm.FunctionJitCountersOnThread"/>.
/// <see cref="CompiledCalls"/> wraps around after 2^32 calls.</summary>
internal readonly record struct FunctionJitCounters(int CompiledCalls, int Compilations, int Deopts);
