// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Try statements in a compiled function.</summary>
/// <remarks>
/// <para>Try statements nest lexically, so the try statement part that
/// encloses an instruction (<see cref="TryContext"/>) is the same on every
/// path to it, and so is where a throw, a return or the end of a finally
/// block goes. Only the completion a finally block replays is known at run
/// time; each try statement with a finally block keeps it in two IL locals.</para>
/// <para>The method body runs in one IL try block with a filter that accepts
/// a <see cref="JsThrow"/> while the code is in a part whose throw has a
/// handler in this function. <c>_tryState</c> names that part. The handler
/// adds the compiled frames the throw unwound to its stack, as the
/// interpreter's unwinder does, and re-enters the try block, which branches
/// to the catch or finally block. A try statement must start with an empty
/// operand stack.</para>
/// </remarks>
internal sealed partial class LoopCompiler
{
    private const int PendingNormal = 1;
    private const int PendingThrow = 2;
    private const int PendingReturn = 3;

    private enum TryPart
    {
        Body,
        Catch,
        Finally,
    }

    /// <summary>One try statement, found at its EnterTry.</summary>
    private sealed class TryStatement
    {
        public TryStatement(int catchPc, int finallyPc, TryContext? parent, int index)
        {
            CatchPc = catchPc;
            FinallyPc = finallyPc;
            Parent = parent;
            Body = new TryContext(this, TryPart.Body, 3 * index + 1);
            Catch = new TryContext(this, TryPart.Catch, 3 * index + 2);
            Finally = new TryContext(this, TryPart.Finally, 3 * index + 3);
        }

        public int CatchPc { get; }

        public int FinallyPc { get; }

        /// <summary>The part that encloses the statement.</summary>
        public TryContext? Parent { get; }

        public TryContext Body { get; }

        public TryContext Catch { get; }

        public TryContext Finally { get; }

        /// <summary>The completion the finally block replays, one of the
        /// <c>Pending*</c> constants, and its value.</summary>
        public LocalBuilder? Pending { get; set; }

        public LocalBuilder? PendingValue { get; set; }
    }

    private sealed record TryContext(TryStatement Try, TryPart Part, int Id);

    private readonly List<TryStatement> _tries = [];
    private readonly Dictionary<int, TryStatement> _tryAt = [];

    private LocalBuilder? _tryState;
    private LocalBuilder? _resumeAt;
    private LocalBuilder? _result;
    private Label _epilogue;
    private Label _epilogueRaw;

    /// <summary>The value <c>_tryState</c> holds on the fall-through path at
    /// the current emission point, or -1.</summary>
    private int _storedTryState = -1;

    /// <summary>Handler labels the try block's entry switch branches to, by index from 1.</summary>
    private readonly List<int> _handlerTargets = [];

    /// <summary>Follows an EnterTry, LeaveTry or EndFinally in
    /// <see cref="Analyze"/>: queues the handlers of a try statement and sets
    /// the context of the next instruction. Returns why the function cannot
    /// compile, or null.</summary>
    private string? AnalyzeTry(Stack<Insn> work, Insn insn, int depthOut, ref TryContext? next)
    {
        var context = insn.Context;
        switch (insn.Op)
        {
            case Opcode.EnterTry:
                if (depthOut != 0)
                {
                    return "try statement with a non-empty operand stack";
                }

                if (!_tryAt.TryGetValue(insn.Ip, out var statement))
                {
                    statement = new TryStatement(insn.A, insn.B, context, _tries.Count);
                    _tries.Add(statement);
                    _tryAt.Add(insn.Ip, statement);
                }

                next = statement.Body;
                if ((statement.CatchPc >= 0 && !Enqueue(work, statement.CatchPc, 1, statement.Catch))
                    || (statement.FinallyPc >= 0 && !Enqueue(work, statement.FinallyPc, 0, statement.Finally)))
                {
                    return "inconsistent try handler";
                }

                return null;
            case Opcode.LeaveTry:
                if (context is null || context.Part == TryPart.Finally)
                {
                    return "LeaveTry outside a try or catch block";
                }

                if (context.Try.FinallyPc >= 0)
                {
                    insn.Ends = true;
                    insn.Target = context.Try.FinallyPc;
                }
                else
                {
                    next = context.Try.Parent;
                }

                return null;
            default:
                if (context is null || context.Part != TryPart.Finally)
                {
                    return "EndFinally outside a finally block";
                }

                next = context.Try.Parent;
                return null;
        }
    }

    /// <summary>The block a throw in <paramref name="context"/> continues in:
    /// a catch block, or a finally block that replays the throw.</summary>
    private static (TryStatement Try, bool Catch)? HandlerFor(TryContext? context)
    {
        for (var c = context; c is not null; c = c.Try.Parent)
        {
            if (c.Part == TryPart.Body && c.Try.CatchPc >= 0)
            {
                return (c.Try, true);
            }

            if (c.Part != TryPart.Finally && c.Try.FinallyPc >= 0)
            {
                return (c.Try, false);
            }
        }

        return null;
    }

    /// <summary>The try statement whose finally block a return in
    /// <paramref name="context"/> runs first, as DivertReturnThroughFinally
    /// finds it, or null.</summary>
    private static TryStatement? FinallyForReturn(TryContext? context)
    {
        for (var c = context; c is not null; c = c.Try.Parent)
        {
            if (c.Part != TryPart.Finally && c.Try.FinallyPc >= 0)
            {
                return c.Try;
            }
        }

        return null;
    }

    /// <summary>What <c>_tryState</c> holds in <paramref name="context"/>:
    /// zero when a throw there leaves the function.</summary>
    private static int TryStateOf(TryContext? context) => HandlerFor(context) is null ? 0 : context!.Id;

    /// <summary>Declares the locals of the try statements and opens the IL
    /// try block, whose first instruction branches to the block a caught
    /// throw resumes in.</summary>
    private void BeginTryBlock()
    {
        _tryState = _il.DeclareLocal(typeof(int));
        _resumeAt = _il.DeclareLocal(typeof(int));
        _result = _il.DeclareLocal(typeof(JsValue));
        _epilogue = _il.DefineLabel();
        _epilogueRaw = _il.DefineLabel();
        foreach (var statement in _tries)
        {
            if (statement.FinallyPc >= 0)
            {
                statement.Pending = _il.DeclareLocal(typeof(int));
                statement.PendingValue = _il.DeclareLocal(typeof(JsValue));
            }

            if (statement.CatchPc >= 0)
            {
                _handlerTargets.Add(statement.CatchPc);
            }

            if (statement.FinallyPc >= 0)
            {
                _handlerTargets.Add(statement.FinallyPc);
            }
        }

        _retry = _il.DefineLabel();
        _il.MarkLabel(_retry);
        _il.Emit(OpCodes.Nop);
        _il.BeginExceptionBlock();
        var targets = new Label[_handlerTargets.Count + 1];
        var body = _il.DefineLabel();
        targets[0] = body;
        for (var i = 0; i < _handlerTargets.Count; i++)
        {
            targets[i + 1] = _insns[_handlerTargets[i]].Label;
        }

        _il.Emit(OpCodes.Ldloc, _resumeAt);
        _il.Emit(OpCodes.Switch, targets);
        _il.MarkLabel(body);
    }

    private Label _retry;

    /// <summary>Closes the IL try block with the filter and handler that
    /// route a caught throw, and emits the epilogues returns leave to.</summary>
    private void EndTryBlock()
    {
        _il.BeginExceptFilterBlock();
        _il.Emit(OpCodes.Isinst, typeof(JsThrow));
        _il.Emit(OpCodes.Ldnull);
        _il.Emit(OpCodes.Cgt_Un);
        _il.Emit(OpCodes.Ldloc, _tryState!);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Cgt_Un);
        _il.Emit(OpCodes.And);
        _il.BeginCatchBlock(null!);
        _il.Emit(OpCodes.Castclass, typeof(JsThrow));
        var exception = _il.DeclareLocal(typeof(JsThrow));
        var thrown = _il.DeclareLocal(typeof(JsValue));
        _il.Emit(OpCodes.Stloc, exception);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldloc, exception);
        _il.Emit(OpCodes.Call, JitMembers.Catch);
        _il.Emit(OpCodes.Stloc, thrown);

        var unhandled = _il.DefineLabel();
        var cases = new Label[3 * _tries.Count + 1];
        Array.Fill(cases, unhandled);
        var routes = new List<(Label Label, TryStatement Try, bool Catch)>();
        foreach (var statement in _tries)
        {
            foreach (var context in new[] { statement.Body, statement.Catch, statement.Finally })
            {
                if (HandlerFor(context) is { } handler)
                {
                    var label = _il.DefineLabel();
                    cases[context.Id] = label;
                    routes.Add((label, handler.Try, handler.Catch));
                }
            }
        }

        _il.Emit(OpCodes.Ldloc, _tryState!);
        _il.Emit(OpCodes.Switch, cases);
        _il.Emit(OpCodes.Br, unhandled);
        foreach (var (label, statement, toCatch) in routes)
        {
            _il.MarkLabel(label);
            if (toCatch)
            {
                _il.Emit(OpCodes.Ldloc, thrown);
                _il.Emit(OpCodes.Stloc, ValueLocal(0));
                _il.Emit(OpCodes.Ldc_I4, _handlerTargets.IndexOf(statement.CatchPc) + 1);
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I4, PendingThrow);
                _il.Emit(OpCodes.Stloc, statement.Pending!);
                _il.Emit(OpCodes.Ldloc, thrown);
                _il.Emit(OpCodes.Stloc, statement.PendingValue!);
                _il.Emit(OpCodes.Ldc_I4, _handlerTargets.IndexOf(statement.FinallyPc) + 1);
            }

            _il.Emit(OpCodes.Stloc, _resumeAt!);
            _il.Emit(OpCodes.Leave, _retry);
        }

        _il.MarkLabel(unhandled);
        _il.Emit(OpCodes.Rethrow);
        _il.EndExceptionBlock();

        _il.MarkLabel(_epilogue);
        _il.Emit(OpCodes.Ldloc, _result!);
        if (_construct)
        {
            EmitConstructResult();
        }

        _il.Emit(OpCodes.Ret);
        _il.MarkLabel(_epilogueRaw);
        _il.Emit(OpCodes.Ldloc, _result!);
        _il.Emit(OpCodes.Ret);
    }

    /// <summary>Keeps <c>_tryState</c> on the part that encloses
    /// <paramref name="insn"/>. A label may be reached from a handler.</summary>
    private void EmitTryState(Insn insn)
    {
        var state = TryStateOf(insn.Context);
        if (insn.IsLabel || state != _storedTryState)
        {
            SetTryState(state);
            _storedTryState = state;
        }
    }

    private void SetTryState(int state)
    {
        _il.Emit(OpCodes.Ldc_I4, state);
        _il.Emit(OpCodes.Stloc, _tryState!);
    }

    /// <summary>Emits EnterTry, LeaveTry, EndFinally or Throw. Returns true
    /// when control falls through.</summary>
    private bool EmitTryOp(Insn insn)
    {
        var context = insn.Context;
        switch (insn.Op)
        {
            case Opcode.EnterTry:
                return FallThrough(insn);
            case Opcode.LeaveTry:
                if (context!.Try.FinallyPc < 0)
                {
                    return FallThrough(insn);
                }

                _il.Emit(OpCodes.Ldc_I4, PendingNormal);
                _il.Emit(OpCodes.Stloc, context.Try.Pending!);
                Canonicalize();
                _il.Emit(OpCodes.Br, _insns[context.Try.FinallyPc].Label);
                return false;
            case Opcode.EndFinally:
                var statement = context!.Try;
                var normal = _il.DefineLabel();
                var replayReturn = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, statement.Pending!);
                _il.Emit(OpCodes.Ldc_I4, PendingNormal);
                _il.Emit(OpCodes.Beq, normal);
                _il.Emit(OpCodes.Ldloc, statement.Pending!);
                _il.Emit(OpCodes.Ldc_I4, PendingReturn);
                _il.Emit(OpCodes.Beq, replayReturn);
                StoreIp(insn.Next);
                SetTryState(TryStateOf(statement.Parent));
                _il.Emit(OpCodes.Ldloc, statement.PendingValue!);
                _il.Emit(OpCodes.Call, JitMembers.NewThrow);
                _il.Emit(OpCodes.Throw);
                _il.MarkLabel(replayReturn);
                EmitReturn(() => _il.Emit(OpCodes.Ldloc, statement.PendingValue!), statement.Parent);
                _il.MarkLabel(normal);
                return FallThrough(insn);
            default:
                StoreIp(insn.Next);
                EmitLoadValue(_stack.Count - 1);
                _il.Emit(OpCodes.Call, JitMembers.NewThrow);
                _il.Emit(OpCodes.Throw);
                _stack.RemoveAt(_stack.Count - 1);
                return false;
        }
    }

    /// <summary>Returns the value <paramref name="load"/> pushes from
    /// <paramref name="context"/>: through the finally block a return runs
    /// first, else from the function. The operand stack must be empty.</summary>
    private void EmitReturn(Action load, TryContext? context)
    {
        if (FinallyForReturn(context) is { } statement)
        {
            if (_stack.Count != 0)
            {
                throw new InvalidOperationException("return through finally with values on the operand stack");
            }

            load();
            _il.Emit(OpCodes.Stloc, statement.PendingValue!);
            _il.Emit(OpCodes.Ldc_I4, PendingReturn);
            _il.Emit(OpCodes.Stloc, statement.Pending!);
            _il.Emit(OpCodes.Br, _insns[statement.FinallyPc].Label);
            return;
        }

        load();
        EmitPopRecord();
        if (_tryState is not null)
        {
            _il.Emit(OpCodes.Stloc, _result!);
            _il.Emit(OpCodes.Leave, _epilogue);
            return;
        }

        if (_construct)
        {
            EmitConstructResult();
        }

        _il.Emit(OpCodes.Ret);
    }

    /// <summary>Replaces the returned value on the IL stack by the
    /// [[Construct]] result (§10.2.2 steps 10-15).</summary>
    private void EmitConstructResult()
    {
        var value = ValueTemp();
        _il.Emit(OpCodes.Stloc, value);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Ldarg, ArgThis);
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Call, JitMembers.ConstructResult);
    }

    /// <summary>With the deoptimization frame in <paramref name="frame"/>,
    /// gives it the try statements that enclose <paramref name="resumeIp"/>,
    /// outermost first.</summary>
    private void EmitDeoptTryStack(LocalBuilder frame, int resumeIp)
    {
        if (!_insns.TryGetValue(resumeIp, out var at) || at.Context is null)
        {
            return;
        }

        var chain = new List<TryContext>();
        for (var c = at.Context; c is not null; c = c.Try.Parent)
        {
            chain.Add(c);
        }

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var c = chain[i];
            _il.Emit(OpCodes.Ldloc, frame);
            _il.Emit(OpCodes.Ldc_I4, c.Try.CatchPc);
            _il.Emit(OpCodes.Ldc_I4, c.Try.FinallyPc);
            _il.Emit(OpCodes.Ldc_I4, (int)(c.Part switch
            {
                TryPart.Body => TryPhase.TryBody,
                TryPart.Catch => TryPhase.CatchBody,
                _ => TryPhase.RunningFinally,
            }));
            if (c.Part == TryPart.Finally)
            {
                _il.Emit(OpCodes.Ldloc, c.Try.Pending!);
                _il.Emit(OpCodes.Ldloc, c.Try.PendingValue!);
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                EmitConstant(JsValue.Undefined);
            }

            _il.Emit(OpCodes.Call, JitMembers.DeoptTry);
        }
    }
}
