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
/// instruction has an emitter; anything else, such as with, eval, arguments,
/// generators and tail calls, keeps the chunk interpreted. Every local slot
/// lives in an IL local. A chunk compiles separately for [[Call]] and for
/// [[Construct]], whose body takes the allocated <c>this</c> and new.target
/// and applies the construct return coercion.</para>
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
    /// <see cref="Cell"/>. Unless <see cref="_realCells"/>, the function
    /// creates no closure, so nothing else can reach such a cell: its value
    /// lives in the slot's IL local, and a deoptimization puts it in a new cell.</summary>
    private readonly HashSet<int> _cellSlots = [];

    /// <summary>The function creates closures or promotes a parameter to a
    /// cell, so a cell slot's IL local holds the <see cref="Cell"/> itself,
    /// as the interpreter's slot does.</summary>
    private bool _realCells;

    /// <summary>The <see cref="Cell"/> of each upvalue the function reads or
    /// writes, by upvalue index, loaded once per call. A function's upvalue
    /// table and its cells never change after the function is created.</summary>
    private readonly Dictionary<int, LocalBuilder> _upvalueCells = [];

    /// <summary>The realm's uninitialized-this sentinel, when the code checks <c>this</c>.</summary>
    private LocalBuilder? _thisSentinel;
    private LocalBuilder? _deoptFrame;

    /// <summary>Compiles <paramref name="chunk"/> as a whole for calls with
    /// <paramref name="args"/>'s length. The argument values choose the
    /// representation of the parameters, no narrower than the state's
    /// typing allows. Returns null, with the reason in
    /// <paramref name="failure"/>, when the chunk cannot compile.</summary>
    public static Delegate? TryCompileFunction(Chunk chunk, JitFunctionState state, JsValue[] args, bool construct,
        bool derived, out string? failure)
    {
        if (chunk.LocalCount > JitFunctionState.MaxSlots || chunk.Code.Length > JitFunctionState.MaxCodeLength)
        {
            failure = "function too large";
            return null;
        }

        if (chunk.HasDirectEval || chunk.CapturesWith || chunk.ReadsArgumentsProperty)
        {
            failure = "function reads its environment";
            return null;
        }

        try
        {
            var compiler = new LoopCompiler(chunk, 0, chunk.Code.Length, 0, MaxFunctionStack, state.Typing,
                function: true, argc: args.Length, construct, derived);
            failure = compiler.Analyze();
            if (failure is not null)
            {
                return null;
            }

            failure = compiler.CheckFunctionOpcodes();
            if (failure is not null)
            {
                return null;
            }

            compiler.ChooseFunctionLocals(args);
            compiler.WidenKinds();
            if (construct && !derived && args.Length > 0 && state.FieldStores is null)
            {
                state.FieldStores = compiler.FindFieldStores();
            }

            return compiler.EmitFunction(state);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
            return null;
        }
    }

    private int[]? FindFieldStores()
    {
        var stores = new int[_argc];
        var ip = 0;
        for (var i = 0; i < stores.Length; i++)
        {
            if (!_insns.TryGetValue(ip, out var receiver) || receiver.Op is not (Opcode.LoadThis or Opcode.LoadThisChecked)
                || _insns[receiver.Next] is not { Op: Opcode.LoadLocal } arg || arg.A != i
                || _insns[arg.Next] is not { Op: Opcode.StoreProperty } store || store.B == ushort.MaxValue
                || _insns[store.Next] is not { Op: Opcode.Pop } pop)
            {
                return null;
            }

            stores[i] = store.B;
            ip = pop.Next;
        }

        return _insns[ip].Op == Opcode.ReturnUndefined ? stores : null;
    }

    /// <summary>Returns why a reachable instruction keeps the function
    /// interpreted in this mode, or null.</summary>
    private string? CheckFunctionOpcodes()
    {
        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit)
            {
                return $"unsupported opcode {insn.Op}";
            }

            switch (insn.Op)
            {
                // These read the derived constructor activation's own state.
                case Opcode.LoadSuperConstructor or Opcode.CallSuperCtor or Opcode.BindThis when !_derived:
                case Opcode.RunFieldInits or Opcode.LoadCallerArgs when !_construct:
                    return $"{insn.Op} outside a constructor body";
                // An arrow needs the constructor's frame for its super() and this.
                case Opcode.MakeClosure or Opcode.LoadFunction
                    when _derived && ((JsFunction)_chunk.Constants[insn.A]!).IsArrow:
                    return "derived constructor creates an arrow";
                case Opcode.MakeClosure or Opcode.PromoteParamCell:
                    _realCells = true;
                    break;
            }
        }

        return null;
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
                or Opcode.LoadCellLocalChecked or Opcode.StoreCellLocal or Opcode.StoreCellLocalChecked or Opcode.RefreshLetBinding
                or Opcode.PromoteParamCell)
            {
                forced.Add(ordered[i].A);
                _cellSlots.Add(ordered[i].A);
            }

            if (ordered[i].Op == Opcode.MakeClosure)
            {
                foreach (var capture in ((JsFunction)_chunk.Constants[ordered[i].A]!).Captures)
                {
                    if (capture.IsLocalCapture)
                    {
                        forced.Add(capture.Index);
                    }
                }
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

                if (!insn.Ends && position.TryGetValue(insn.Next, out var next))
                {
                    changed |= Meet(assigned, next, after);
                }

                if (insn.Target >= 0 && position.TryGetValue(insn.Target, out var target))
                {
                    changed |= Meet(assigned, target, after);
                }

                // A throw reaches the handler from inside the instruction, a
                // return the finally block it runs first.
                if (insn.Context is { } context)
                {
                    if (HandlerFor(context) is { } handler
                        && position.TryGetValue(handler.Catch ? handler.Try.CatchPc : handler.Try.FinallyPc, out var caught))
                    {
                        changed |= Meet(assigned, caught, assigned[i] & after);
                    }

                    var returnsFrom = insn.Op == Opcode.EndFinally ? context.Try.Parent : context;
                    if (insn.Op is Opcode.Return or Opcode.ReturnUndefined or Opcode.EndFinally
                        && FinallyForReturn(returnsFrom) is { } finalizer
                        && position.TryGetValue(finalizer.FinallyPc, out var final))
                    {
                        changed |= Meet(assigned, final, after);
                    }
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
        var arrayForm = _argc > JitFunctionEntry.MaxFixedArity || _construct;
        var parameters = new List<Type> { typeof(JitFunctionClosure), typeof(JsVm), typeof(JitFrameStack), typeof(JsFunction), typeof(JsValue) };
        if (arrayForm)
        {
            parameters.Add(typeof(JsValue[]));
            if (_construct)
            {
                parameters.Add(typeof(JsObject));
            }
        }
        else
        {
            for (var i = 0; i < _argc; i++)
            {
                parameters.Add(typeof(JsValue));
            }
        }

        var method = new DynamicMethod(
            (_construct ? "js-new:" : "js-fn:") + (_chunk.Name ?? "") + "/" + _argc.ToString(System.Globalization.CultureInfo.InvariantCulture),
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
        var checksThis = false;
        foreach (var insn in ordered)
        {
            usesThis |= insn.Op is Opcode.LoadThis or Opcode.LoadThisChecked or Opcode.MakeClosure or Opcode.LoadFunction;
            checksThis |= insn.Op is Opcode.LoadThisChecked;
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

        if (usesThis && !_chunk.IsStrict && !_construct)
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
            foreach (var insn in ordered)
            {
                if (insn.Op is Opcode.LoadUpvalue or Opcode.LoadUpvalueChecked or Opcode.StoreUpvalue or Opcode.StoreUpvalueChecked
                    && !_upvalueCells.ContainsKey(insn.A))
                {
                    var cell = _il.DeclareLocal(typeof(Cell));
                    _il.Emit(OpCodes.Ldloc, _upvalues);
                    _il.Emit(OpCodes.Ldc_I4, insn.A);
                    _il.Emit(OpCodes.Call, JitMembers.UpvalueCellOrValue);
                    _il.Emit(OpCodes.Stloc, cell);
                    _upvalueCells.Add(insn.A, cell);
                }
            }
        }

        EmitCommonPrologue(usesTdz);
        if (checksThis)
        {
            _thisSentinel = _il.DeclareLocal(typeof(JsObject));
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.ThisSentinel);
            _il.Emit(OpCodes.Stloc, _thisSentinel);
        }

        if (_tries.Count > 0)
        {
            BeginTryBlock();
            EmitInstructions(ordered);
            EndTryBlock();
        }
        else
        {
            EmitInstructions(ordered);
        }

        _il.MarkLabel(mismatch);
        EmitEnterInterpreted(arrayForm, mismatch: true);
        _il.MarkLabel(limit);
        EmitEnterInterpreted(arrayForm, mismatch: false);

        var closure = new JitFunctionClosure([.. _closure], state.Context!, state);
        var type = _construct ? typeof(JitConstructBody) : arrayForm ? typeof(JitFunctionN) : JitMembers.FunctionDelegates[_argc];
        return method.CreateDelegate(type, closure);
    }

    /// <summary>Returns what <see cref="JsVm.JitEnterInterpreted"/> returns
    /// for this call's arguments.</summary>
    private void EmitEnterInterpreted(bool arrayForm, bool mismatch)
    {
        if (_construct)
        {
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Ldarg, ArgClosure);
            _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
            _il.Emit(OpCodes.Ldarg, ArgFn);
            _il.Emit(OpCodes.Ldarg, ArgThis);
            _il.Emit(OpCodes.Ldarg, ArgFirst);
            _il.Emit(OpCodes.Ldarg, ArgNewTarget);
            _il.Emit(mismatch ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, JitMembers.ConstructInterpreted);
            _il.Emit(OpCodes.Ret);
            return;
        }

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
        if (_realCells)
        {
            return EmitRealCellOp(insn);
        }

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
            case Opcode.PromoteParamCell:
                return true;
            default:
                return false;
        }
    }

    /// <summary><see cref="EmitFunctionCellOp"/> when each cell slot's IL
    /// local holds its <see cref="Cell"/>, as the interpreter's slot does.</summary>
    private bool EmitRealCellOp(Insn insn)
    {
        var top = _stack.Count - 1;
        var local = _slotLocals.GetValueOrDefault(insn.A);
        switch (insn.Op)
        {
            case Opcode.InitCellLocal:
                EmitConstant(JsValue.Undefined);
                EmitStoreNewCell(local!);
                return true;
            case Opcode.InitCellLocalTdz:
                _il.Emit(OpCodes.Ldloc, _tdz);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                EmitStoreNewCell(local!);
                return true;
            case Opcode.PromoteParamCell:
                _il.Emit(OpCodes.Ldloc, local!);
                EmitStoreNewCell(local!);
                return true;
            case Opcode.RefreshLetBinding:
                EmitSlotCell(local!);
                _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
                EmitStoreNewCell(local!);
                return true;
            case Opcode.LoadCellLocal:
            case Opcode.LoadCellLocalChecked:
                EmitSlotCell(local!);
                _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadCellLocalChecked)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                return true;
            case Opcode.StoreCellLocal:
                EmitSlotCell(local!);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Stfld, JitMembers.CellValue);
                _stack.RemoveAt(top);
                return true;
            case Opcode.StoreCellLocalChecked:
                EmitSlotCell(local!);
                EmitCheckedCellStore(insn);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Pushes the <see cref="Cell"/> held in a cell slot's IL local.</summary>
    private void EmitSlotCell(LocalBuilder local)
    {
        _il.Emit(OpCodes.Ldloca, local);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
        _il.Emit(OpCodes.Castclass, typeof(Cell));
    }

    /// <summary>Pops a value into a new <see cref="Cell"/> stored in <paramref name="local"/>.</summary>
    private void EmitStoreNewCell(LocalBuilder local)
    {
        _il.Emit(OpCodes.Newobj, JitMembers.NewCell);
        _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
        _il.Emit(OpCodes.Stloc, local);
    }

    /// <summary>Emits an instruction that only a compiled function supports:
    /// try statements, constructs, closures and object and array literals.
    /// Returns false for any other opcode.</summary>
    private bool EmitFunctionOp(Insn insn, out bool fallsThrough)
    {
        var top = _stack.Count - 1;
        fallsThrough = true;
        switch (insn.Op)
        {
            case Opcode.EnterTry:
            case Opcode.LeaveTry:
            case Opcode.EndFinally:
            case Opcode.Throw:
                fallsThrough = EmitTryOp(insn);
                return true;
            case Opcode.LoadNewTarget:
                if (_construct)
                {
                    _il.Emit(OpCodes.Ldarg, ArgNewTarget);
                    _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                }
                else if (_chunk.IsArrow)
                {
                    _il.Emit(OpCodes.Ldarg, ArgFn);
                    _il.Emit(OpCodes.Call, JitMembers.LexicalNewTarget);
                }
                else
                {
                    EmitConstant(JsValue.Undefined);
                }

                PushResult(LocalKind.Value);
                break;
            case Opcode.BindThis:
                StoreIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Ldarg, ArgThis);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.BindThis);
                _il.Emit(OpCodes.Starg, ArgThis);
                _stack.RemoveAt(top);
                break;
            case Opcode.LoadSuperConstructor:
                _il.Emit(OpCodes.Ldarg, ArgFn);
                _il.Emit(OpCodes.Call, JitMembers.SuperConstructor);
                PushResult(LocalKind.Value);
                break;
            case Opcode.CallSuperCtor:
                StoreIp(insn.Next);
                EmitCallIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
                _il.Emit(OpCodes.Ldarg, ArgNewTarget);
                EmitLoadValue(top - 1);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.SuperConstruct);
                ReplaceTop(2, LocalKind.Value);
                break;
            case Opcode.RunFieldInits:
                StoreIp(insn.Next);
                EmitCallIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
                _il.Emit(OpCodes.Ldarg, ArgFn);
                _il.Emit(OpCodes.Ldarg, ArgThis);
                _il.Emit(OpCodes.Call, JitMembers.RunFieldInits);
                break;
            case Opcode.LoadCallerArgs:
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Ldarg, ArgFirst);
                _il.Emit(OpCodes.Call, JitMembers.CallerArgs);
                PushResult(LocalKind.Value);
                break;
            case Opcode.SetFunctionName:
                EmitHelperFrame();
                EmitLoadValue(top);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Call, JitMembers.SetFunctionName);
                break;
            case Opcode.MakeClosure:
            case Opcode.LoadFunction:
                EmitMakeClosure(insn);
                break;
            case Opcode.LoadUpvalue:
            case Opcode.LoadUpvalueChecked:
                _il.Emit(OpCodes.Ldloc, _upvalueCells[insn.A]);
                _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadUpvalueChecked)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                break;
            case Opcode.StoreUpvalue:
                EmitStoreTop(() => _il.Emit(OpCodes.Ldloc, _upvalueCells[insn.A]), () => _il.Emit(OpCodes.Stfld, JitMembers.CellValue));
                break;
            case Opcode.StoreUpvalueChecked:
                _il.Emit(OpCodes.Ldloc, _upvalueCells[insn.A]);
                EmitCheckedCellStore(insn);
                break;
            case Opcode.New:
                EmitNew(insn);
                break;
            default:
                return false;
        }

        fallsThrough = FallThrough(insn);
        return true;
    }

    /// <summary>Records <paramref name="ip"/> as the call site that
    /// frame-chain readers report while a callee runs.</summary>
    private void EmitCallIp(int ip)
    {
        EmitRecordAddress();
        _il.Emit(OpCodes.Ldc_I4, ip);
        _il.Emit(OpCodes.Stfld, JitMembers.RecordCallIp);
    }

    private void EmitMakeClosure(Insn insn)
    {
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldloc, _context);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Ldarg, ArgThis);
        if (_construct)
        {
            _il.Emit(OpCodes.Ldarg, ArgNewTarget);
        }
        else
        {
            _il.Emit(OpCodes.Ldnull);
        }

        _il.Emit(OpCodes.Ldc_I4, insn.A);
        var captures = insn.Op == Opcode.MakeClosure ? ((JsFunction)_chunk.Constants[insn.A]!).Captures : [];
        if (captures.Length == 0)
        {
            _il.Emit(OpCodes.Ldnull);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I4, captures.Length);
            _il.Emit(OpCodes.Newarr, typeof(JsValue));
            for (var i = 0; i < captures.Length; i++)
            {
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4, i);
                if (captures[i].IsLocalCapture)
                {
                    _il.Emit(OpCodes.Ldloc, _slotLocals[captures[i].Index]);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, _upvalues);
                    _il.Emit(OpCodes.Ldc_I4, captures[i].Index);
                    _il.Emit(OpCodes.Callvirt, JitMembers.UpvalueAt);
                }

                _il.Emit(OpCodes.Stelem, typeof(JsValue));
            }
        }

        _il.Emit(OpCodes.Call, JitMembers.MakeClosure);
        PushResult(LocalKind.Value);
    }

    private void EmitNew(Insn insn)
    {
        var argc = insn.A;
        var first = _stack.Count - argc - 1;
        StoreIp(insn.Next);
        EmitCallIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldc_I4, argc);
        _il.Emit(OpCodes.Call, JitMembers.RentConstructArgs);
        _il.Emit(OpCodes.Stloc, _arrayTemp);
        for (var i = 0; i < argc; i++)
        {
            _il.Emit(OpCodes.Ldloc, _arrayTemp);
            _il.Emit(OpCodes.Ldc_I4, i);
            EmitLoadValue(first + 1 + i);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _context);
        _il.Emit(OpCodes.Ldc_I4, insn.Next);
        EmitLoadValue(first);
        _il.Emit(OpCodes.Ldloc, _arrayTemp);
        _il.Emit(OpCodes.Call, JitMembers.New);
        ReplaceTop(argc + 1, LocalKind.Value);
    }

    /// <summary>Throws the ReferenceError for <c>this</c> before super() when
    /// <paramref name="value"/> holds the uninitialized-this sentinel.</summary>
    private void EmitThisCheck(LocalBuilder value, Insn insn)
    {
        var uninitialized = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
        _il.Emit(OpCodes.Ldloc, _thisSentinel!);
        _il.Emit(OpCodes.Beq, uninitialized);
        _cold.Add(() =>
        {
            _il.MarkLabel(uninitialized);
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.ThisError);
            _il.Emit(OpCodes.Throw);
        });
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
        if (_tryState is not null)
        {
            // The interpreter's frame handles throws from here on.
            SetTryState(0);
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, _record);
        _il.Emit(OpCodes.Ldarg, ArgFn);
        _il.Emit(OpCodes.Ldarg, ArgThis);
        if (_construct)
        {
            _il.Emit(OpCodes.Ldarg, ArgNewTarget);
            _il.Emit(OpCodes.Ldarg, ArgFirst);
        }
        else
        {
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Ldnull);
        }

        _il.Emit(OpCodes.Ldc_I4, resumeIp);
        _il.Emit(OpCodes.Call, JitMembers.DeoptBegin);
        _il.Emit(OpCodes.Stloc, frame);
        foreach (var (slot, kind) in _promoted)
        {
            _il.Emit(OpCodes.Ldloc, frame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameLocals);
            _il.Emit(OpCodes.Ldc_I4, slot);
            EmitLoadAsValue(_slotLocals[slot], kind);
            if (_cellSlots.Contains(slot) && !_realCells)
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

        EmitDeoptTryStack(frame, resumeIp < 0 ? ~resumeIp : resumeIp);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFunctionFrames);
        _il.Emit(OpCodes.Ldloc, frame);
        _il.Emit(OpCodes.Call, JitMembers.DeoptFinish);
        if (_tryState is not null)
        {
            _il.Emit(OpCodes.Stloc, _result!);
            _il.Emit(OpCodes.Leave, _epilogueRaw);
            return;
        }

        _il.Emit(OpCodes.Ret);
    }
}
