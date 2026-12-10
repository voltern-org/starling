// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Compiles a whole function chunk to one method that runs a call
/// without a <see cref="CallFrame"/>.</summary>
/// <remarks>
/// <para>The region is the whole chunk at operand-stack depth 0, and Return
/// and ReturnUndefined end it. A chunk compiles only when every reachable
/// instruction has an emitter; anything else, such as try, with, eval,
/// arguments, closures and tail calls, keeps the chunk interpreted. Every
/// local slot lives in an IL local.</para>
/// <para>The method pushes a <see cref="JitFrameRecord"/> after its argument
/// checks and pops it at each return. A value that does not fit the code's
/// typing deoptimizes: the code builds a frame with its locals and operand
/// stack and the interpreter finishes the call.</para>
/// </remarks>
internal sealed partial class LoopCompiler
{
    /// <summary>Operand-stack depth a compiled function may reach.</summary>
    private const int MaxFunctionStack = 256;

    private LocalBuilder _record = null!;

    /// <summary>Slots the bytecode treats as captured, holding a
    /// <see cref="Cell"/>. A compiled function creates no closure, so nothing
    /// else can reach such a cell: its value lives in the slot's IL local, and
    /// a deoptimization puts it in a new cell.</summary>
    private readonly HashSet<int> _cellSlots = [];
    private LocalBuilder? _deoptFrame;

    /// <summary>Compiles <paramref name="chunk"/> as a whole for calls with
    /// <paramref name="args"/>'s length. The argument values choose the
    /// representation of the parameters, no narrower than the state's
    /// typing allows. Returns null, with the reason in
    /// <paramref name="failure"/>, when the chunk cannot compile.</summary>
    public static Delegate? TryCompileFunction(Chunk chunk, JitFunctionState state, JsValue[] args, out string? failure)
    {
        if (chunk.LocalCount > JitFunctionState.MaxSlots || chunk.Code.Length > JitFunctionState.MaxCodeLength)
        {
            failure = "function too large";
            return null;
        }

        if (chunk.HasDirectEval || chunk.CapturesWith)
        {
            failure = "function reads its environment";
            return null;
        }

        try
        {
            var compiler = new LoopCompiler(chunk, 0, chunk.Code.Length, 0, MaxFunctionStack, state.Typing,
                function: true, argc: args.Length);
            failure = compiler.Analyze();
            if (failure is not null)
            {
                return null;
            }

            foreach (var insn in compiler._insns.Values)
            {
                if (insn.IsExit)
                {
                    failure = $"unsupported opcode {insn.Op}";
                    return null;
                }
            }

            compiler.ChooseFunctionLocals(args);
            compiler.WidenKinds();
            return compiler.EmitFunction(state);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
            return null;
        }
    }

    /// <summary>Gives every local slot a representation. A parameter starts
    /// with its argument's. A slot that some path reads before storing to it
    /// holds undefined there, so it is a JsValue. Any other slot starts at the
    /// narrowest representation, and <see cref="WidenKinds"/> widens it to
    /// what its stores hold.</summary>
    private void ChooseFunctionLocals(JsValue[] args)
    {
        var count = _chunk.LocalCount;
        var forced = new HashSet<int>();
        var ordered = new List<Insn>(_insns.Values);
        ordered.Sort((x, y) => x.Ip.CompareTo(y.Ip));
        var position = new Dictionary<int, int>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            position.Add(ordered[i].Ip, i);
            if (ordered[i].Op is Opcode.DeclareLocalTdz or Opcode.LoadLocalChecked or Opcode.BindCallee)
            {
                forced.Add(ordered[i].A);
            }

            if (ordered[i].Op is Opcode.InitCellLocal or Opcode.InitCellLocalTdz or Opcode.LoadCellLocal
                or Opcode.LoadCellLocalChecked or Opcode.StoreCellLocal or Opcode.StoreCellLocalChecked or Opcode.RefreshLetBinding)
            {
                forced.Add(ordered[i].A);
                _cellSlots.Add(ordered[i].A);
            }
        }

        // Definitely assigned slots: a forward pass that intersects at merges.
        var parameters = Math.Min(args.Length, count);
        var entryMask = parameters >= 64 ? ulong.MaxValue : (1UL << parameters) - 1;
        var assigned = new ulong[ordered.Count];
        Array.Fill(assigned, ulong.MaxValue);
        assigned[0] = entryMask;
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < ordered.Count; i++)
            {
                var insn = ordered[i];
                var after = assigned[i];
                if (insn.Op == Opcode.StoreLocal)
                {
                    after |= 1UL << insn.A;
                }
                else if (insn.Op == Opcode.DeclareLocal)
                {
                    after &= ~(1UL << insn.A);
                }

                if (!IsTerminator(insn.Op) && position.TryGetValue(insn.Next, out var next))
                {
                    changed |= Meet(assigned, next, after);
                }

                if (insn.Target >= 0 && position.TryGetValue(insn.Target, out var target))
                {
                    changed |= Meet(assigned, target, after);
                }
            }
        }

        var readsUndefined = new HashSet<int>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var insn = ordered[i];
            if (insn.Op is Opcode.LoadLocal or Opcode.LoadLocalChecked && (assigned[i] & (1UL << insn.A)) == 0)
            {
                readsUndefined.Add(insn.A);
            }
        }

        var narrowest = _allowInt32 ? LocalKind.Int32 : LocalKind.Number;
        for (var slot = 0; slot < count; slot++)
        {
            LocalKind kind;
            if (_typing == LocalTyping.Values || forced.Contains(slot) || readsUndefined.Contains(slot))
            {
                kind = LocalKind.Value;
            }
            else if (slot < args.Length)
            {
                kind = KindOf(args[slot], _allowInt32);
            }
            else
            {
                kind = narrowest;
            }

            _promoted.Add(slot, kind);
        }
    }

    private static bool Meet(ulong[] assigned, int at, ulong incoming)
    {
        var met = assigned[at] & incoming;
        if (met == assigned[at])
        {
            return false;
        }

        assigned[at] = met;
        return true;
    }

    private Delegate EmitFunction(JitFunctionState state)
    {
        var arrayForm = _argc > JitFunctionEntry.MaxFixedArity;
        var parameters = new List<Type> { typeof(JitFunctionClosure), typeof(JsVm), typeof(JitFrameStack), typeof(JsFunction), typeof(JsValue) };
        if (arrayForm)
        {
            parameters.Add(typeof(JsValue[]));
        }
        else
        {
            for (var i = 0; i < _argc; i++)
            {
                parameters.Add(typeof(JsValue));
            }
        }

        var method = new DynamicMethod(
            "js-fn:" + (_chunk.Name ?? "") + "/" + _argc.ToString(System.Globalization.CultureInfo.InvariantCulture),
            typeof(JsValue),
            [.. parameters],
            typeof(LoopCompiler).Module,
            skipVisibility: true);
        _il = method.GetILGenerator();
        _record = _il.DeclareLocal(typeof(int));
        _backEdgeCount = _il.DeclareLocal(typeof(int));
        _context = _il.DeclareLocal(typeof(CallFrame));
        var probe = _il.DeclareLocal(typeof(byte));
        var ordered = PrepareInstructions(out var usesUpvalues, out var usesTdz);
        var usesThis = false;
        foreach (var insn in ordered)
        {
            usesThis |= insn.Op == Opcode.LoadThis;
        }

        // Arguments first: a mismatch leaves before the record is pushed.
        var mismatch = _il.DefineLabel();
        var limit = _il.DefineLabel();
        if (arrayForm)
        {
            _il.Emit(OpCodes.Ldarg, ArgFirst);
            _il.Emit(OpCodes.Ldlen);
            _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Ldc_I4, _argc);
            _il.Emit(OpCodes.Bne_Un, mismatch);
        }

        foreach (var (slot, kind) in _promoted)
        {
            var local = _il.DeclareLocal(ClrType(kind));
            _slotLocals.Add(slot, local);
            if (slot >= _argc)
            {
                EmitDefault(kind);
                _il.Emit(OpCodes.Stloc, local);
                continue;
            }

            if (arrayForm)
            {
                _il.Emit(OpCodes.Ldarg, ArgFirst);
                _il.Emit(OpCodes.Ldc_I4, slot);
                _il.Emit(OpCodes.Ldelem, typeof(JsValue));
            }
            else
            {
                _il.Emit(OpCodes.Ldarg, (short)(ArgFirst + slot));
            }

            _il.Emit(OpCodes.Stloc, ValueTemp());
            EmitUnpack(kind, local, mismatch);
        }

        // The record, within the depth limit and the native stack budget.
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldfld, JitMembers.FramesDepth);
        _il.Emit(OpCodes.Stloc, _record);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldfld, JitMembers.FramesLimit);
        _il.Emit(OpCodes.Bge, limit);
        _il.Emit(OpCodes.Ldloca, probe);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldfld, JitMembers.FramesFloor);
        _il.Emit(OpCodes.Blt_Un, limit);
        // A call site that runs in a loop finds its callee in the record
        // already; comparing first skips the GC write barrier of the store.
        var record = _il.DeclareLocal(typeof(JitFrameRecord).MakeByRefType());
        var same = _il.DefineLabel();
        EmitRecordAddress();
        _il.Emit(OpCodes.Stloc, record);
        _il.Emit(OpCodes.Ldloc, record);
        _il.Emit(OpCodes.Ldfld, JitMembers.RecordFunction);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Beq, same);
        _il.Emit(OpCodes.Ldloc, record);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Stfld, JitMembers.RecordFunction);
        _il.MarkLabel(same);

        // Ip needs no reset: every throw through this activation comes from
        // a call or helper that stores it first.
        _il.Emit(OpCodes.Ldloc, record);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stfld, JitMembers.RecordCallIp);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stfld, JitMembers.FramesDepth);

        // A recursion without a loop never reaches a back-edge poll.
        var calls = _il.DeclareLocal(typeof(int));
        var polled = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldfld, JitMembers.FramesCalls);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, calls);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, calls);
        _il.Emit(OpCodes.Stfld, JitMembers.FramesCalls);
        _il.Emit(OpCodes.Ldloc, calls);
        _il.Emit(OpCodes.Ldc_I4, AbortCheckMask);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Brtrue, polled);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Call, JitMembers.CheckAbort);
        _il.MarkLabel(polled);

        if (usesThis && !_chunk.IsStrict)
        {
            var bound = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarga, ArgThis);
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueKind);
            _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Object);
            _il.Emit(OpCodes.Beq, bound);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Ldarg, ArgThis);
            _il.Emit(OpCodes.Call, JitMembers.CoerceThis);
            _il.Emit(OpCodes.Starg, ArgThis);
            _il.MarkLabel(bound);
        }

        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Ldfld, JitMembers.ClosureContext);
        _il.Emit(OpCodes.Stloc, _context);
        if (usesUpvalues)
        {
            _il.Emit(OpCodes.Ldarg, ArgFn);
            _il.Emit(OpCodes.Callvirt, JitMembers.FunctionUpvalues);
            _il.Emit(OpCodes.Stloc, _upvalues);
        }

        EmitCommonPrologue(usesTdz);
        EmitInstructions(ordered);

        _il.MarkLabel(mismatch);
        EmitEnterInterpreted(arrayForm, mismatch: true);
        _il.MarkLabel(limit);
        EmitEnterInterpreted(arrayForm, mismatch: false);

        var closure = new JitFunctionClosure([.. _closure], state.Context!, state);
        return method.CreateDelegate(arrayForm ? typeof(JitFunctionN) : JitMembers.FunctionDelegates[_argc], closure);
    }

    /// <summary>Returns what <see cref="JsVm.JitEnterInterpreted"/> returns
    /// for this call's arguments.</summary>
    private void EmitEnterInterpreted(bool arrayForm, bool mismatch)
    {
        if (arrayForm)
        {
            _il.Emit(OpCodes.Ldarg, ArgFirst);
            _il.Emit(OpCodes.Stloc, _arrayTemp);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I4, _argc);
            _il.Emit(OpCodes.Call, JitMembers.RentArgs);
            _il.Emit(OpCodes.Stloc, _arrayTemp);
            for (var i = 0; i < _argc; i++)
            {
                _il.Emit(OpCodes.Ldloc, _arrayTemp);
                _il.Emit(OpCodes.Ldc_I4, i);
                _il.Emit(OpCodes.Ldarg, (short)(ArgFirst + i));
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
            }
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Ldarg, ArgThis);
        _il.Emit(OpCodes.Ldloc, _arrayTemp);
        _il.Emit(arrayForm ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        _il.Emit(mismatch ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, JitMembers.EnterInterpreted);
        _il.Emit(OpCodes.Ret);
    }

    /// <summary>Pushes the address of this activation's record. The record
    /// array is read each time: a nested call may grow it.</summary>
    private void EmitRecordAddress()
    {
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldfld, JitMembers.FramesRecords);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldelema, typeof(JitFrameRecord));
    }

    private void EmitPopRecord()
    {
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Stfld, JitMembers.FramesDepth);
    }

    /// <summary>Emits a cell opcode of a compiled function on the slot's IL
    /// local (see <see cref="_cellSlots"/>). Returns false for any other opcode.</summary>
    private bool EmitFunctionCellOp(Insn insn)
    {
        var top = _stack.Count - 1;
        switch (insn.Op)
        {
            case Opcode.InitCellLocal:
                EmitConstant(JsValue.Undefined);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                return true;
            case Opcode.InitCellLocalTdz:
                _il.Emit(OpCodes.Ldloc, _tdz);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                return true;
            case Opcode.LoadCellLocal:
            case Opcode.LoadCellLocalChecked:
                _il.Emit(OpCodes.Ldloc, _slotLocals[insn.A]);
                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadCellLocalChecked)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                return true;
            case Opcode.StoreCellLocalChecked:
                EmitTdzCheck(_slotLocals[insn.A], insn);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                _stack.RemoveAt(top);
                return true;
            case Opcode.StoreCellLocal:
                EmitLoadValue(top);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                _stack.RemoveAt(top);
                return true;
            case Opcode.RefreshLetBinding:
                // Only a closure could hold the old cell.
                return true;
            default:
                return false;
        }
    }

    /// <summary>Pushes undefined for a JsValue, else zero of the representation.</summary>
    private void EmitDefault(LocalKind kind)
    {
        switch (kind)
        {
            case LocalKind.Number:
                _il.Emit(OpCodes.Ldc_R8, 0.0);
                break;
            case LocalKind.Int32:
            case LocalKind.Bool:
                _il.Emit(OpCodes.Ldc_I4_0);
                break;
            default:
                EmitConstant(JsValue.Undefined);
                break;
        }
    }

    /// <summary>Finishes the call in the interpreter from
    /// <paramref name="resumeIp"/> (complemented when a value did not fit
    /// its representation), with <paramref name="entries"/> on the operand
    /// stack, and returns its result.</summary>
    private void EmitDeopt(IReadOnlyList<Entry> entries, int resumeIp)
    {
        var frame = _deoptFrame ??= _il.DeclareLocal(typeof(CallFrame));
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Ldarg, ArgThis);
        _il.Emit(OpCodes.Ldc_I4, resumeIp);
        _il.Emit(OpCodes.Call, JitMembers.DeoptBegin);
        _il.Emit(OpCodes.Stloc, frame);
        foreach (var (slot, kind) in _promoted)
        {
            _il.Emit(OpCodes.Ldloc, frame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameLocals);
            _il.Emit(OpCodes.Ldc_I4, slot);
            EmitLoadAsValue(_slotLocals[slot], kind);
            if (_cellSlots.Contains(slot))
            {
                _il.Emit(OpCodes.Newobj, JitMembers.NewCell);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
            }

            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }

        if (entries.Count > 0)
        {
            _il.Emit(OpCodes.Ldloc, frame);
            _il.Emit(OpCodes.Ldc_I4, entries.Count);
            _il.Emit(OpCodes.Call, JitMembers.ExitStack);
            _il.Emit(OpCodes.Stloc, _arrayTemp);
            for (var d = 0; d < entries.Count; d++)
            {
                _il.Emit(OpCodes.Ldloc, _arrayTemp);
                _il.Emit(OpCodes.Ldc_I4, d);
                EmitLoadValue(entries[d], d);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
            }
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, frame);
        _il.Emit(OpCodes.Call, JitMembers.DeoptFinish);
        _il.Emit(OpCodes.Ret);
    }
}
