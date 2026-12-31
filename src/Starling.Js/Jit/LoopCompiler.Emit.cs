// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed partial class LoopCompiler
{
    private const int AbortCheckMask = 0x3FF;

    // Parameters of the compiled method. A loop region takes (closure, vm,
    // frame, frames); a function body takes (closure, vm, frames, fn, this,
    // arguments...), with its JitFunctionClosure as the closure.
    private const short ArgClosure = 0;
    private const short ArgVm = 1;
    private const short ArgFrame = 2;
    private const short ArgLoopFrames = 3;
    private const short ArgFunctionFrames = 2;
    private const short ArgFn = 3;
    private const short ArgThis = 4;
    private const short ArgFirst = 5;
    private const short ArgNewTarget = 6;

    private short ArgFrames => _function ? ArgFunctionFrames : ArgLoopFrames;

    /// <summary>Where an operand-stack value lives within a block.</summary>
    private enum LocalKind
    {
        /// <summary>A <see cref="JsValue"/> in the depth's value local.</summary>
        Value = 0,

        /// <summary>A Number's payload in the depth's double local.</summary>
        Number,

        /// <summary>A Boolean in the depth's bool local.</summary>
        Bool,

        /// <summary>An int32 Number other than -0 in the depth's int local.</summary>
        Int32,
    }

    /// <summary>One operand-stack slot during emission. Its depth is its index
    /// on <see cref="_stack"/>, and a value in a local lives in that depth's local.</summary>
    private abstract record Entry;

    private sealed record InLocal(LocalKind Kind) : Entry;

    /// <summary>A value known at compile time. It needs no local.</summary>
    private sealed record Known(JsValue Value) : Entry;

    private static readonly InLocal ValueEntry = new(LocalKind.Value);
    private static readonly InLocal NumberEntry = new(LocalKind.Number);
    private static readonly InLocal BoolEntry = new(LocalKind.Bool);
    private static readonly InLocal IntEntry = new(LocalKind.Int32);

    private readonly List<Entry> _stack = [];
    private readonly List<JsValue> _closure = [];
    private readonly Dictionary<string, int> _closureSlots = new(StringComparer.Ordinal);
    private readonly List<Action> _cold = [];
    private readonly List<LocalBuilder> _valueLocals = [];
    private readonly List<LocalBuilder> _numberLocals = [];
    private readonly List<LocalBuilder> _boolLocals = [];
    private readonly List<LocalBuilder> _intLocals = [];
    private readonly Dictionary<int, LocalBuilder> _freshCells = [];
    private readonly HashSet<int> _rawLoadedSlots = [];
    private readonly Dictionary<int, LocalBuilder> _slotLocals = [];
    private readonly HashSet<int> _storedPromotedSlots = [];
    private readonly Dictionary<int, LocalBuilder> _globalLocals = [];
    private readonly Dictionary<int, LocalBuilder> _globalDirty = [];
    private readonly List<int> _writableGlobals = [];

    /// <summary>Writable cached globals whose locals may be out of date at the
    /// current emission point, because a helper call ran since the code last
    /// read them. Every cached global is up to date at a label.</summary>
    private readonly HashSet<int> _stale = [];

    /// <summary>While a cold slow path that rejoins the main code is emitted:
    /// the writable cached globals the main code holds up to date where it
    /// rejoins, which the slow path reads again after its helper call.</summary>
    private List<int>? _rejoinFresh;
    private ILGenerator _il = null!;
    private LocalBuilder _locals = null!;
    private LocalBuilder _upvalues = null!;
    private LocalBuilder _tdz = null!;
    private LocalBuilder _backEdgeCount = null!;
    private LocalBuilder _resume = null!;
    private LocalBuilder _arrayTemp = null!;
    private LocalBuilder _cellTemp = null!;
    private LocalBuilder? _wideTemp;
    private LocalBuilder? _valueTemp;
    private LocalBuilder? _doubleTemp;

    /// <summary>The name index of the last cached global the code read and
    /// has not yet reported to the VM, or -1.</summary>
    private LocalBuilder? _lastGlobalLoad;
    private Label _return;

    /// <summary>Whether the code has call sites.</summary>
    private bool _usesCalls;

    /// <summary>The VM's realm, which a compiled callee must have, when the code has call sites.</summary>
    private LocalBuilder? _realm;

    /// <summary>A compiled function's context frame (<see cref="JitFunctionClosure.Context"/>).</summary>
    private LocalBuilder _context = null!;

    /// <summary>Where every exit goes after writing the operand stack: it
    /// writes back the values the loop holds in locals, then returns.</summary>
    private Label _exitTail;

    private CompiledLoopBody Emit()
    {
        var method = new DynamicMethod(
            (_generator ? "js-gen:" + (_chunk.Name ?? "") : "js-loop@" + _header.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            typeof(long),
            [typeof(JitLoopClosure), typeof(JsVm), typeof(CallFrame), typeof(JitFrameStack)],
            typeof(LoopCompiler).Module,
            skipVisibility: true);
        _il = method.GetILGenerator();
        _locals = _il.DeclareLocal(typeof(JsValue[]));
        _backEdgeCount = _il.DeclareLocal(typeof(int));
        _resume = _il.DeclareLocal(typeof(int));
        _return = _il.DefineLabel();
        _exitTail = _il.DefineLabel();

        var ordered = PrepareInstructions(out var usesUpvalues, out var usesTdz);

        // A generator body runs one short step per call, so its parameters
        // may as well stay in registers.
        if (!_generator)
        {
            _il.Emit(OpCodes.Ldarga, ArgClosure);
            _il.Emit(OpCodes.Ldarga, ArgVm);
            _il.Emit(OpCodes.Ldarga, ArgFrame);
            _il.Emit(OpCodes.Call, JitMembers.KeepInFrame);
        }

        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldfld, JitMembers.FrameLocals);
        _il.Emit(OpCodes.Stloc, _locals);
        if (usesUpvalues)
        {
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameUpvalues);
            _il.Emit(OpCodes.Stloc, _upvalues);
        }

        EmitCommonPrologue(usesTdz);
        EmitVirtualResultsPrologue();
        EmitEntryGuards();
        if (_generator)
        {
            EmitGeneratorEntry();
        }

        EmitInstructions(ordered);

        _il.MarkLabel(_exitTail);
        EmitScalarSlots();
        EmitWriteBackPromotedLocals();
        EmitSyncGlobals();
        _il.MarkLabel(_return);
        _il.Emit(OpCodes.Ldloc, _backEdgeCount);
        _il.Emit(OpCodes.Conv_I8);
        _il.Emit(OpCodes.Ldc_I4, 32);
        _il.Emit(OpCodes.Shl);
        _il.Emit(OpCodes.Ldloc, _resume);
        _il.Emit(OpCodes.Conv_U8);
        _il.Emit(OpCodes.Or);
        _il.Emit(OpCodes.Ret);

        var closure = new JitLoopClosure([.. _closure], _inline?.Target, _inline?.LastName) { Pair = _pair?.Guard };
        return (CompiledLoopBody)method.CreateDelegate(typeof(CompiledLoopBody), closure);
    }

    /// <summary>Declares the shared locals and labels and returns the
    /// instructions in offset order, with what the code reads besides its
    /// operand stack.</summary>
    private List<Insn> PrepareInstructions(out bool usesUpvalues, out bool usesTdz)
    {
        _upvalues = _il.DeclareLocal(typeof(IReadOnlyList<JsValue>));
        _tdz = _il.DeclareLocal(typeof(JsObject));
        _arrayTemp = _il.DeclareLocal(typeof(JsValue[]));
        _cellTemp = _il.DeclareLocal(typeof(Cell));

        var ordered = new List<Insn>(_insns.Values);
        ordered.Sort((x, y) => x.Ip.CompareTo(y.Ip));
        if (!_function && !_generator)
        {
            ChooseMethodPair(ordered);
        }

        usesUpvalues = false;
        usesTdz = false;
        foreach (var insn in ordered)
        {
            if (insn.IsLabel)
            {
                insn.Label = _il.DefineLabel();
            }

            if (insn.IsExit)
            {
                continue;
            }

            if (insn.Op == Opcode.NewObject)
            {
                ChooseScalarLiteral(insn);
            }

            usesUpvalues |= insn.Op is Opcode.LoadUpvalue or Opcode.LoadUpvalueChecked or Opcode.LoadUpvalueCell
                or Opcode.StoreUpvalue or Opcode.StoreUpvalueChecked or Opcode.MakeClosure;
            usesTdz |= insn.Op is Opcode.DeclareLocalTdz or Opcode.InitCellLocalTdz or Opcode.LoadLocalChecked
                or Opcode.LoadCellLocalChecked or Opcode.StoreCellLocalChecked or Opcode.LoadUpvalueChecked
                or Opcode.StoreUpvalueChecked;
            _usesCalls |= insn.Op is Opcode.Call or Opcode.CallMethod or Opcode.PrepareSpreadArgs;
            if (insn.Op == Opcode.LoadLocal)
            {
                _rawLoadedSlots.Add(insn.A);
            }

            if ((insn.Op is Opcode.StoreLocal or Opcode.DeclareLocal) && _promoted.ContainsKey(insn.A))
            {
                _storedPromotedSlots.Add(insn.A);
            }
        }

        return ordered;
    }

    /// <summary>Loads what both kinds of compiled code keep in locals for the whole run.</summary>
    private void EmitCommonPrologue(bool usesTdz)
    {
        if (usesTdz)
        {
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.TdzSentinel);
            _il.Emit(OpCodes.Stloc, _tdz);
        }

        if (_usesCalls)
        {
            _realm = _il.DeclareLocal(typeof(JsRealm));
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.VmRealm);
            _il.Emit(OpCodes.Stloc, _realm);
        }
    }

    /// <summary>Emits the instructions in offset order, then the cold code.</summary>
    private void EmitInstructions(List<Insn> ordered)
    {
        // A generator body starts at its entries, not at its first instruction.
        var fallsThrough = !_generator;
        foreach (var insn in ordered)
        {
            if (insn.IsLabel || !fallsThrough)
            {
                if (fallsThrough)
                {
                    EmitRefreshStaleGlobals(_stack, insn.Ip);
                    Canonicalize();
                }

                ResetStack(insn.DepthIn);
                _stale.Clear();
                if (insn.IsLabel)
                {
                    _il.MarkLabel(insn.Label);
                }
            }

            fallsThrough = EmitInstruction(insn);
        }

        if (fallsThrough)
        {
            throw new InvalidOperationException("the region falls through its end");
        }

        for (var i = 0; i < _cold.Count; i++)
        {
            _cold[i]();
        }
    }

    /// <summary>Pushes the frame that helpers take: the loop's own frame, or
    /// the context frame that stands for a compiled function's chunk.</summary>
    private void EmitHelperFrame()
    {
        if (_function)
        {
            _il.Emit(OpCodes.Ldloc, _context);
        }
        else
        {
            _il.Emit(OpCodes.Ldarg, ArgFrame);
        }
    }

    /// <summary>Emits one instruction. Returns true when control falls through
    /// to the next instruction of the region.</summary>
    private bool EmitInstruction(Insn insn)
    {
        if (insn.IsExit)
        {
            EmitExit(_stack, insn.Ip);
            return false;
        }

        if (_tryState is not null)
        {
            EmitTryState(insn);
        }

        if (_carried is not null && EmitCarriedOperation(insn, _carried))
        {
            return FallThrough(insn);
        }

        if (_function && EmitFunctionCellOp(insn))
        {
            return FallThrough(insn);
        }

        if (_function && EmitFunctionOp(insn, out var fallsThrough))
        {
            return fallsThrough;
        }

        if (_fusedReads.Contains(insn.Ip) || (_literals.Count != 0 && EmitScalarInstruction(insn)))
        {
            return FallThrough(insn);
        }

        if (insn.Op is Opcode.LoadLocal or Opcode.LoadLocalChecked && EmitVirtualRead(insn))
        {
            return FallThrough(insn);
        }

        if (insn.Op is Opcode.DeclareLocal or Opcode.DeclareLocalTdz)
        {
            EmitClearVirtual(insn);
        }
        else if (insn.Op == Opcode.StoreLocal && EmitVirtualStore(insn))
        {
            return FallThrough(insn);
        }

        var top = _stack.Count - 1;
        switch (insn.Op)
        {
            case Opcode.Nop:
                break;
            case Opcode.LoadConst:
                _stack.Add(new Known(_chunk.Constants[insn.A] switch
                {
                    double d => JsValue.Number(d),
                    string s => JsValue.String(s),
                    _ => JsValue.Undefined,
                }));
                break;
            case Opcode.LoadTrue:
                _stack.Add(new Known(JsValue.True));
                break;
            case Opcode.LoadFalse:
                _stack.Add(new Known(JsValue.False));
                break;
            case Opcode.LoadNull:
                _stack.Add(new Known(JsValue.Null));
                break;
            case Opcode.LoadUndefined:
                _stack.Add(new Known(JsValue.Undefined));
                break;
            case Opcode.LoadZero:
                _stack.Add(new Known(JsValue.Zero));
                break;
            case Opcode.LoadArgumentCount:
                _stack.Add(new Known(JsValue.Number(_argc)));
                break;
            case Opcode.LoadThis:
            case Opcode.LoadThisChecked:
                if (_function)
                {
                    _il.Emit(OpCodes.Ldarg, ArgThis);
                }
                else
                {
                    _il.Emit(OpCodes.Ldarg, ArgFrame);
                    _il.Emit(OpCodes.Ldfld, JitMembers.FrameThis);
                }

                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadThisChecked)
                {
                    EmitThisCheck(ValueLocal(top + 1), insn);
                }

                break;
            case Opcode.NewObject:
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Call, JitMembers.NewObject);
                PushResult(LocalKind.Value);
                break;
            case Opcode.NewArray:
                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Call, JitMembers.NewArray);
                PushResult(LocalKind.Value);
                break;

            case Opcode.Pop:
                _stack.RemoveAt(top);
                break;
            case Opcode.Dup:
                CopyEntry(top, top + 1);
                break;
            case Opcode.Dup2:
                CopyEntry(top - 1, top + 1);
                CopyEntry(top, top + 2);
                break;
            case Opcode.Swap:
                EmitSwap();
                break;

            case Opcode.Add:
                EmitAdd(insn);
                break;
            case Opcode.Sub:
            case Opcode.Mul:
            case Opcode.Div:
            case Opcode.Mod:
            case Opcode.Pow:
            case Opcode.BitOr:
            case Opcode.BitAnd:
            case Opcode.BitXor:
            case Opcode.Shl:
            case Opcode.Shr:
            case Opcode.Ushr:
                EmitNumericBinary(insn);
                break;
            case Opcode.Neg:
            case Opcode.UnaryPlus:
            case Opcode.ToNumeric:
            case Opcode.Inc:
            case Opcode.Dec:
            case Opcode.BitNot:
                EmitNumericUnary(insn);
                break;
            case Opcode.ToStringValue:
                EmitToStringValue(insn);
                break;
            case Opcode.Not:
                EmitNot();
                break;
            case Opcode.Lt:
            case Opcode.LtEq:
            case Opcode.Gt:
            case Opcode.GtEq:
                EmitRelational(insn);
                break;
            case Opcode.StrictEq:
            case Opcode.StrictNEq:
                EmitStrictEquality(insn.Op == Opcode.StrictNEq);
                break;
            case Opcode.Eq:
            case Opcode.NEq:
                EmitLooseEquality(insn);
                break;
            case Opcode.TypeOf:
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.TypeOf);
                ReplaceTop(1, LocalKind.Value);
                break;
            case Opcode.Instanceof:
            case Opcode.In:
                StoreIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                _il.Emit(OpCodes.Ldc_I4, (int)insn.Op);
                EmitLoadValue(top - 1);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.Compare);
                ReplaceTop(2, LocalKind.Value);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;

            case Opcode.LoadLocal:
            case Opcode.LoadLocalChecked:
                var loadedKind = _promoted.GetValueOrDefault(insn.A, LocalKind.Value);
                if (_promoted.ContainsKey(insn.A))
                {
                    _il.Emit(OpCodes.Ldloc, _slotLocals[insn.A]);
                    PushResult(loadedKind);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, _locals);
                    _il.Emit(OpCodes.Ldc_I4, insn.A);
                    _il.Emit(OpCodes.Ldelem, typeof(JsValue));
                    PushResult(LocalKind.Value);
                }

                // A Number is never the uninitialized-binding sentinel.
                if (insn.Op == Opcode.LoadLocalChecked && loadedKind == LocalKind.Value)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                break;
            case Opcode.StoreLocal when _promoted.TryGetValue(insn.A, out var storedKind):
                if (!EmitStoreTyped(_slotLocals[insn.A], storedKind, insn))
                {
                    return false;
                }

                break;
            case Opcode.StoreLocal:
                EmitStoreTop(() =>
                {
                    _il.Emit(OpCodes.Ldloc, _locals);
                    _il.Emit(OpCodes.Ldc_I4, insn.A);
                }, () => _il.Emit(OpCodes.Stelem, typeof(JsValue)));
                break;
            case Opcode.DeclareLocal when _promoted.TryGetValue(insn.A, out var declaredKind):
                // A typed slot of a compiled function is never read before a
                // store, so its declaration only needs some value of its type.
                EmitDefault(declaredKind);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                break;
            case Opcode.DeclareLocalTdz when _function:
                _il.Emit(OpCodes.Ldloc, _tdz);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                break;
            case Opcode.BindCallee when _realCells && _cellSlots.Contains(insn.A):
                // A closure captures the name: write through its cell.
                EmitSlotCell(_slotLocals[insn.A]);
                _il.Emit(OpCodes.Ldarg, ArgFn);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stfld, JitMembers.CellValue);
                break;
            case Opcode.BindCallee:
                _il.Emit(OpCodes.Ldarg, ArgFn);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stloc, _slotLocals[insn.A]);
                break;
            case Opcode.Return:
                var returned = _stack[top];
                _stack.RemoveAt(top);
                if (_stack.Count > 0 && FinallyForReturn(insn.Context) is not null)
                {
                    throw new InvalidOperationException("return through finally with values on the operand stack");
                }

                EmitReturn(() => EmitLoadValue(returned, top), insn.Context);
                return false;
            case Opcode.ReturnUndefined:
                EmitReturn(() => EmitConstant(JsValue.Undefined), insn.Context);
                return false;
            case Opcode.DeclareLocal:
                _il.Emit(OpCodes.Ldloc, _locals);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                EmitConstant(JsValue.Undefined);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
                break;
            case Opcode.DeclareLocalTdz:
                _il.Emit(OpCodes.Ldloc, _locals);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Ldloc, _tdz);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
                break;
            case Opcode.InitCellLocal:
            case Opcode.InitCellLocalTdz:
                _il.Emit(OpCodes.Ldloc, _locals);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                if (insn.Op == Opcode.InitCellLocal)
                {
                    EmitConstant(JsValue.Undefined);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, _tdz);
                    _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                }

                _il.Emit(OpCodes.Newobj, JitMembers.NewCell);
                _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
                break;
            case Opcode.LoadCellLocal:
            case Opcode.LoadCellLocalChecked:
                EmitLocalCell(insn.A);
                _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadCellLocalChecked)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                break;
            case Opcode.StoreCellLocal:
                EmitStoreTop(() => EmitLocalCell(insn.A), () => _il.Emit(OpCodes.Stfld, JitMembers.CellValue));
                break;
            case Opcode.StoreCellLocalChecked:
                EmitLocalCell(insn.A);
                EmitCheckedCellStore(insn);
                break;
            case Opcode.RefreshLetBinding:
                EmitRefreshLetBinding(insn.A);
                break;

            case Opcode.LoadUpvalue:
            case Opcode.LoadUpvalueChecked:
                _il.Emit(OpCodes.Ldloc, _upvalues);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Call, JitMembers.ReadUpvalue);
                PushResult(LocalKind.Value);
                if (insn.Op == Opcode.LoadUpvalueChecked)
                {
                    EmitTdzCheck(ValueLocal(top + 1), insn);
                }

                break;
            case Opcode.LoadUpvalueCell:
                _il.Emit(OpCodes.Ldloc, _upvalues);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Callvirt, JitMembers.UpvalueAt);
                PushResult(LocalKind.Value);
                break;
            case Opcode.StoreUpvalue:
                EmitStoreTop(() =>
                {
                    _il.Emit(OpCodes.Ldloc, _upvalues);
                    _il.Emit(OpCodes.Ldc_I4, insn.A);
                    _il.Emit(OpCodes.Call, JitMembers.UpvalueCell);
                }, () => _il.Emit(OpCodes.Stfld, JitMembers.CellValue));
                break;
            case Opcode.StoreUpvalueChecked:
                _il.Emit(OpCodes.Ldloc, _upvalues);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Call, JitMembers.UpvalueCell);
                EmitCheckedCellStore(insn);
                break;

            case Opcode.LoadGlobal:
            case Opcode.LoadGlobalChecked:
                if (_globalLocals.TryGetValue(insn.A, out var globalSource))
                {
                    EmitEnsureGlobalValid(insn, readValue: true);
                    _il.Emit(OpCodes.Ldc_I4, insn.A);
                    _il.Emit(OpCodes.Stloc, _lastGlobalLoad!);
                    _il.Emit(OpCodes.Ldloc, globalSource);
                    PushResult(_cachedGlobals[insn.A]);
                    break;
                }

                EmitLoadGlobal(insn);
                break;
            case Opcode.StoreGlobal when _globalLocals.TryGetValue(insn.A, out var globalTarget):
                EmitEnsureGlobalValid(insn, readValue: false);
                if (!EmitStoreTyped(globalTarget, _cachedGlobals[insn.A], insn))
                {
                    return false;
                }

                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stloc, _globalDirty[insn.A]);
                break;
            case Opcode.StoreGlobal:
                StoreIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.StoreGlobal);
                _stack.RemoveAt(top);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;

            case Opcode.LoadProperty:
                // Both hits and misses invalidate globals, so write them back before the branch.
                StoreIp(insn.Next);
                var loaded = EmitTryLoadDataProperty(insn, top);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                EmitLoadValue(top);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Ldc_I4, insn.B);
                _il.Emit(OpCodes.Call, JitMembers.LoadProperty);
                MarkIfAny(loaded);
                ReplaceTop(1, LocalKind.Value);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;
            case Opcode.StoreProperty:
                StoreIp(insn.Next);
                var stored = EmitTryStoreSlot(insn, top);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                EmitLoadValue(top - 1);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Ldc_I4, insn.A);
                _il.Emit(OpCodes.Ldc_I4, insn.B);
                _il.Emit(OpCodes.Call, JitMembers.StoreProperty);
                MarkIfAny(stored);
                MoveEntry(top, top - 1);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;
            case Opcode.DefineDataProperty:
                EmitDefineDataProperty(insn);
                break;
            case Opcode.ArrayAppend:
            case Opcode.ArrayAppendHole:
                // The target is an array the code is still building, so the
                // append neither throws nor runs script.
                var target = insn.Op == Opcode.ArrayAppend ? top - 1 : top;
                EmitLoadValue(target);
                _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
                _il.Emit(OpCodes.Castclass, typeof(JsArray));
                if (insn.Op == Opcode.ArrayAppend)
                {
                    EmitLoadValue(top);
                    _il.Emit(OpCodes.Call, JitMembers.ArrayAppend);
                    _stack.RemoveAt(top);
                }
                else
                {
                    _il.Emit(OpCodes.Call, JitMembers.ArrayAppendHole);
                }

                break;
            case Opcode.ForOfStep:
                return EmitForOfStep(insn);
            case Opcode.LoadComputed:
                EmitLoadComputed(insn);
                break;
            case Opcode.StoreComputed:
                StoreIp(insn.Next);
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitHelperFrame();
                EmitLoadValue(top - 2);
                EmitLoadValue(top - 1);
                EmitLoadValue(top);
                _il.Emit(OpCodes.Call, JitMembers.StoreComputed);
                MoveEntry(top, top - 2);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;

            case Opcode.DeclareGlobalVar:
                EmitCold(insn, 0);
                _il.Emit(OpCodes.Pop);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;
            case Opcode.ForInKeyExists:
            case Opcode.DeleteProperty:
                EmitCold(insn, 2);
                PushResult(LocalKind.Value);
                EmitInvalidateGlobals(_stack, insn.Next);
                break;

            case Opcode.Jump:
                EmitGoto(insn, insn.Target);
                return false;
            case Opcode.JumpIfTrue:
            case Opcode.JumpIfFalse:
            case Opcode.JumpIfNotNullish:
                return EmitConditionalJump(insn);

            case Opcode.CallMethod when insn == _pair?.First:
                EmitMethodPair(_pair);
                break;
            case Opcode.CallMethod when insn == _pair?.Second:
                break;
            case Opcode.Call when insn == _inline?.Call:
                EmitInlineCall(_inline);
                break;
            case Opcode.Call:
            case Opcode.CallMethod:
                return EmitCall(insn);
            case Opcode.PrepareSpreadArgs:
                {
                    var first = _stack.Count - insn.A;
                    var declined = ColdExit([.. _stack], insn.Ip);
                    StoreIp(insn.Next);
                    _il.Emit(OpCodes.Ldarg, ArgVm);
                    _il.Emit(OpCodes.Ldarg, ArgFrames);
                    EmitLoadValue(_stack.Count - 2);
                    EmitReceiver(insn.A == 3, first);
                    EmitLoadValue(_stack.Count - 1);
                    _il.Emit(OpCodes.Ldloca, ValueTemp());
                    _il.Emit(OpCodes.Call, JitMembers.LoopSpreadCall);
                    _il.Emit(OpCodes.Brfalse, declined);
                    _il.Emit(OpCodes.Ldloc, ValueTemp());
                    _il.Emit(OpCodes.Stloc, ValueLocal(first));
                    _stack.RemoveRange(first, insn.A);
                    _stack.Add(ValueEntry);
                    EmitInvalidateGlobals(_stack, insn.Next);
                    break;
                }

            default:
                throw new InvalidOperationException($"no emitter for {insn.Op}");
        }

        return FallThrough(insn);
    }

    /// <summary>True when the next instruction is in the region; otherwise
    /// emits an exit to it.</summary>
    private bool FallThrough(Insn insn)
    {
        if (_insns.ContainsKey(insn.Next))
        {
            return true;
        }

        EmitExit(_stack, insn.Next);
        return false;
    }

    // ----- Operand-stack bookkeeping -----

    private LocalBuilder Local(LocalKind kind, int depth)
    {
        var (list, type) = kind switch
        {
            LocalKind.Value => (_valueLocals, typeof(JsValue)),
            LocalKind.Number => (_numberLocals, typeof(double)),
            LocalKind.Int32 => (_intLocals, typeof(int)),
            _ => (_boolLocals, typeof(bool)),
        };
        while (list.Count <= depth)
        {
            list.Add(_il.DeclareLocal(type));
        }

        return list[depth];
    }

    private LocalBuilder ValueLocal(int depth) => Local(LocalKind.Value, depth);

    private static InLocal EntryOf(LocalKind kind) => kind switch
    {
        LocalKind.Value => ValueEntry,
        LocalKind.Number => NumberEntry,
        LocalKind.Int32 => IntEntry,
        _ => BoolEntry,
    };

    /// <summary>Stores the value on the IL stack as a new top-of-stack slot.</summary>
    private void PushResult(LocalKind kind)
    {
        _il.Emit(OpCodes.Stloc, Local(kind, _stack.Count));
        _stack.Add(EntryOf(kind));
    }

    /// <summary>Replaces the top <paramref name="count"/> slots by the value on the IL stack.</summary>
    private void ReplaceTop(int count, LocalKind kind)
    {
        _stack.RemoveRange(_stack.Count - count, count);
        PushResult(kind);
    }

    private void ResetStack(int depth)
    {
        _stack.Clear();
        for (var d = 0; d < depth; d++)
        {
            _stack.Add(ValueEntry);
        }
    }

    /// <summary>Moves every slot to its depth's value local, the layout every
    /// branch target expects.</summary>
    private void Canonicalize()
    {
        for (var d = 0; d < _stack.Count; d++)
        {
            if (_stack[d] is InLocal { Kind: LocalKind.Value })
            {
                continue;
            }

            EmitLoadValue(_stack[d], d);
            _il.Emit(OpCodes.Stloc, ValueLocal(d));
            _stack[d] = ValueEntry;
        }
    }

    /// <summary>Copies the slot at <paramref name="from"/> to the new top of
    /// stack at <paramref name="to"/>.</summary>
    private void CopyEntry(int from, int to)
    {
        var entry = _stack[from];
        if (entry is InLocal local)
        {
            _il.Emit(OpCodes.Ldloc, Local(local.Kind, from));
            _il.Emit(OpCodes.Stloc, Local(local.Kind, to));
        }

        _stack.Add(entry);
    }

    /// <summary>Pops down to <paramref name="to"/> and leaves the slot that was
    /// at <paramref name="from"/> on top.</summary>
    private void MoveEntry(int from, int to)
    {
        var entry = _stack[from];
        if (entry is InLocal local)
        {
            _il.Emit(OpCodes.Ldloc, Local(local.Kind, from));
            _il.Emit(OpCodes.Stloc, Local(local.Kind, to));
        }

        _stack.RemoveRange(to, _stack.Count - to);
        _stack.Add(entry);
    }

    private void EmitSwap()
    {
        var d = _stack.Count - 2;
        var below = _stack[d];
        var above = _stack[d + 1];
        if (below is InLocal b)
        {
            _il.Emit(OpCodes.Ldloc, Local(b.Kind, d));
        }

        if (above is InLocal a)
        {
            _il.Emit(OpCodes.Ldloc, Local(a.Kind, d + 1));
            _il.Emit(OpCodes.Stloc, Local(a.Kind, d));
        }

        if (below is InLocal b2)
        {
            _il.Emit(OpCodes.Stloc, Local(b2.Kind, d + 1));
        }

        _stack[d] = above;
        _stack[d + 1] = below;
    }

    // ----- Loading slots -----

    private void EmitLoadValue(int depth) => EmitLoadValue(_stack[depth], depth);

    /// <summary>Pushes the slot as a <see cref="JsValue"/>.</summary>
    private void EmitLoadValue(Entry entry, int depth)
    {
        switch (entry)
        {
            case InLocal { Kind: LocalKind.Value }:
                _il.Emit(OpCodes.Ldloc, ValueLocal(depth));
                break;
            case InLocal { Kind: LocalKind.Number }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Number, depth));
                _il.Emit(OpCodes.Call, JitMembers.NumberValue);
                break;
            case InLocal { Kind: LocalKind.Int32 }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Int32, depth));
                _il.Emit(OpCodes.Conv_R8);
                _il.Emit(OpCodes.Call, JitMembers.NumberValue);
                break;
            case InLocal:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Bool, depth));
                _il.Emit(OpCodes.Call, JitMembers.BooleanValue);
                break;
            case Known known:
                EmitConstant(known.Value);
                break;
            case Literal literal:
                EmitLiteral(literal);
                break;
        }
    }

    private void EmitConstant(JsValue value)
    {
        switch (value.Kind)
        {
            case JsValueKind.Undefined:
                _il.Emit(OpCodes.Ldsfld, JitMembers.Undefined);
                break;
            case JsValueKind.Null:
                _il.Emit(OpCodes.Ldsfld, JitMembers.Null);
                break;
            case JsValueKind.Boolean:
                _il.Emit(OpCodes.Ldsfld, value.AsBool ? JitMembers.True : JitMembers.False);
                break;
            case JsValueKind.Number:
                _il.Emit(OpCodes.Ldc_R8, value.AsNumber);
                _il.Emit(OpCodes.Call, JitMembers.NumberValue);
                break;
            case JsValueKind.String:
                var text = value.AsString;
                if (!_closureSlots.TryGetValue(text, out var slot))
                {
                    slot = _closure.Count;
                    _closure.Add(value);
                    _closureSlots.Add(text, slot);
                }

                _il.Emit(OpCodes.Ldarg, ArgClosure);
                _il.Emit(OpCodes.Ldfld, _function ? JitMembers.ClosureStrings : JitMembers.LoopStrings);

                _il.Emit(OpCodes.Ldc_I4, slot);
                _il.Emit(OpCodes.Ldelem, typeof(JsValue));
                break;
            default:
                throw new InvalidOperationException($"no constant form for {value.Kind}");
        }
    }

    private static bool IsNumber(Entry entry)
        => entry is InLocal { Kind: LocalKind.Number or LocalKind.Int32 } || (entry is Known k && k.Value.IsNumber);

    /// <summary>True when the slot may hold a Number at run time.</summary>
    private static bool CanBeNumber(Entry entry)
        => entry is InLocal { Kind: LocalKind.Value or LocalKind.Number or LocalKind.Int32 } || (entry is Known k && k.Value.IsNumber);

    /// <summary>The slot's representation for <see cref="ResultKind"/>: a
    /// constant counts as an int32 when int32 arithmetic is allowed.</summary>
    private LocalKind KindOf(Entry entry) => entry switch
    {
        InLocal { Kind: LocalKind.Bool } => LocalKind.Value,
        InLocal local => local.Kind,
        Known known => KindOf(known.Value, _allowInt32),
        _ => LocalKind.Value,
    };

    /// <summary>True when the slot holds an int32 that int arithmetic may use.</summary>
    private bool IsInt32(Entry entry) => KindOf(entry) == LocalKind.Int32;

    /// <summary>Adds the slow path of an operator as cold code that rejoins at
    /// <paramref name="done"/>, when some operand needed a run-time Number check.</summary>
    private void AddSlowPath(Label slow, Label done, bool anyChecked, Action emitSlow)
    {
        if (!anyChecked)
        {
            return;
        }

        var rejoinFresh = new List<int>();
        foreach (var index in _writableGlobals)
        {
            if (!_stale.Contains(index))
            {
                rejoinFresh.Add(index);
            }
        }

        _cold.Add(() =>
        {
            _il.MarkLabel(slow);
            _rejoinFresh = rejoinFresh;
            emitSlow();
            _rejoinFresh = null;
            _il.Emit(OpCodes.Br, done);
        });
    }

    private static bool NeedsCheck(Entry entry) => entry is InLocal { Kind: LocalKind.Value };

    /// <summary>Branches to <paramref name="notNumber"/> unless the slot holds a Number.</summary>
    private void EmitNumberCheck(Entry entry, int depth, Label notNumber)
    {
        if (entry is InLocal { Kind: LocalKind.Value })
        {
            EmitKind(depth);
            _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Number);
            _il.Emit(OpCodes.Bne_Un, notNumber);
        }
    }

    private void EmitKind(int depth)
    {
        _il.Emit(OpCodes.Ldloca, ValueLocal(depth));
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueKind);
    }

    /// <summary>Pushes the slot's double. The slot must hold a Number.</summary>
    private void EmitLoadDouble(Entry entry, int depth)
    {
        switch (entry)
        {
            case InLocal { Kind: LocalKind.Number }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Number, depth));
                break;
            case InLocal { Kind: LocalKind.Int32 }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Int32, depth));
                _il.Emit(OpCodes.Conv_R8);
                break;
            case InLocal { Kind: LocalKind.Value }:
                _il.Emit(OpCodes.Ldloca, ValueLocal(depth));
                _il.Emit(OpCodes.Ldfld, JitMembers.ValueNumber);
                break;
            case Known known:
                _il.Emit(OpCodes.Ldc_R8, known.Value.AsNumber);
                break;
            default:
                throw new InvalidOperationException("slot is not a Number");
        }
    }

    /// <summary>Pushes ToInt32 of the slot's double.</summary>
    private void EmitLoadInt32(Entry entry, int depth)
    {
        if (entry is Known known)
        {
            _il.Emit(OpCodes.Ldc_I4, JitOps.ToInt32(known.Value.AsNumber));
            return;
        }

        if (entry is InLocal { Kind: LocalKind.Int32 })
        {
            _il.Emit(OpCodes.Ldloc, Local(LocalKind.Int32, depth));
            return;
        }

        EmitLoadDouble(entry, depth);
        _il.Emit(OpCodes.Call, JitMembers.ToInt32);
    }

    // ----- Control flow -----

    /// <summary>Prepares for a helper call that can throw: the interpreter's
    /// handler reads the throwing instruction from the frame and, in a frame
    /// with a try, the locals from the frame's slots. The method has no
    /// exception handler, so the promoted locals stay in registers between
    /// these points. A compiled function only records the instruction.</summary>
    private void StoreIp(int ip)
    {
        if (_function)
        {
            EmitRecordAddress();
            _il.Emit(OpCodes.Ldc_I4, ip);
            _il.Emit(OpCodes.Stfld, JitMembers.RecordIp);
            return;
        }

        if (_generator)
        {
            // No handler in a generator frame catches a throw from compiled
            // code (see TryResumeCompiledGenerator), so its locals stay put.
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldc_I4, ip);
            _il.Emit(OpCodes.Stfld, JitMembers.FrameJitIp);
            EmitSyncGlobals();
            return;
        }

        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldc_I4, ip);
        _il.Emit(OpCodes.Stfld, JitMembers.FrameIp);
        if (_frameMayCatch)
        {
            EmitWriteBackPromotedLocals();
        }

        EmitSyncGlobals();
    }

    /// <summary>Writes <paramref name="entries"/> above the entry depth of the
    /// frame's operand stack and returns <paramref name="resumeIp"/> to the
    /// interpreter.</summary>
    private void EmitExit(IReadOnlyList<Entry> entries, int resumeIp)
    {
        if (_function)
        {
            EmitScalarSlots();
            EmitDeopt(entries, resumeIp);
            return;
        }

        EmitMaterializeResults();
        if (_generator)
        {
            EmitGeneratorExitStack(entries);
        }
        else if (entries.Count > 0)
        {
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldc_I4, _entrySp + entries.Count);
            _il.Emit(OpCodes.Call, JitMembers.ExitStack);
            _il.Emit(OpCodes.Stloc, _arrayTemp);
            for (var d = 0; d < entries.Count; d++)
            {
                _il.Emit(OpCodes.Ldloc, _arrayTemp);
                _il.Emit(OpCodes.Ldc_I4, _entrySp + d);
                EmitLoadValue(entries[d], d);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
            }
        }

        _il.Emit(OpCodes.Ldc_I4, resumeIp);
        _il.Emit(OpCodes.Stloc, _resume);
        _il.Emit(OpCodes.Br, _exitTail);
    }

    /// <summary>Writes the whole operand stack of a generator body to its
    /// frame, which it entered with that stack in locals. The frame's array
    /// usually has room, so the code sets the depth itself.</summary>
    private void EmitGeneratorExitStack(IReadOnlyList<Entry> entries)
    {
        var grow = _il.DefineLabel();
        var write = _il.DefineLabel();
        var count = entries.Count;
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldfld, JitMembers.FrameStack);
        _il.Emit(OpCodes.Stloc, _arrayTemp);
        _il.Emit(OpCodes.Ldloc, _arrayTemp);
        _il.Emit(OpCodes.Ldlen);
        _il.Emit(OpCodes.Conv_I4);
        _il.Emit(OpCodes.Ldc_I4, count);
        _il.Emit(OpCodes.Blt, grow);
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldc_I4, count);
        _il.Emit(OpCodes.Stfld, JitMembers.FrameSp);
        if (count > 0)
        {
            var high = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameMaxSp);
            _il.Emit(OpCodes.Ldc_I4, count);
            _il.Emit(OpCodes.Bge, high);
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldc_I4, count);
            _il.Emit(OpCodes.Stfld, JitMembers.FrameMaxSp);
            _il.MarkLabel(high);
        }

        _il.Emit(OpCodes.Br, write);
        _il.MarkLabel(grow);
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldc_I4, count);
        _il.Emit(OpCodes.Call, JitMembers.ExitStack);
        _il.Emit(OpCodes.Stloc, _arrayTemp);
        _il.MarkLabel(write);
        for (var d = 0; d < count; d++)
        {
            _il.Emit(OpCodes.Ldloc, _arrayTemp);
            _il.Emit(OpCodes.Ldc_I4, d);
            EmitLoadValue(entries[d], d);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }
    }

    /// <summary>Starts a generator body at the entry that
    /// <see cref="CallFrame.Ip"/> names, with the frame's operand stack in
    /// the value locals. The caller enters only at a compiled entry.</summary>
    private void EmitGeneratorEntry()
    {
        var at = _il.DeclareLocal(typeof(int));
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldfld, JitMembers.FrameIp);
        _il.Emit(OpCodes.Stloc, at);
        var remaining = _generatorEntries.Count;
        foreach (var ip in _generatorEntries)
        {
            var entry = _insns[ip];
            var other = _il.DefineLabel();
            if (--remaining > 0)
            {
                _il.Emit(OpCodes.Ldloc, at);
                _il.Emit(OpCodes.Ldc_I4, ip);
                _il.Emit(OpCodes.Bne_Un, other);
            }

            for (var d = 0; d < entry.DepthIn; d++)
            {
                _il.Emit(OpCodes.Ldarg, ArgFrame);
                _il.Emit(OpCodes.Ldfld, JitMembers.FrameStack);
                _il.Emit(OpCodes.Ldc_I4, d);
                _il.Emit(OpCodes.Ldelem, typeof(JsValue));
                _il.Emit(OpCodes.Stloc, ValueLocal(d));
            }

            _il.Emit(OpCodes.Br, entry.Label);
            _il.MarkLabel(other);
        }
    }

    /// <summary>Loads the promoted locals and the cached globals. Returns the
    /// complement of the header, before any work, when the frame's locals
    /// have escaped, a global binding changed kind, or a value does not fit
    /// the representation it was compiled for.</summary>
    private void EmitEntryGuards()
    {
        var needsLocalGuard = _promoted.Count != 0 || _scalarSlots.Count != 0;
        if (!needsLocalGuard && _cachedGlobals.Count == 0)
        {
            return;
        }

        var bail = _il.DefineLabel();
        var start = _il.DefineLabel();
        if (needsLocalGuard)
        {
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameLocalsEscaped);
            _il.Emit(OpCodes.Brtrue, bail);
            foreach (var (slot, kind) in _promoted)
            {
                var local = _il.DeclareLocal(ClrType(kind));
                _slotLocals.Add(slot, local);
                _il.Emit(OpCodes.Ldloc, _locals);
                _il.Emit(OpCodes.Ldc_I4, slot);
                _il.Emit(OpCodes.Ldelem, typeof(JsValue));
                _il.Emit(OpCodes.Stloc, ValueTemp());
                EmitUnpack(kind, local, bail);
            }

            if (_carried is not null)
            {
                EmitCarriedGuards(_carried, bail);
            }
        }

        if (_cachedGlobals.Count > 0)
        {
            _lastGlobalLoad = _il.DeclareLocal(typeof(int));
            _il.Emit(OpCodes.Ldc_I4_M1);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
            foreach (var (index, kind) in _cachedGlobals)
            {
                var local = _il.DeclareLocal(ClrType(kind));
                _globalLocals.Add(index, local);
                var binding = _globalBindings[index];
                EmitReadGlobalBinding(index);
                _il.Emit(OpCodes.Ldc_I4, (int)binding);
                _il.Emit(OpCodes.Bne_Un, bail);
                EmitUnpack(kind, local, bail);
                EmitInlineGuards(index, bail);
                if (binding is CachedGlobalKind.Writable or CachedGlobalKind.HeldAccessor)
                {
                    _writableGlobals.Add(index);
                    if (_storedGlobals.Contains(index))
                    {
                        var dirty = _il.DeclareLocal(typeof(bool));
                        _globalDirty.Add(index, dirty);
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Stloc, dirty);
                    }
                }
            }
        }

        _il.Emit(OpCodes.Br, start);
        _il.MarkLabel(bail);
        if (_generator)
        {
            _il.Emit(OpCodes.Ldarg, ArgFrame);
            _il.Emit(OpCodes.Ldfld, JitMembers.FrameIp);
            _il.Emit(OpCodes.Not);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I4, ~_header);
        }

        _il.Emit(OpCodes.Stloc, _resume);
        _il.Emit(OpCodes.Br, _return);
        _il.MarkLabel(start);
    }

    private static Type ClrType(LocalKind kind) => kind switch
    {
        LocalKind.Number => typeof(double),
        LocalKind.Int32 => typeof(int),
        LocalKind.Bool => typeof(bool),
        _ => typeof(JsValue),
    };

    private LocalBuilder ValueTemp() => _valueTemp ??= _il.DeclareLocal(typeof(JsValue));

    /// <summary>Stores the value in <see cref="ValueTemp"/> into
    /// <paramref name="target"/>, a local of <paramref name="kind"/>, or
    /// branches to <paramref name="fail"/> when the kind cannot hold it.</summary>
    private void EmitUnpack(LocalKind kind, LocalBuilder target, Label fail)
    {
        var value = ValueTemp();
        if (kind == LocalKind.Value)
        {
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stloc, target);
            return;
        }

        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueKind);
        _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Number);
        _il.Emit(OpCodes.Bne_Un, fail);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueNumber);
        if (kind == LocalKind.Number)
        {
            _il.Emit(OpCodes.Stloc, target);
            return;
        }

        EmitExactInt32(target, fail);
    }

    /// <summary>Pops a double into <paramref name="target"/>, an int local, or
    /// branches to <paramref name="fail"/> when the double is not an int32 or is -0.</summary>
    private void EmitExactInt32(LocalBuilder target, Label fail)
    {
        var d = _doubleTemp ??= _il.DeclareLocal(typeof(double));
        _il.Emit(OpCodes.Stloc, d);
        _il.Emit(OpCodes.Ldloc, d);
        _il.Emit(OpCodes.Call, JitMembers.Truncate);
        _il.Emit(OpCodes.Stloc, target);
        _il.Emit(OpCodes.Ldloc, d);
        _il.Emit(OpCodes.Ldloc, target);
        _il.Emit(OpCodes.Call, JitMembers.IsExactInt32);
        _il.Emit(OpCodes.Brfalse, fail);
    }

    /// <summary>Pushes the local, of <paramref name="kind"/>, as a <see cref="JsValue"/>.</summary>
    private void EmitLoadAsValue(LocalBuilder local, LocalKind kind)
    {
        _il.Emit(OpCodes.Ldloc, local);
        if (kind == LocalKind.Int32)
        {
            _il.Emit(OpCodes.Conv_R8);
        }

        if (kind is LocalKind.Int32 or LocalKind.Number)
        {
            _il.Emit(OpCodes.Call, JitMembers.NumberValue);
        }
    }

    /// <summary>Stores the promoted locals the region assigns back into the
    /// frame's slots. The others still hold the values loaded at entry.</summary>
    private void EmitWriteBackPromotedLocals()
    {
        if (_carried is not null)
        {
            EmitCarriedResult(_carried);
        }

        foreach (var (slot, kind) in _promoted)
        {
            if (!_storedPromotedSlots.Contains(slot))
            {
                continue;
            }

            _il.Emit(OpCodes.Ldloc, _locals);
            _il.Emit(OpCodes.Ldc_I4, slot);
            EmitLoadAsValue(_slotLocals[slot], kind);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }
    }

    /// <summary>Pops the top slot into <paramref name="target"/>, a local of
    /// <paramref name="kind"/>. A value the local cannot hold leaves to the
    /// interpreter at the store. Returns false when the store always leaves.</summary>
    private bool EmitStoreTyped(LocalBuilder target, LocalKind kind, Insn insn)
    {
        var top = _stack.Count - 1;
        if (kind == LocalKind.Value)
        {
            EmitLoadValue(top);
            _il.Emit(OpCodes.Stloc, target);
            _stack.RemoveAt(top);
            return true;
        }

        if (!CanBeNumber(_stack[top]))
        {
            EmitExit(_stack, insn.Ip);
            return false;
        }

        EmitNumberCheck(_stack[top], top, ColdExit([.. _stack], insn.Ip));
        if (kind == LocalKind.Number)
        {
            EmitLoadDouble(_stack[top], top);
        }
        else if (IsInt32(_stack[top]))
        {
            EmitLoadInt32(_stack[top], top);
        }
        else
        {
            EmitLoadDouble(_stack[top], top);
            EmitExactInt32(Local(LocalKind.Int32, top), ColdExit([.. _stack], ~insn.Ip));
            _il.Emit(OpCodes.Ldloc, Local(LocalKind.Int32, top));
        }

        _il.Emit(OpCodes.Stloc, target);
        _stack.RemoveAt(top);
        return true;
    }

    // ----- Cached globals -----

    /// <summary>Pushes what <see cref="JsVm.JitReadGlobalBinding"/> returns for
    /// the name at <paramref name="index"/>, with the value in <see cref="ValueTemp"/>.</summary>
    private void EmitReadGlobalBinding(int index)
    {
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldc_I4, index);
        _il.Emit(OpCodes.Ldloca, ValueTemp());
        _il.Emit(OpCodes.Call, JitMembers.ReadGlobalBinding);
    }

    /// <summary>Reads the writable or held-accessor cached global at
    /// <paramref name="index"/> again, or with <paramref name="readValue"/> false
    /// only checks its binding. A binding of another kind than at entry, or a
    /// value its local cannot hold, branches to <paramref name="changed"/>.</summary>
    private void EmitRefreshGlobal(int index, bool readValue, Label changed)
    {
        EmitReadGlobalBinding(index);
        _il.Emit(OpCodes.Ldc_I4, (int)_globalBindings[index]);
        _il.Emit(OpCodes.Bne_Un, changed);
        if (readValue)
        {
            EmitUnpack(_cachedGlobals[index], _globalLocals[index], changed);
            EmitInlineGuards(index, changed);
        }
    }

    /// <summary>Before an access to the cached global named by
    /// <paramref name="insn"/>, reads it again when it is stale. A change the
    /// local cannot follow leaves to the interpreter, which runs the access
    /// and recompiles the loop.</summary>
    private void EmitEnsureGlobalValid(Insn insn, bool readValue)
    {
        if (_stale.Remove(insn.A))
        {
            EmitRefreshGlobal(insn.A, readValue, ColdExit([.. _stack], ~insn.Ip));
        }
    }

    /// <summary>Reads every stale cached global again, so that they are all up
    /// to date where control reaches a label. <paramref name="stack"/> and
    /// <paramref name="resumeIp"/> describe the interpreter state there.</summary>
    private void EmitRefreshStaleGlobals(IReadOnlyList<Entry> stack, int resumeIp)
    {
        if (_stale.Count == 0)
        {
            return;
        }

        var changed = ColdExit([.. stack], ~resumeIp);
        foreach (var index in _writableGlobals)
        {
            if (_stale.Contains(index))
            {
                EmitRefreshGlobal(index, readValue: true, changed);
            }
        }

        _stale.Clear();
    }

    /// <summary>Follows a helper call, which can run script that changes any
    /// global. The writable cached globals become stale; in a cold slow path
    /// they are read again at once, because the main code it rejoins holds
    /// them up to date. <paramref name="stackAfter"/> and
    /// <paramref name="resumeIp"/> describe the state after the instruction.</summary>
    private void EmitInvalidateGlobals(IReadOnlyList<Entry> stackAfter, int resumeIp)
    {
        if (_rejoinFresh is null)
        {
            _stale.UnionWith(_writableGlobals);
            return;
        }

        if (_rejoinFresh.Count == 0)
        {
            return;
        }

        var changed = ColdExit([.. stackAfter], ~resumeIp);
        foreach (var index in _rejoinFresh)
        {
            EmitRefreshGlobal(index, readValue: true, changed);
        }
    }

    /// <summary>Writes the cached globals assigned since the last sync back
    /// to the global object and reports the last cached global read to the
    /// VM, so code outside the compiled loop sees what the interpreter would
    /// have left. An assigned global is a writable data property until the
    /// next helper call, so the write cannot run script or throw.</summary>
    private void EmitSyncGlobals()
    {
        if (_lastGlobalLoad is null)
        {
            return;
        }

        foreach (var (index, dirty) in _globalDirty)
        {
            var clean = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, dirty);
            _il.Emit(OpCodes.Brfalse, clean);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            EmitHelperFrame();
            _il.Emit(OpCodes.Ldc_I4, index);
            EmitLoadAsValue(_globalLocals[index], _cachedGlobals[index]);
            _il.Emit(OpCodes.Call, JitMembers.StoreGlobal);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, dirty);
            _il.MarkLabel(clean);
        }

        var noted = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _lastGlobalLoad);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, noted);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldloc, _lastGlobalLoad);
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Call, JitMembers.NoteGlobalLoad);
        _il.Emit(OpCodes.Ldc_I4_M1);
        _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
        _il.MarkLabel(noted);
    }

    /// <summary>A label, placed after the main code, that exits with the given slots.</summary>
    private Label ColdExit(Entry[] entries, int resumeIp)
    {
        var label = _il.DefineLabel();
        _cold.Add(() =>
        {
            _il.MarkLabel(label);
            EmitExit(entries, resumeIp);
        });
        return label;
    }

    /// <summary>Counts a back-edge and polls the abort token every
    /// <c>AbortCheckMask + 1</c> of them. Before it throws, the frame and the
    /// global object receive the values the loop holds in locals.</summary>
    private void EmitBackEdge()
    {
        var skip = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _backEdgeCount);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _backEdgeCount);
        _il.Emit(OpCodes.Ldc_I4, AbortCheckMask);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Brtrue, skip);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Call, JitMembers.AbortRequested);
        _il.Emit(OpCodes.Brfalse, skip);
        if (!_function)
        {
            EmitWriteBackPromotedLocals();
            EmitSyncGlobals();
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Call, JitMembers.CheckAbort);
        _il.MarkLabel(skip);
    }

    private void EmitGoto(Insn insn, int target)
    {
        if (!_insns.TryGetValue(target, out var to))
        {
            EmitExit(_stack, target);
            return;
        }

        EmitRefreshStaleGlobals(_stack, target);
        Canonicalize();
        if (target <= insn.Ip)
        {
            EmitBackEdge();
        }

        _il.Emit(OpCodes.Br, to.Label);
    }

    private bool EmitConditionalJump(Insn insn)
    {
        var depth = _stack.Count - 1;
        var condition = _stack[depth];
        _stack.RemoveAt(depth);
        var nullishTest = insn.Op == Opcode.JumpIfNotNullish;
        var jumpWhenTrue = insn.Op != Opcode.JumpIfFalse;

        bool? known = condition switch
        {
            Known k => nullishTest ? !k.Value.IsNullish : JsValue.ToBoolean(k.Value),
            InLocal { Kind: not LocalKind.Value } when nullishTest => true,
            _ => null,
        };
        if (known is { } value)
        {
            if (value == jumpWhenTrue)
            {
                EmitGoto(insn, insn.Target);
                return false;
            }

            return FallThrough(insn);
        }

        if (_insns.TryGetValue(insn.Target, out var target))
        {
            // Both successors may be labels; the condition is still on the
            // interpreter's stack if a refresh leaves here.
            EmitRefreshStaleGlobals([.. _stack, condition], insn.Ip);
            Canonicalize();
            EmitTruth(condition, depth, nullishTest);
            if (insn.Target <= insn.Ip)
            {
                var stay = _il.DefineLabel();
                _il.Emit(jumpWhenTrue ? OpCodes.Brfalse : OpCodes.Brtrue, stay);
                EmitBackEdge();
                _il.Emit(OpCodes.Br, target.Label);
                _il.MarkLabel(stay);
            }
            else
            {
                _il.Emit(jumpWhenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, target.Label);
            }
        }
        else
        {
            var exit = ColdExit([.. _stack], insn.Target);
            EmitTruth(condition, depth, nullishTest);
            _il.Emit(jumpWhenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, exit);
        }

        return FallThrough(insn);
    }

    /// <summary>Pushes the condition: ToBoolean of the slot, or whether it is
    /// neither undefined nor null.</summary>
    private void EmitTruth(Entry condition, int depth, bool nullishTest)
    {
        switch (condition)
        {
            case InLocal { Kind: LocalKind.Value } when nullishTest:
                EmitKind(depth);
                _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Null);
                _il.Emit(OpCodes.Cgt_Un);
                break;
            case InLocal { Kind: LocalKind.Value }:
                _il.Emit(OpCodes.Ldloc, ValueLocal(depth));
                _il.Emit(OpCodes.Call, JitMembers.ToBoolean);
                break;
            case InLocal { Kind: LocalKind.Number }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Number, depth));
                _il.Emit(OpCodes.Call, JitMembers.Truthy);
                break;
            case InLocal { Kind: LocalKind.Int32 }:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Int32, depth));
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Cgt_Un);
                break;
            default:
                _il.Emit(OpCodes.Ldloc, Local(LocalKind.Bool, depth));
                break;
        }
    }

    // ----- Operators -----

    private void EmitAdd(Insn insn)
    {
        var d = _stack.Count - 2;
        var a = _stack[d];
        var b = _stack[d + 1];
        if (ResultKind(Opcode.Add, KindOf(a), KindOf(b)) == LocalKind.Int32)
        {
            EmitInt32Arithmetic(insn, d);
            ReplaceTop(2, LocalKind.Int32);
            return;
        }

        if (IsNumber(a) && IsNumber(b))
        {
            EmitNumberBinary(Opcode.Add, a, b, d);
            ReplaceTop(2, LocalKind.Number);
            return;
        }

        var entries = _stack.ToArray();
        if (CanBeNumber(a) && CanBeNumber(b))
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitNumberCheck(a, d, slow);
            EmitNumberCheck(b, d + 1, slow);
            EmitLoadDouble(a, d);
            EmitLoadDouble(b, d + 1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Call, JitMembers.NumberValue);
            _il.Emit(OpCodes.Stloc, ValueLocal(d));
            _il.MarkLabel(done);
            AddSlowPath(slow, done, anyChecked: true, () => EmitAddSlow(insn, entries, d));
        }
        else
        {
            EmitAddSlow(insn, entries, d);
        }

        _stack.RemoveRange(d, 2);
        _stack.Add(ValueEntry);
    }

    private void EmitAddSlow(Insn insn, Entry[] entries, int d)
    {
        StoreIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitLoadValue(entries[d], d);
        EmitLoadValue(entries[d + 1], d + 1);
        _il.Emit(OpCodes.Call, JitMembers.Add);
        _il.Emit(OpCodes.Stloc, ValueLocal(d));
        EmitInvalidateGlobals([.. entries[..d], ValueEntry], insn.Next);
    }

    private void EmitNumericBinary(Insn insn)
    {
        var d = _stack.Count - 2;
        var a = _stack[d];
        var b = _stack[d + 1];
        var kind = ResultKind(insn.Op, KindOf(a), KindOf(b));
        if (kind == LocalKind.Int32 && insn.Op is Opcode.Sub or Opcode.Mul or Opcode.Mod)
        {
            EmitInt32Arithmetic(insn, d);
            ReplaceTop(2, LocalKind.Int32);
            return;
        }

        var entries = _stack.ToArray();
        if (CanBeNumber(a) && CanBeNumber(b))
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitNumberCheck(a, d, slow);
            EmitNumberCheck(b, d + 1, slow);
            EmitNumberBinary(insn.Op, a, b, d);
            _il.Emit(OpCodes.Stloc, Local(kind, d));
            _il.MarkLabel(done);
            AddSlowPath(slow, done, NeedsCheck(a) || NeedsCheck(b), () => EmitArithmeticSlow(insn, entries, 2, kind));
        }
        else
        {
            EmitArithmeticSlow(insn, entries, 2, kind);
        }

        _stack.RemoveRange(d, 2);
        _stack.Add(EntryOf(kind));
    }

    /// <summary>Pushes the int32 result of Add, Sub, Mul, Mod, Inc or Dec on
    /// the int32 slots from depth <paramref name="d"/>. A result that is not
    /// an int32, or is -0, leaves through a cold exit that runs the
    /// instruction in the interpreter and recompiles the loop with doubles.</summary>
    private void EmitInt32Arithmetic(Insn insn, int d)
    {
        var deopt = _il.DefineLabel();
        Entry[] entries = [.. _stack];
        _cold.Add(() =>
        {
            _il.MarkLabel(deopt);
            EmitExit(entries, ~insn.Ip);
        });

        var a = _stack[d];
        switch (insn.Op)
        {
            case Opcode.Inc:
            case Opcode.Dec:
                EmitLoadInt32(a, d);
                _il.Emit(OpCodes.Ldc_I4, insn.Op == Opcode.Inc ? int.MaxValue : int.MinValue);
                _il.Emit(OpCodes.Beq, deopt);
                EmitLoadInt32(a, d);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(insn.Op == Opcode.Inc ? OpCodes.Add : OpCodes.Sub);
                return;
            case Opcode.Mod:
                EmitInt32Remainder(_stack[d + 1], d, deopt);
                return;
        }

        var b = _stack[d + 1];
        var wide = WideTemp();
        EmitLoadInt32(a, d);
        _il.Emit(OpCodes.Conv_I8);
        EmitLoadInt32(b, d + 1);
        _il.Emit(OpCodes.Conv_I8);
        _il.Emit(insn.Op switch { Opcode.Add => OpCodes.Add, Opcode.Sub => OpCodes.Sub, _ => OpCodes.Mul });
        _il.Emit(OpCodes.Stloc, wide);
        _il.Emit(OpCodes.Ldloc, wide);
        _il.Emit(OpCodes.Ldloc, wide);
        _il.Emit(OpCodes.Conv_I4);
        _il.Emit(OpCodes.Conv_I8);
        _il.Emit(OpCodes.Bne_Un, deopt);
        if (insn.Op == Opcode.Mul)
        {
            // A zero product of a negative operand is -0.
            var nonZero = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, wide);
            _il.Emit(OpCodes.Brtrue, nonZero);
            EmitLoadInt32(a, d);
            EmitLoadInt32(b, d + 1);
            _il.Emit(OpCodes.Or);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, deopt);
            _il.MarkLabel(nonZero);
        }

        _il.Emit(OpCodes.Ldloc, wide);
        _il.Emit(OpCodes.Conv_I4);
    }

    /// <summary>Pushes the int32 slot at <paramref name="d"/> modulo
    /// <paramref name="divisor"/>. A divisor that is not positive, and a
    /// remainder of zero from a negative dividend (-0), deoptimize.</summary>
    private void EmitInt32Remainder(Entry divisor, int d, Label deopt)
    {
        var dividend = _stack[d];
        var negative = _il.DefineLabel();
        var done = _il.DefineLabel();
        if (divisor is not Known known || known.Value.AsNumber <= 0)
        {
            EmitLoadInt32(divisor, d + 1);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ble, deopt);
        }

        EmitLoadInt32(dividend, d);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, negative);
        EmitLoadInt32(dividend, d);
        EmitLoadInt32(divisor, d + 1);
        _il.Emit(OpCodes.Rem_Un);
        _il.Emit(OpCodes.Br, done);
        _il.MarkLabel(negative);
        EmitLoadInt32(dividend, d);
        EmitLoadInt32(divisor, d + 1);
        _il.Emit(OpCodes.Rem);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Brtrue, done);
        _il.Emit(OpCodes.Pop);
        _il.Emit(OpCodes.Br, deopt);
        _il.MarkLabel(done);
    }

    private LocalBuilder WideTemp() => _wideTemp ??= _il.DeclareLocal(typeof(long));

    /// <summary>Pushes the double result of a binary operator on two Numbers
    /// at depths <paramref name="d"/> and <paramref name="d"/> + 1.</summary>
    private void EmitNumberBinary(Opcode op, Entry a, Entry b, int d)
    {
        switch (op)
        {
            case Opcode.Add:
            case Opcode.Sub:
            case Opcode.Mul:
            case Opcode.Div:
                EmitLoadDouble(a, d);
                EmitLoadDouble(b, d + 1);
                _il.Emit(op switch { Opcode.Add => OpCodes.Add, Opcode.Sub => OpCodes.Sub, Opcode.Mul => OpCodes.Mul, _ => OpCodes.Div });
                break;
            case Opcode.Mod:
                EmitLoadDouble(a, d);
                if (b is Known known && known.Value.AsNumber is var divisor
                    && divisor > 0 && divisor <= int.MaxValue && divisor == Math.Floor(divisor))
                {
                    _il.Emit(OpCodes.Ldc_I4, (int)divisor);
                    _il.Emit(OpCodes.Call, JitMembers.ModByPositiveInt);
                }
                else
                {
                    EmitLoadDouble(b, d + 1);
                    _il.Emit(OpCodes.Call, JitMembers.Mod);
                }

                break;
            case Opcode.Pow:
                EmitLoadDouble(a, d);
                EmitLoadDouble(b, d + 1);
                _il.Emit(OpCodes.Call, JitMembers.Pow);
                break;
            case Opcode.BitOr:
            case Opcode.BitAnd:
            case Opcode.BitXor:
                EmitLoadInt32(a, d);
                EmitLoadInt32(b, d + 1);
                _il.Emit(op switch { Opcode.BitOr => OpCodes.Or, Opcode.BitAnd => OpCodes.And, _ => OpCodes.Xor });
                break;
            case Opcode.Shl:
            case Opcode.Shr:
            case Opcode.Ushr:
                EmitLoadInt32(a, d);
                EmitLoadInt32(b, d + 1);
                _il.Emit(OpCodes.Ldc_I4, 31);
                _il.Emit(OpCodes.And);
                _il.Emit(op switch { Opcode.Shl => OpCodes.Shl, Opcode.Shr => OpCodes.Shr, _ => OpCodes.Shr_Un });
                if (op == Opcode.Ushr)
                {
                    _il.Emit(OpCodes.Conv_R_Un);
                    _il.Emit(OpCodes.Conv_R8);
                }

                break;
            default:
                throw new InvalidOperationException($"{op} is not a binary numeric operator");
        }
    }

    private void EmitNumericUnary(Insn insn)
    {
        var d = _stack.Count - 1;
        var v = _stack[d];
        if (IsNumber(v) && insn.Op is Opcode.UnaryPlus or Opcode.ToNumeric)
        {
            return;
        }

        var kind = ResultKind(insn.Op, KindOf(v), LocalKind.Value);
        if (kind == LocalKind.Int32 && insn.Op is Opcode.Inc or Opcode.Dec)
        {
            EmitInt32Arithmetic(insn, d);
            ReplaceTop(1, LocalKind.Int32);
            return;
        }

        var entries = _stack.ToArray();
        if (CanBeNumber(v))
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitNumberCheck(v, d, slow);
            switch (insn.Op)
            {
                case Opcode.BitNot:
                    EmitLoadInt32(v, d);
                    _il.Emit(OpCodes.Not);
                    break;
                default:
                    EmitLoadDouble(v, d);
                    if (insn.Op == Opcode.Neg)
                    {
                        _il.Emit(OpCodes.Neg);
                    }
                    else if (insn.Op is Opcode.Inc or Opcode.Dec)
                    {
                        _il.Emit(OpCodes.Ldc_R8, 1.0);
                        _il.Emit(insn.Op == Opcode.Inc ? OpCodes.Add : OpCodes.Sub);
                    }

                    break;
            }

            _il.Emit(OpCodes.Stloc, Local(kind, d));
            _il.MarkLabel(done);
            AddSlowPath(slow, done, NeedsCheck(v), () => EmitArithmeticSlow(insn, entries, 1, kind));
        }
        else
        {
            EmitArithmeticSlow(insn, entries, 1, kind);
        }

        _stack[d] = EntryOf(kind);
    }

    /// <summary>Runs a numeric operator through the interpreter and leaves its
    /// result in the result depth's local of <paramref name="kind"/>, Number
    /// or Int32 (for bitwise results). A BigInt result exits after the
    /// instruction.</summary>
    private void EmitArithmeticSlow(Insn insn, Entry[] entries, int arity, LocalKind kind)
    {
        var d = entries.Length - arity;
        StoreIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldc_I4, (int)insn.Op);
        for (var i = 0; i < arity; i++)
        {
            EmitLoadValue(entries[d + i], d + i);
        }

        _il.Emit(OpCodes.Call, arity == 2 ? JitMembers.ArithBinary : JitMembers.ArithUnary);
        _il.Emit(OpCodes.Stloc, ValueLocal(d));
        var exitEntries = new Entry[d + 1];
        Array.Copy(entries, exitEntries, d);
        exitEntries[d] = ValueEntry;
        EmitInvalidateGlobals(exitEntries, insn.Next);
        EmitKind(d);
        _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Number);
        _il.Emit(OpCodes.Bne_Un, ColdExit(exitEntries, insn.Next));
        _il.Emit(OpCodes.Ldloca, ValueLocal(d));
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueNumber);
        if (kind == LocalKind.Int32)
        {
            _il.Emit(OpCodes.Conv_I4);
        }

        _il.Emit(OpCodes.Stloc, Local(kind, d));
    }

    private void EmitToStringValue(Insn insn)
    {
        var d = _stack.Count - 1;
        var v = _stack[d];
        if (v is Known { Value.IsString: true })
        {
            return;
        }

        var done = _il.DefineLabel();
        if (v is InLocal { Kind: LocalKind.Value })
        {
            EmitKind(d);
            _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.String);
            _il.Emit(OpCodes.Beq, done);
        }

        StoreIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitLoadValue(v, d);
        _il.Emit(OpCodes.Call, JitMembers.ToStringValue);
        _il.Emit(OpCodes.Stloc, ValueLocal(d));
        _stack[d] = ValueEntry;
        EmitInvalidateGlobals(_stack, insn.Next);
        _il.MarkLabel(done);
    }

    private void EmitNot()
    {
        var d = _stack.Count - 1;
        var v = _stack[d];
        if (v is Known known)
        {
            _stack[d] = new Known(JsValue.Boolean(!JsValue.ToBoolean(known.Value)));
            return;
        }

        EmitTruth(v, d, nullishTest: false);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ceq);
        ReplaceTop(1, LocalKind.Bool);
    }

    private void EmitRelational(Insn insn)
    {
        var d = _stack.Count - 2;
        var a = _stack[d];
        var b = _stack[d + 1];
        if (IsInt32(a) && IsInt32(b))
        {
            EmitLoadInt32(a, d);
            EmitLoadInt32(b, d + 1);
            switch (insn.Op)
            {
                case Opcode.Lt:
                    _il.Emit(OpCodes.Clt);
                    break;
                case Opcode.Gt:
                    _il.Emit(OpCodes.Cgt);
                    break;
                case Opcode.LtEq:
                    _il.Emit(OpCodes.Cgt);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                    break;
                default:
                    _il.Emit(OpCodes.Clt);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                    break;
            }

            ReplaceTop(2, LocalKind.Bool);
            return;
        }

        var entries = _stack.ToArray();
        if (CanBeNumber(a) && CanBeNumber(b))
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitNumberCheck(a, d, slow);
            EmitNumberCheck(b, d + 1, slow);
            EmitLoadDouble(a, d);
            EmitLoadDouble(b, d + 1);

            // NaN compares false under clt and cgt, matching IsLessThan's
            // undefined result; <= and >= negate the unordered forms.
            switch (insn.Op)
            {
                case Opcode.Lt:
                    _il.Emit(OpCodes.Clt);
                    break;
                case Opcode.Gt:
                    _il.Emit(OpCodes.Cgt);
                    break;
                case Opcode.LtEq:
                    _il.Emit(OpCodes.Cgt_Un);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                    break;
                default:
                    _il.Emit(OpCodes.Clt_Un);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                    break;
            }

            _il.Emit(OpCodes.Stloc, Local(LocalKind.Bool, d));
            _il.MarkLabel(done);
            AddSlowPath(slow, done, NeedsCheck(a) || NeedsCheck(b), () => EmitCompareSlow(insn, entries, d));
        }
        else
        {
            EmitCompareSlow(insn, entries, d);
        }

        _stack.RemoveRange(d, 2);
        _stack.Add(BoolEntry);
    }

    private void EmitCompareSlow(Insn insn, Entry[] entries, int d)
    {
        StoreIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldc_I4, (int)insn.Op);
        EmitLoadValue(entries[d], d);
        EmitLoadValue(entries[d + 1], d + 1);
        _il.Emit(OpCodes.Call, JitMembers.CompareBool);
        _il.Emit(OpCodes.Stloc, Local(LocalKind.Bool, d));
        EmitInvalidateGlobals([.. entries[..d], BoolEntry], insn.Next);
    }

    private void EmitStrictEquality(bool negate)
    {
        var d = _stack.Count - 2;
        var a = _stack[d];
        var b = _stack[d + 1];
        if (IsInt32(a) && IsInt32(b))
        {
            EmitLoadInt32(a, d);
            EmitLoadInt32(b, d + 1);
            _il.Emit(OpCodes.Ceq);
        }
        else if (IsNumber(a) && IsNumber(b))
        {
            EmitLoadDouble(a, d);
            EmitLoadDouble(b, d + 1);
            _il.Emit(OpCodes.Ceq);
        }
        else if ((IsNumber(a) && b is InLocal { Kind: LocalKind.Value }) || (IsNumber(b) && a is InLocal { Kind: LocalKind.Value }))
        {
            var (number, numberDepth, valueDepth) = IsNumber(a) ? (a, d, d + 1) : (b, d + 1, d);
            var notNumber = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitKind(valueDepth);
            _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Number);
            _il.Emit(OpCodes.Bne_Un, notNumber);
            _il.Emit(OpCodes.Ldloca, ValueLocal(valueDepth));
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueNumber);
            EmitLoadDouble(number, numberDepth);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(notNumber);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.MarkLabel(done);
        }
        else if (a is InLocal { Kind: LocalKind.Bool } && b is InLocal { Kind: LocalKind.Bool })
        {
            _il.Emit(OpCodes.Ldloc, Local(LocalKind.Bool, d));
            _il.Emit(OpCodes.Ldloc, Local(LocalKind.Bool, d + 1));
            _il.Emit(OpCodes.Ceq);
        }
        else
        {
            EmitLoadValue(a, d);
            EmitLoadValue(b, d + 1);
            _il.Emit(OpCodes.Call, JitMembers.StrictEquals);
        }

        if (negate)
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ceq);
        }

        ReplaceTop(2, LocalKind.Bool);
    }

    private void EmitLooseEquality(Insn insn)
    {
        var d = _stack.Count - 2;
        var a = _stack[d];
        var b = _stack[d + 1];
        if (IsNumber(a) && IsNumber(b))
        {
            EmitLoadDouble(a, d);
            EmitLoadDouble(b, d + 1);
            _il.Emit(OpCodes.Ceq);
            if (insn.Op == Opcode.NEq)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }

            ReplaceTop(2, LocalKind.Bool);
            return;
        }

        EmitCompareSlow(insn, _stack.ToArray(), d);
        _stack.RemoveRange(d, 2);
        _stack.Add(BoolEntry);
    }

    /// <summary>Runs the instruction through the interpreter's cold arm,
    /// popping <paramref name="pops"/> slots and pushing its result on the IL stack.</summary>
    private void EmitCold(Insn insn, int pops)
    {
        var first = _stack.Count - pops;
        StoreIp(insn.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldc_I4, (int)insn.Op);
        _il.Emit(OpCodes.Ldc_I4, insn.Ip + 1);
        _il.Emit(OpCodes.Ldc_I4, pops);
        for (var i = 0; i < 2; i++)
        {
            if (i < pops)
            {
                EmitLoadValue(first + i);
            }
            else
            {
                EmitConstant(JsValue.Undefined);
            }
        }

        _il.Emit(OpCodes.Call, JitMembers.Cold);
        _stack.RemoveRange(first, pops);
    }

    // ----- Globals, literals and iteration -----

    /// <summary>Reads a global that the code does not keep in a local. A data
    /// property of the global object or an initialized global lexical binding
    /// is read through the chunk's cache entry for the name, which runs no
    /// script; anything else takes the interpreter's read as a cold path.</summary>
    private void EmitLoadGlobal(Insn insn)
    {
        var d = _stack.Count;
        Entry[] entries = [.. _stack];
        var slow = _il.DefineLabel();
        var done = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldc_I4, insn.A);
        _il.Emit(OpCodes.Ldloca, ValueLocal(d));
        _il.Emit(OpCodes.Call, JitMembers.TryReadGlobalData);
        _il.Emit(OpCodes.Brfalse, slow);
        if (_lastGlobalLoad is not null)
        {
            // The read noted its own name, which a cached read before it
            // must not overwrite at the next sync.
            _il.Emit(OpCodes.Ldc_I4_M1);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
        }

        _il.MarkLabel(done);
        AddSlowPath(slow, done, anyChecked: true, () =>
        {
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            EmitHelperFrame();
            _il.Emit(OpCodes.Ldc_I4, insn.A);
            _il.Emit(OpCodes.Call, insn.Op == Opcode.LoadGlobal ? JitMembers.LoadGlobal : JitMembers.LoadGlobalChecked);
            _il.Emit(OpCodes.Stloc, ValueLocal(d));
            EmitInvalidateGlobals([.. entries, ValueEntry], insn.Next);
        });
        _stack.Add(ValueEntry);
    }

    /// <summary>§7.3.6 CreateDataPropertyOrThrow for a property of an object
    /// literal or a class: the interpreter's DefineAdd hit inline, and its
    /// out-of-line define, which also fills the cache, as a cold path.</summary>
    private void EmitDefineDataProperty(Insn insn)
    {
        var top = _stack.Count - 1;
        Entry[] entries = [.. _stack];
        var define = () =>
        {
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            EmitHelperFrame();
            EmitLoadValue(entries[top - 1], top - 1);
            EmitLoadValue(entries[top], top);
            _il.Emit(OpCodes.Ldc_I4, insn.A);
            _il.Emit(OpCodes.Ldc_I4, insn.B);
            _il.Emit(OpCodes.Call, JitMembers.DefineDataProperty);
            EmitInvalidateGlobals(entries[..top], insn.Next);
        };
        if (insn.B == 0xFFFF)
        {
            define();
        }
        else
        {
            var miss = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitHelperFrame();
            EmitLoadValue(top - 1);
            EmitLoadValue(top);
            _il.Emit(OpCodes.Ldc_I4, insn.B);
            _il.Emit(OpCodes.Call, JitMembers.DefineAdd);
            _il.Emit(OpCodes.Brfalse, miss);
            _il.MarkLabel(done);
            AddSlowPath(miss, done, anyChecked: true, define);
        }

        _stack.RemoveAt(top);
    }

    /// <summary>§7.4.8 IteratorStepValue on the record in the instruction's
    /// local, for a built-in Array iterator with the realm's original
    /// <c>next</c>. A plain element or the end steps inline; any other step
    /// of such an iterator takes a cold path; any other iterator leaves to the
    /// interpreter before the instruction. Returns true when control falls
    /// through to the next instruction.</summary>
    private bool EmitForOfStep(Insn insn)
    {
        if (_generatorSteps.Contains(insn.A))
        {
            return EmitForOfGeneratorStep(insn);
        }

        var d = _stack.Count;
        Entry[] before = [.. _stack];
        var state = _stepState ??= _il.DeclareLocal(typeof(int));
        var slow = _il.DefineLabel();
        var stepped = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitLoadSlotValue(insn.A);
        _il.Emit(OpCodes.Ldloca, ValueLocal(d));
        _il.Emit(OpCodes.Call, JitMembers.ForOfStepPlain);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, state);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, slow);
        _il.MarkLabel(stepped);
        AddSlowPath(slow, stepped, anyChecked: true, () =>
        {
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            EmitLoadSlotValue(insn.A);
            _il.Emit(OpCodes.Ldloca, ValueLocal(d));
            _il.Emit(OpCodes.Call, JitMembers.ForOfStep);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, state);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, ColdExit(before, insn.Ip));

            // The step may have run script: the state after it depends on
            // whether it found a value.
            var ended = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, state);
            _il.Emit(OpCodes.Brfalse, ended);
            EmitInvalidateGlobals([.. before, ValueEntry], insn.Next);
            _il.Emit(OpCodes.Br, stepped);
            _il.MarkLabel(ended);
            EmitInvalidateGlobals(before, insn.Target);
        });

        if (!_insns.ContainsKey(insn.Target))
        {
            _il.Emit(OpCodes.Ldloc, state);
            _il.Emit(OpCodes.Brfalse, ColdExit(before, insn.Target));
        }
        else
        {
            // The jump to the end leaves this block's state as it found it
            // for the path that continues with the value.
            var hasValue = _il.DefineLabel();
            var stale = new HashSet<int>(_stale);
            _il.Emit(OpCodes.Ldloc, state);
            _il.Emit(OpCodes.Brtrue, hasValue);
            EmitGoto(insn, insn.Target);
            _stale.UnionWith(stale);
            for (var i = 0; i < before.Length; i++)
            {
                _stack[i] = before[i];
            }

            _il.MarkLabel(hasValue);
        }

        _stack.Add(ValueEntry);
        return FallThrough(insn);
    }

    /// <summary>A ForOfStep whose loop stepped a generator when it compiled:
    /// one call that runs the generator's compiled body to its next yield.
    /// Any other step leaves to the interpreter before the instruction; the
    /// generator may then have run part of the step and finishes it there.
    /// A throw comes back as a result and is thrown here, after the
    /// promoted locals are written back.</summary>
    private bool EmitForOfGeneratorStep(Insn insn)
    {
        var d = _stack.Count;
        Entry[] before = [.. _stack];
        var state = _stepState ??= _il.DeclareLocal(typeof(int));
        var threw = _il.DefineLabel();
        var stepped = _il.DefineLabel();

        // The generator cannot read this frame's promoted locals, so only a
        // throw, which a handler in this frame may catch, writes them back.
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldc_I4, insn.Next);
        _il.Emit(OpCodes.Stfld, JitMembers.FrameIp);
        EmitSyncGlobals();
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        EmitLoadSlotValue(insn.A);
        _il.Emit(OpCodes.Ldloca, ValueLocal(d));
        _il.Emit(OpCodes.Call, JitMembers.ForOfStepGenerator);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, state);
        _il.Emit(OpCodes.Brfalse, ColdExit(before, insn.Ip));
        _il.Emit(OpCodes.Ldloc, state);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Bne_Un, threw);
        _il.MarkLabel(stepped);
        _cold.Add(() =>
        {
            _il.MarkLabel(threw);
            if (_frameMayCatch)
            {
                EmitWriteBackPromotedLocals();
            }

            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.TakeGeneratorThrow);
            _il.Emit(OpCodes.Throw);
        });
        _stack.Add(ValueEntry);
        EmitInvalidateGlobals(_stack, insn.Next);
        return FallThrough(insn);
    }

    /// <summary>Pushes a plain local slot as a <see cref="JsValue"/>.</summary>
    private void EmitLoadSlotValue(int slot)
    {
        if (_promoted.TryGetValue(slot, out var kind))
        {
            EmitLoadAsValue(_slotLocals[slot], kind);
            return;
        }

        _il.Emit(OpCodes.Ldloc, _locals);
        _il.Emit(OpCodes.Ldc_I4, slot);
        _il.Emit(OpCodes.Ldelem, typeof(JsValue));
    }

    private LocalBuilder? _stepState;

    /// <summary>obj[key]. An int32 key of a dense array element reads it
    /// inline; anything else calls the interpreter's implementation.</summary>
    private void EmitLoadComputed(Insn insn)
    {
        var top = _stack.Count - 1;
        var result = ValueLocal(top - 1);
        var done = _il.DefineLabel();
        var inline = _stack[top - 1] is InLocal { Kind: LocalKind.Value } && IsInt32(_stack[top]);

        // Both paths: the globals invalidated below must be written back first.
        StoreIp(insn.Next);
        if (inline)
        {
            var slow = _il.DefineLabel();
            var array = _arrayObjectTemp ??= _il.DeclareLocal(typeof(JsArray));
            _il.Emit(OpCodes.Ldloca, result);
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
            _il.Emit(OpCodes.Isinst, typeof(JsArray));
            _il.Emit(OpCodes.Stloc, array);
            _il.Emit(OpCodes.Ldloc, array);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, array);
            EmitLoadInt32(_stack[top], top);
            _il.Emit(OpCodes.Conv_I8);
            _il.Emit(OpCodes.Ldloca, ValueTemp());
            _il.Emit(OpCodes.Call, JitMembers.ArrayTryGetDense);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, ValueTemp());
            _il.Emit(OpCodes.Stloc, result);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(slow);
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitLoadValue(top - 1);
        EmitLoadValue(top);
        _il.Emit(OpCodes.Call, JitMembers.LoadComputed);
        _il.Emit(OpCodes.Stloc, result);
        _il.MarkLabel(done);
        _stack.RemoveRange(top - 1, 2);
        _stack.Add(ValueEntry);
        EmitInvalidateGlobals(_stack, insn.Next);
    }

    private LocalBuilder? _arrayObjectTemp;

    // ----- Locals, cells and upvalues -----

    /// <summary>Pops the top slot into a location: <paramref name="emitTarget"/>
    /// pushes the location's address or owner and <paramref name="emitStore"/>
    /// stores into it. A Number is rebuilt with a constant null reference,
    /// which the JIT stores without a GC write barrier.</summary>
    private void EmitStoreTop(Action emitTarget, Action emitStore)
    {
        var top = _stack.Count - 1;
        if (_stack[top] is InLocal { Kind: LocalKind.Value })
        {
            var notNumber = _il.DefineLabel();
            var done = _il.DefineLabel();
            EmitKind(top);
            _il.Emit(OpCodes.Ldc_I4, (int)JsValueKind.Number);
            _il.Emit(OpCodes.Bne_Un, notNumber);
            emitTarget();
            _il.Emit(OpCodes.Ldloca, ValueLocal(top));
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueNumber);
            _il.Emit(OpCodes.Call, JitMembers.NumberValue);
            emitStore();
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(notNumber);
            emitTarget();
            _il.Emit(OpCodes.Ldloc, ValueLocal(top));
            emitStore();
            _il.MarkLabel(done);
        }
        else
        {
            emitTarget();
            EmitLoadValue(top);
            emitStore();
        }

        _stack.RemoveAt(top);
    }

    /// <summary>Pushes the <see cref="Cell"/> stored in a captured local's slot.</summary>
    private void EmitLocalCell(int slot)
    {
        _il.Emit(OpCodes.Ldloc, _locals);
        _il.Emit(OpCodes.Ldc_I4, slot);
        _il.Emit(OpCodes.Ldelema, typeof(JsValue));
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
        _il.Emit(OpCodes.Castclass, typeof(Cell));
    }

    /// <summary>Throws the TDZ ReferenceError when <paramref name="value"/>
    /// holds the realm's uninitialized-binding sentinel.</summary>
    private void EmitTdzCheck(LocalBuilder value, Insn insn)
    {
        var uninitialized = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
        _il.Emit(OpCodes.Ldloc, _tdz);
        _il.Emit(OpCodes.Beq, uninitialized);
        _cold.Add(() =>
        {
            _il.MarkLabel(uninitialized);
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.TdzError);
            _il.Emit(OpCodes.Throw);
        });
    }

    /// <summary>With a cell on the IL stack, stores the top slot into it
    /// unless the cell is still in its TDZ.</summary>
    private void EmitCheckedCellStore(Insn insn)
    {
        var uninitialized = _il.DefineLabel();
        _il.Emit(OpCodes.Stloc, _cellTemp);
        _il.Emit(OpCodes.Ldloc, _cellTemp);
        _il.Emit(OpCodes.Ldflda, JitMembers.CellValue);
        _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
        _il.Emit(OpCodes.Ldloc, _tdz);
        _il.Emit(OpCodes.Beq, uninitialized);
        _cold.Add(() =>
        {
            _il.MarkLabel(uninitialized);
            StoreIp(insn.Next);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Call, JitMembers.TdzError);
            _il.Emit(OpCodes.Throw);
        });
        var top = _stack.Count - 1;
        _il.Emit(OpCodes.Ldloc, _cellTemp);
        EmitLoadValue(top);
        _il.Emit(OpCodes.Stfld, JitMembers.CellValue);
        _stack.RemoveAt(top);
    }

    /// <summary>§14.7.4.4 CreatePerIterationEnvironment: a fresh cell with the
    /// binding's value. When nothing in the region can capture the slot's
    /// cell, a cell this run created has not escaped, so it is reused.</summary>
    private void EmitRefreshLetBinding(int slot)
    {
        if (_rawLoadedSlots.Contains(slot))
        {
            _il.Emit(OpCodes.Ldloc, _locals);
            _il.Emit(OpCodes.Ldc_I4, slot);
            EmitLocalCell(slot);
            _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
            _il.Emit(OpCodes.Newobj, JitMembers.NewCell);
            _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
            return;
        }

        if (!_freshCells.TryGetValue(slot, out var fresh))
        {
            fresh = _il.DeclareLocal(typeof(Cell));
            _freshCells.Add(slot, fresh);
        }

        var reuse = _il.DefineLabel();
        EmitLocalCell(slot);
        _il.Emit(OpCodes.Stloc, _cellTemp);
        _il.Emit(OpCodes.Ldloc, _cellTemp);
        _il.Emit(OpCodes.Ldloc, fresh);
        _il.Emit(OpCodes.Beq, reuse);
        _il.Emit(OpCodes.Ldloc, _cellTemp);
        _il.Emit(OpCodes.Ldfld, JitMembers.CellValue);
        _il.Emit(OpCodes.Newobj, JitMembers.NewCell);
        _il.Emit(OpCodes.Stloc, fresh);
        _il.Emit(OpCodes.Ldloc, _locals);
        _il.Emit(OpCodes.Ldc_I4, slot);
        _il.Emit(OpCodes.Ldloc, fresh);
        _il.Emit(OpCodes.Call, JitMembers.ObjectValue);
        _il.Emit(OpCodes.Stelem, typeof(JsValue));
        _il.MarkLabel(reuse);
    }

    // ----- Calls -----

    /// <summary>Emits a call. A callee that is a same-realm function with a
    /// compiled body for this argument count runs through its delegate;
    /// anything else goes through one slow helper. In a loop region the
    /// helper may decline a call, which then exits to the interpreter before
    /// the instruction.</summary>
    private bool EmitCall(Insn insn)
    {
        var argc = insn.A;
        var isMethod = insn.Op == Opcode.CallMethod;
        var first = _stack.Count - argc - (isMethod ? 2 : 1);
        var calleeDepth = isMethod ? first + 1 : first;
        var result = ValueLocal(first);
        var slow = _il.DefineLabel();
        var done = _il.DefineLabel();
        StoreIp(insn.Next);
        EmitVirtualCall(insn, first, calleeDepth, result, done);

        if (argc <= JitFunctionEntry.MaxFixedArity && _stack[calleeDepth] is InLocal { Kind: LocalKind.Value })
        {
            var callee = _calleeTemp ??= _il.DeclareLocal(typeof(JsFunction));
            var entry = _entryTemp ??= _il.DeclareLocal(typeof(JitFunctionEntry));
            var body = _bodyTemps[argc] ??= _il.DeclareLocal(JitMembers.FunctionDelegates[argc]);
            _il.Emit(OpCodes.Ldloca, ValueLocal(calleeDepth));
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
            _il.Emit(OpCodes.Isinst, typeof(JsFunction));
            _il.Emit(OpCodes.Stloc, callee);
            _il.Emit(OpCodes.Ldloc, callee);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, callee);
            _il.Emit(OpCodes.Ldfld, JitMembers.FunctionJitEntry);
            _il.Emit(OpCodes.Stloc, entry);
            _il.Emit(OpCodes.Ldloc, entry);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, entry);
            _il.Emit(OpCodes.Ldfld, JitMembers.EntryBodies[argc]);
            _il.Emit(OpCodes.Stloc, body);
            _il.Emit(OpCodes.Ldloc, body);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, callee);
            _il.Emit(OpCodes.Call, JitMembers.FunctionRealm);
            _il.Emit(OpCodes.Ldloc, _realm!);
            _il.Emit(OpCodes.Bne_Un, slow);
            if (!_function)
            {
                // Past a limit the helper decides between the interpreter
                // and an exit; a compiled callee's prologue would only
                // take the interpreter.
                _il.Emit(OpCodes.Ldarg, ArgFrames);
                _il.Emit(OpCodes.Ldfld, JitMembers.FramesDepth);
                _il.Emit(OpCodes.Ldarg, ArgFrames);
                _il.Emit(OpCodes.Ldfld, JitMembers.FramesLimit);
                _il.Emit(OpCodes.Bge, slow);
            }

            if (_function)
            {
                EmitRecordAddress();
                _il.Emit(OpCodes.Ldc_I4, insn.Next);
                _il.Emit(OpCodes.Stfld, JitMembers.RecordCallIp);
            }
            else if (_generator)
            {
                EmitStoreCallIp(insn);
            }

            _il.Emit(OpCodes.Ldloc, body);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Ldarg, ArgFrames);
            _il.Emit(OpCodes.Ldloc, callee);
            EmitReceiver(isMethod, first);
            for (var i = 0; i < argc; i++)
            {
                EmitLoadValue(calleeDepth + 1 + i);
            }

            _il.Emit(OpCodes.Callvirt, JitMembers.FunctionInvokes[argc]);
            _il.Emit(OpCodes.Stloc, result);
            _il.Emit(OpCodes.Br, done);
        }

        _il.MarkLabel(slow);
        _il.Emit(OpCodes.Ldc_I4, argc);
        _il.Emit(OpCodes.Call, JitMembers.RentArgs);
        _il.Emit(OpCodes.Stloc, _arrayTemp);
        for (var i = 0; i < argc; i++)
        {
            _il.Emit(OpCodes.Ldloc, _arrayTemp);
            _il.Emit(OpCodes.Ldc_I4, i);
            EmitLoadValue(calleeDepth + 1 + i);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldarg, ArgFrames);
        if (_function)
        {
            _il.Emit(OpCodes.Ldloc, _context);
            _il.Emit(OpCodes.Ldc_I4, insn.Next);
            _il.Emit(isMethod ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            EmitLoadValue(calleeDepth);
            EmitReceiver(isMethod, first);
            _il.Emit(OpCodes.Ldloc, _arrayTemp);
            _il.Emit(OpCodes.Call, JitMembers.CallSlow);
            _il.Emit(OpCodes.Stloc, result);
        }
        else
        {
            if (_generator)
            {
                // The interpreter stores the position only for a call it
                // runs on a trampolined frame.
                var native = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg, ArgVm);
                EmitLoadValue(calleeDepth);
                _il.Emit(OpCodes.Call, JitMembers.IsScriptCallee);
                _il.Emit(OpCodes.Brfalse, native);
                EmitStoreCallIp(insn);
                _il.MarkLabel(native);
            }

            var declined = ColdExit([.. _stack], insn.Ip);
            EmitLoadValue(calleeDepth);
            EmitReceiver(isMethod, first);
            _il.Emit(OpCodes.Ldloc, _arrayTemp);
            _il.Emit(OpCodes.Ldloca, ValueTemp());
            _il.Emit(OpCodes.Call, JitMembers.LoopCall);
            _il.Emit(OpCodes.Brfalse, declined);
            _il.Emit(OpCodes.Ldloc, ValueTemp());
            _il.Emit(OpCodes.Stloc, result);
        }

        _il.MarkLabel(done);
        _stack.RemoveRange(first, _stack.Count - first);
        _stack.Add(ValueEntry);
        EmitInvalidateGlobals(_stack, insn.Next);
        return FallThrough(insn);
    }

    /// <summary>Stores the offset after a call in a generator body's
    /// <see cref="CallFrame.Ip"/>, where frame-chain readers find it, as the
    /// interpreter does for a call of a script function.</summary>
    private void EmitStoreCallIp(Insn insn)
    {
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldc_I4, insn.Next);
        _il.Emit(OpCodes.Stfld, JitMembers.FrameIp);
    }

    private void EmitReceiver(bool isMethod, int first)
    {
        if (isMethod)
        {
            EmitLoadValue(first);
        }
        else
        {
            EmitConstant(JsValue.Undefined);
        }
    }

    private LocalBuilder? _calleeTemp;
    private LocalBuilder? _entryTemp;
    private readonly LocalBuilder?[] _bodyTemps = new LocalBuilder?[JitFunctionEntry.MaxFixedArity + 1];
}
