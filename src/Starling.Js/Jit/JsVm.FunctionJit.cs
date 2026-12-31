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
        var previousEntry = EnterBarrier();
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
            ExitBarrier(previousEntry);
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

            if (!CompileFunction(state, fn, args, construct: false))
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

    /// <summary>Compiles <paramref name="fn"/>'s chunk for calls, or with
    /// <paramref name="construct"/> for [[Construct]], with
    /// <paramref name="args"/>'s length.</summary>
    private bool CompileFunction(JitFunctionState state, JsFunction fn, JsValue[] args, bool construct)
    {
        var chunk = fn.Body;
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
                body = LoopCompiler.TryCompileFunction(chunk, state, args, construct,
                    construct && fn.ConstructorKind == ClassConstructorKind.Derived, out _);
            }
        }

        if (body is null)
        {
            state.Disabled = true;
            state.ClearBodies();
            return false;
        }

        t_functionCompilations++;
        if (construct)
        {
            Volatile.Write(ref state.Constructs[args.Length], (JitConstructBody)body);
        }
        else
        {
            state.Entry.Set(args.Length, body);
        }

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
            state.ClearBodies();
            return;
        }

        if (retype)
        {
            if (state.Typing > LocalTyping.Values)
            {
                state.Typing--;
            }

            state.ClearBodies();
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

        if (callee.IsObject && ReferenceEquals(callee.AsObject, _runtime.Realm.GeneratorNext))
        {
            // The generator's frame joins the frame chain as an interpreted call's would.
            frames.Records[frames.Depth - 1].CallIp = ip;
            if (TryJitGeneratorNext(frames, callee, thisV, args, out var stepped))
            {
                return stepped;
            }
        }

        return CallOtherFromCompiled(frames, callee, thisV, args);
    }

    internal bool JitLoopSpreadCall(JitFrameStack frames, JsValue callee, JsValue thisV, JsValue iterable, out JsValue result)
    {
        if (iterable.IsObject && iterable.AsObject is JsArray array && array.CanCopySpread())
        {
            return JitLoopCall(frames, callee, thisV, ExtractApplyArgs(iterable), out result);
        }

        result = default;
        return false;
    }

    /// <summary>The slow call of a compiled loop's call site. Returns false,
    /// so the region exits to the interpreter before the call, for a callee
    /// that is not callable or is a class constructor, which the interpreter
    /// rejects, and for a script function while the region's entry stub
    /// allows no compiled calls: then the interpreter runs the call on a
    /// trampolined frame instead of a native barrier.</summary>
    internal bool JitLoopCall(JitFrameStack frames, JsValue callee, JsValue thisV, JsValue[] args, out JsValue result)
    {
        if (TryJitGeneratorNext(frames, callee, thisV, args, out result))
        {
            return true;
        }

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
            state.ClearBodies();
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

    // ----- Construct -----

    /// <summary>Counts an interpreted [[Construct]] of <paramref name="fn"/>
    /// and compiles its construct body when the call makes it hot. True when
    /// the construct can run the compiled body through
    /// <see cref="TryRunCompiledConstruct"/>.</summary>
    private bool CountInterpretedConstruct(JsFunction fn, JsValue[] args)
        => ConstructState(fn, args) is { } state && PrepareConstruct(fn, state, args) is not null
            && JitFrameStack.ForThread().Nest == 0;

    /// <summary>The JIT state of <paramref name="fn"/> when a compiled body may
    /// run its [[Construct]] with <paramref name="args"/>, else null. The
    /// conditions are those of <see cref="PrepareCompiled"/> for a constructor.</summary>
    private JitFunctionState? ConstructState(JsFunction fn, JsValue[] args)
    {
        if (args.Length > JitFunctionState.MaxConstructArity || fn.Kind != JsFunctionKind.Normal
            || fn.IsArrow || fn.IsMethodDefinition || fn.CapturedWith is not null
            || fn.CapturedEvalVarStore is not null || fn.CapturedEvalScope is not null
            || (fn.Realm is { } realm && !ReferenceEquals(realm, _runtime.Realm)))
        {
            return null;
        }

        var state = JitChunkState.For(fn.Body).FunctionState();
        return state.Disabled ? null : state;
    }

    /// <summary>Counts a [[Construct]] of <paramref name="fn"/> and compiles
    /// its construct body for <paramref name="args"/>'s length when it is hot.</summary>
    private JitConstructBody? PrepareConstruct(JsFunction fn, JitFunctionState state, JsValue[] args)
    {
        if (Volatile.Read(ref state.Constructs[args.Length]) is { } body)
        {
            return body;
        }

        if (JitMode != JitMode.Eager && ++state.Calls < JitTier.FunctionThreshold)
        {
            return null;
        }

        return CompileFunction(state, fn, args, construct: true) ? state.Constructs[args.Length] : null;
    }

    /// <summary>The entry stub for a [[Construct]] from the interpreter or
    /// native code; see <see cref="TryRunCompiledFunction"/>.</summary>
    private bool TryRunCompiledConstruct(JsFunction fn, JsValue[] args, JsObject newTarget, out JsValue result)
    {
        result = default;
        if (ConstructState(fn, args) is not { } state || PrepareConstruct(fn, state, args) is not { } body)
        {
            return false;
        }

        var frames = JitFrameStack.ForThread();
        if (frames.Nest >= JitFrameStack.MaxNest || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        var thisV = ComputeConstructThis(fn, newTarget);
        var saved = frames.Enter(t_frameDepth, MaxFrameDepth, allowCalls: true);
        var prevVm = _runtime.Realm.ActiveVm;
        _runtime.Realm.ActiveVm = this;
        var prevActiveOnThread = t_activeOnThread;
        t_activeOnThread = this;
        var previousEntry = EnterBarrier();
        JsThrow? thrown;
        try
        {
            result = InvokeConstruct(body, state, frames, fn, thisV, args, newTarget);
            return true;
        }
        catch (JsThrow ex)
        {
            AppendJitRecords(ex, frames, saved.Depth);
            thrown = ex;
        }
        finally
        {
            ExitBarrier(previousEntry);
            t_activeOnThread = prevActiveOnThread;
            _runtime.Realm.ActiveVm = prevVm;
            frames.Leave(saved);
        }

        throw thrown;
    }

    /// <summary>Runs a compiled construct body with <paramref name="thisV"/>
    /// already allocated. When the runtime rejects its IL, which disables the
    /// chunk, the interpreter runs the body instead.</summary>
    private JsValue InvokeConstruct(JitConstructBody body, JitFunctionState state, JitFrameStack frames,
        JsFunction fn, JsValue thisV, JsValue[] args, JsObject newTarget)
    {
        try
        {
            return body(this, frames, fn, thisV, args, newTarget);
        }
        catch (InvalidProgramException)
        {
            // Raised by the JIT before the body's first instruction runs.
            state.Disabled = true;
            state.ClearBodies();
        }

        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return ConstructInterpreted(fn, args, newTarget, thisV, constructCallerRealm: null);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }

    internal static JsValue[] JitRentConstructArgs(JitFrameStack frames, int count)
    {
        if (count > 0 && count < frames.ConstructArgs.Length && (frames.BusyConstructArgs & (1 << count)) == 0)
        {
            var args = frames.ConstructArgs[count] ??= new JsValue[count];
            frames.BusyConstructArgs |= 1 << count;
            return args;
        }

        return RentArgs(count);
    }

    /// <summary>The New instruction of a compiled function. Takes ownership
    /// of <paramref name="args"/>. <paramref name="context"/> and
    /// <paramref name="ip"/> place the TypeError for a primitive callee, as
    /// the interpreter's New arm does.</summary>
    internal JsValue JitNew(JitFrameStack frames, CallFrame context, int ip, JsValue ctor, JsValue[] args)
    {
        try
        {
            if (!ctor.IsObject)
            {
                throw new JsThrow(_runtime.Realm.NewTypeError(AtPos(context.Chunk, ip,
                    $"not a constructor: {JsValue.ToStringValue(ctor)} (new hint: '{_lastLoadName}')")));
            }

            return ConstructFromCompiled(frames, ctor, args, ctor.AsObject);
        }
        finally
        {
            if (args.Length < frames.ConstructArgs.Length && ReferenceEquals(frames.ConstructArgs[args.Length], args))
            {
                Array.Clear(args);
                frames.BusyConstructArgs &= ~(1 << args.Length);
            }
            else
            {
                ReturnArgs(args);
            }
        }
    }

    /// <summary>The CallSuperCtor instruction of a compiled derived
    /// constructor: constructs <paramref name="superCtor"/> with the
    /// arguments in <paramref name="argsArray"/> and the activation's
    /// <paramref name="newTarget"/>.</summary>
    internal JsValue JitSuperConstruct(JitFrameStack frames, JsObject newTarget, JsValue superCtor, JsValue argsArray)
    {
        var args = ExtractApplyArgs(argsArray);
        try
        {
            if (!AbstractOperations.IsConstructor(superCtor))
            {
                throw new JsThrow(_runtime.Realm.NewTypeError("Super constructor is not a constructor"));
            }

            return ConstructFromCompiled(frames, superCtor, args, newTarget);
        }
        finally
        {
            ReturnArgs(args);
        }
    }

    /// <summary>Constructs <paramref name="ctor"/> from compiled code: through
    /// its compiled construct body when it has one for the arguments and the
    /// limits allow, else the interpreter through a barrier. A new.target
    /// that is not a script function, such as a proxy, may run script when
    /// the construct reads its <c>prototype</c>, so it takes the barrier.</summary>
    private JsValue ConstructFromCompiled(JitFrameStack frames, JsValue ctor, JsValue[] args, JsObject newTarget)
    {
        if (ctor.AsObject is JsFunction fn && newTarget is JsFunction && ConstructState(fn, args) is { } state
            && PrepareConstruct(fn, state, args) is { } body
            && (frames.Depth < frames.Limit || frames.TryGrow()) && frames.HasStackRoom())
        {
            var receiver = ComputeConstructThis(fn, newTarget);
            if (state.FieldStores is { } stores && stores.Length == args.Length
                && fn.ConstructorKind != ClassConstructorKind.Derived && fn.InstanceFieldInitializers is null
                && fn.InstancePrivateBrands is null && FieldShape(fn, receiver.AsObject.Prototype, stores) is { } shape)
            {
                receiver.AsObject.AdoptShape(shape, [.. args]);
                return receiver;
            }

            return InvokeConstruct(body, state, frames, fn, receiver, args, newTarget);
        }

        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return IsTrampolinable(ctor, out var plain) && !plain.IsArrow && !plain.IsMethodDefinition
                ? ConstructFunctionLocal(plain, args, newTarget, constructCallerRealm: null, mayRunCompiled: false)
                : AbstractOperations.Construct(this, ctor, args, newTarget);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }

    internal static Shape? FieldShape(JsFunction fn, JsObject? prototype, int[] stores)
    {
        // Validate the entire transition chain before writing anything. A changed prototype
        // may now have a setter that must observe earlier fields and the original receiver.
        var caches = fn.Body.Caches;
        var shape = Shape.Root;
        for (var i = 0; i < stores.Length; i++)
        {
            ref readonly var site = ref caches[stores[i]];
            if (site.Kind != InlineCacheKind.StoreAdd || site.Shape != shape || site.Slot != i
                || site.Proto != prototype || site.Epoch != JsObject.ProtoEpoch || site.NextShape!.SlotCount != i + 1)
            {
                return null;
            }

            shape = site.NextShape;
        }

        return shape;
    }

    /// <summary>Runs a [[Construct]] whose compiled body cannot run it here;
    /// see <see cref="JitEnterInterpreted"/>. <paramref name="thisV"/> is
    /// already allocated.</summary>
    internal JsValue JitConstructInterpreted(JitFunctionClosure closure, JitFrameStack frames, JsFunction fn,
        JsValue thisV, JsValue[] args, JsObject newTarget, bool mismatch)
    {
        if (mismatch)
        {
            NoteDeopt(closure.State, retype: true);
        }
        else if (frames.TryGrow() && frames.HasStackRoom()
            && Volatile.Read(ref closure.State.Constructs[args.Length]) is { } body)
        {
            return body(this, frames, fn, thisV, args, newTarget);
        }

        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return ConstructInterpreted(fn, args, newTarget, thisV, constructCallerRealm: null);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }

    /// <summary>§10.2.2 [[Construct]] steps 10-15 for a compiled body that
    /// returned <paramref name="returned"/> with <paramref name="thisV"/>
    /// bound. Mirrors <see cref="CoerceConstructReturn"/>.</summary>
    internal JsValue JitConstructResult(JsFunction fn, JsValue thisV, JsValue returned)
    {
        if (returned.IsObject)
        {
            return returned;
        }

        if (fn.ConstructorKind != ClassConstructorKind.Derived)
        {
            return thisV;
        }

        if (!returned.IsUndefined)
        {
            throw new JsThrow(_runtime.Realm.NewTypeError("Derived constructors may only return object or undefined"));
        }

        if (thisV.IsObject && ReferenceEquals(thisV.AsObject, _runtime.Realm.UninitializedThisSentinel))
        {
            throw new JsThrow(_runtime.Realm.NewReferenceError(
                "Must call super constructor in derived class before returning from derived constructor"));
        }

        return thisV;
    }

    internal JsObject JitThisSentinel() => _runtime.Realm.UninitializedThisSentinel;

    internal JsThrow JitThisError()
        => new(_runtime.Realm.NewReferenceError("Must call super constructor in derived class before accessing 'this'"));

    /// <summary>The BindThis instruction of a compiled derived constructor
    /// whose <c>this</c> is <paramref name="current"/>: returns the new binding.</summary>
    internal JsValue JitBindThis(JsValue current, JsValue bound)
    {
        if (!current.IsObject || !ReferenceEquals(current.AsObject, _runtime.Realm.UninitializedThisSentinel))
        {
            throw new JsThrow(_runtime.Realm.NewReferenceError("Super constructor may only be called once"));
        }

        return bound;
    }

    /// <summary>new.target in an arrow function called from compiled code.</summary>
    internal static JsValue JitLexicalNewTarget(JsFunction fn)
        => fn.LexicalNewTarget is { } target ? JsValue.Object(target) : JsValue.Undefined;

    /// <summary>§13.3.7.1 GetSuperConstructor of a compiled derived constructor.</summary>
    internal static JsValue JitSuperConstructor(JsFunction fn)
        => fn.Prototype is { } parent ? JsValue.Object(parent) : JsValue.Null;

    /// <summary>The RunFieldInits instruction of a compiled constructor. The
    /// initializers run script, so the compiled records count as frames.</summary>
    internal void JitRunFieldInits(JitFrameStack frames, JsFunction fn, JsValue thisV)
    {
        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            RunFieldInitializers(fn, thisV);
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }

    internal JsValue JitCallerArgs(JsValue[] args)
    {
        var array = new JsArray(_runtime.Realm);
        foreach (var a in args)
        {
            array.Push(a);
        }

        return JsValue.Object(array);
    }

    // ----- Closures, literals and exceptions -----

    /// <summary>The MakeClosure and LoadFunction instructions of a compiled
    /// function <paramref name="current"/>, whose activation has
    /// <paramref name="thisV"/> and, when constructing,
    /// <paramref name="newTarget"/>. Mirrors those arms of Dispatch for a
    /// frame without with-objects, eval state or class definitions; a derived
    /// constructor that creates arrows does not compile.</summary>
    internal JsValue JitMakeClosure(CallFrame context, JsFunction current, JsValue thisV, JsObject? newTarget,
        int index, JsValue[]? captured)
    {
        var template = (JsFunction)context.Constants[index]!;
        var closure = JsFunction.CreateInstance(_runtime.Realm, template, captured ?? []);
        closure.PrivateNameMap = current.PrivateNameMap;
        if (template.IsArrow)
        {
            var chunk = context.Chunk;
            if (current.HomeObject is { } home)
            {
                closure.HomeObject = home;
            }

            closure.LexicalNewTarget = newTarget ?? (chunk.IsArrow ? current.LexicalNewTarget : null);
            closure.LexicalThis = current.IsArrow ? current.LexicalThis : thisV;
            closure.LexicalCtorFrame = current.LexicalCtorFrame;
            if (chunk.IsInitializer || (chunk.IsArrow && current.InInitializer))
            {
                closure.InInitializer = true;
            }
        }

        return JsValue.Object(closure);
    }

    internal static void JitSetFunctionName(CallFrame context, JsValue value, int nameIndex)
        => StampInferredFunctionName(value, (string)context.Constants[nameIndex]!);

    internal static JsThrow JitNewThrow(JsValue value) => new(value);

    /// <summary>Catches <paramref name="ex"/> in the compiled activation at
    /// <paramref name="record"/>: adds it and the compiled frames the throw
    /// unwound to the throw's stack, as the interpreter's unwinder does, pops
    /// those frames and returns the thrown value.</summary>
    internal JsValue JitCatch(JitFrameStack frames, int record, JsThrow ex)
    {
        for (var i = frames.Depth - 1; i >= record; i--)
        {
            var entry = frames.Records[i];
            ex.AddStackFrame(StackFrameAt(entry.Function.Body, entry.Ip, entry.Function));
        }

        AttachGeneratedStack(ex);
        frames.Depth = record + 1;
        return ex.Value;
    }

    // ----- Deoptimization -----

    /// <summary>Starts finishing a compiled activation in the interpreter:
    /// pops its record at <paramref name="record"/> and returns a frame for its
    /// chunk that resumes at <paramref name="resume"/> (complemented when a
    /// value did not fit its typing). The compiled code then writes its locals
    /// and operand stack to the frame and calls <see cref="JitDeoptFinish"/>.</summary>
    /// <remarks>A [[Construct]] activation passes its <paramref name="newTarget"/>
    /// and <paramref name="args"/>; a call passes null for both.</remarks>
    internal CallFrame JitDeoptBegin(JitFunctionClosure closure, JitFrameStack frames, int record,
        JsFunction fn, JsValue thisV, JsObject? newTarget, JsValue[]? args, int resume)
    {
        NoteDeopt(closure.State, resume < 0);
        frames.Depth = record;
        if (newTarget is null && !fn.IsStrict)
        {
            thisV = JitCoerceThis(thisV);
        }

        var frame = CreateFrame(fn.Body, args ?? [], thisV, fn.Upvalues, fn, newTarget, constructCallerRealm: null,
            suspension: null, evalScope: null, frameVarStore: fn.CapturedEvalVarStore);
        frame.Ip = resume < 0 ? ~resume : resume;
        frame.Disposition = newTarget is null ? FrameDisposition.Call : FrameDisposition.Construct;
        if (newTarget is not null && fn.ConstructorKind == ClassConstructorKind.Derived
            && !(thisV.IsObject && ReferenceEquals(thisV.AsObject, _runtime.Realm.UninitializedThisSentinel)))
        {
            frame.DerivedThis = thisV;
        }

        return frame;
    }

    /// <summary>Gives a frame from <see cref="JitDeoptBegin"/> a try statement
    /// that encloses where it resumes. Called outermost first.</summary>
    internal static void JitDeoptTry(CallFrame frame, int catchPc, int finallyPc, int phase, int pending, JsValue pendingValue)
        => (frame.TryStack ??= new Stack<TryFrame>()).Push(new TryFrame
        {
            CatchPc = catchPc,
            FinallyPc = finallyPc,
            StackBase = 0,
            Phase = (TryPhase)phase,
            Pending = (PendingCompletion)pending,
            PendingValue = pendingValue,
        });

    /// <summary>Runs <paramref name="frame"/> from <see cref="JitDeoptBegin"/>
    /// to completion as a barrier and returns the activation's result.</summary>
    internal JsValue JitDeoptFinish(JitFrameStack frames, CallFrame frame)
    {
        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            return CoerceReturn(frame, RunPreparedBarrier(frame));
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
        var previousEntry = EnterBarrier();
        try
        {
            frame.Caller = prevCurrent;
            frame.IsBarrier = true;
            t_current = frame;
            t_frameDepth++;
            return Dispatch(frame);
        }
        catch (OperationCanceledException)
        {
            AbandonResumedBodies(prevCurrent);
            throw;
        }
        finally
        {
            ExitBarrier(previousEntry);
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
