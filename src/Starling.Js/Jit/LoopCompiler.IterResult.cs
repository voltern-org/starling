// SPDX-License-Identifier: Apache-2.0
using System.Reflection;
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Iterator results that a loop region never allocates.</summary>
/// <remarks>A local qualifies when every store to it takes the result of a
/// method call with at most one argument and every read of it is followed by
/// a read of its <c>done</c> or <c>value</c> property. When the call runs the
/// realm's original %GeneratorPrototype%.next and the step gives a plain
/// result, the code keeps the result's two values in IL locals and marks the
/// local virtual; its frame slot then holds a stale value. The result object
/// is an ordinary object with two own data properties, so reading them from
/// the IL locals is exact, and nothing else can reach it. An exit to the
/// interpreter allocates the object into the slot. A frame that may catch a
/// throw would read the slot in its handler, so such regions keep the object.</remarks>
internal sealed partial class LoopCompiler
{
    private static readonly MethodInfo GeneratorNextParts = typeof(JsVm).GetMethod(nameof(JsVm.JitGeneratorNextParts),
        BindingFlags.Instance | BindingFlags.NonPublic,
        [typeof(JitFrameStack), typeof(JsValue), typeof(JsValue), typeof(JsValue).MakeByRefType(), typeof(bool).MakeByRefType()])
        ?? throw new MissingMemberException(nameof(JsVm.JitGeneratorNextParts));

    private static readonly MethodInfo IterResult = typeof(JsVm).GetMethod(nameof(JsVm.JitIterResult),
        BindingFlags.Instance | BindingFlags.NonPublic, [typeof(JsValue), typeof(bool)])
        ?? throw new MissingMemberException(nameof(JsVm.JitIterResult));

    private static readonly FieldInfo RealmGeneratorNext = typeof(JsRealm).GetField(nameof(JsRealm.GeneratorNext),
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingMemberException(nameof(JsRealm.GeneratorNext));

    /// <summary>The IL locals of one local slot that may hold a virtual result.</summary>
    private sealed class VirtualResult(int slot)
    {
        public int Slot { get; } = slot;

        public LocalBuilder Virtual = null!;

        public LocalBuilder Value = null!;

        public LocalBuilder Done = null!;
    }

    /// <summary>Virtual result slots, by slot.</summary>
    private readonly Dictionary<int, VirtualResult> _virtualSlots = [];

    /// <summary>Call sites whose result a virtual slot stores, by offset.</summary>
    private readonly Dictionary<int, VirtualResult> _virtualCalls = [];

    /// <summary>Property reads of a virtual slot, by offset, which the read
    /// of the slot before them emits.</summary>
    private readonly HashSet<int> _fusedReads = [];

    private LocalBuilder? _partsStatus;

    /// <summary>Chooses the local slots that may hold a virtual result. Call
    /// after <see cref="ChoosePromotedLocals"/>: a chosen slot stays in the frame.</summary>
    private void ChooseVirtualResults()
    {
        if (_function || _generator || _frameMayCatch || _chunk.HasDirectEval)
        {
            return;
        }

        var calls = new Dictionary<int, Insn>();
        foreach (var insn in _insns.Values)
        {
            if (!insn.IsExit && insn.Op == Opcode.CallMethod && insn.A <= 1)
            {
                calls[insn.Next] = insn;
            }
        }

        var candidates = new Dictionary<int, bool>();
        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit || insn.Op != Opcode.StoreLocal)
            {
                continue;
            }

            var stored = insn.A;
            var ok = !insn.IsLabel && calls.ContainsKey(insn.Ip);
            candidates[stored] = candidates.GetValueOrDefault(stored, true) && ok;
        }

        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit || !candidates.TryGetValue(insn.A, out var ok) || !ok || !UsesSlot(insn.Op))
            {
                continue;
            }

            switch (insn.Op)
            {
                case Opcode.StoreLocal:
                case Opcode.DeclareLocal:
                case Opcode.DeclareLocalTdz:
                    break;
                case Opcode.LoadLocal:
                case Opcode.LoadLocalChecked:
                    candidates[insn.A] = ResultRead(insn) is not null;
                    break;
                default:
                    candidates[insn.A] = false;
                    break;
            }
        }

        foreach (var (slot, ok) in candidates)
        {
            if (ok)
            {
                _virtualSlots.Add(slot, new VirtualResult(slot));
                _promoted.Remove(slot);
            }
        }

        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit || !_virtualSlots.TryGetValue(insn.A, out var result))
            {
                continue;
            }

            if (insn.Op == Opcode.StoreLocal)
            {
                _virtualCalls.Add(calls[insn.Ip].Ip, result);
            }
            else if (insn.Op is Opcode.LoadLocal or Opcode.LoadLocalChecked)
            {
                _fusedReads.Add(ResultRead(insn)!.Ip);
            }
        }
    }

    /// <summary>Opcodes whose first operand is a local slot.</summary>
    private static bool UsesSlot(Opcode op) => op is Opcode.LoadLocal or Opcode.LoadLocalChecked or Opcode.StoreLocal
        or Opcode.DeclareLocal or Opcode.DeclareLocalTdz or Opcode.InitCellLocal or Opcode.InitCellLocalTdz
        or Opcode.LoadCellLocal or Opcode.LoadCellLocalChecked or Opcode.StoreCellLocal or Opcode.StoreCellLocalChecked
        or Opcode.RefreshLetBinding or Opcode.PromoteParamCell or Opcode.BindCallee;

    /// <summary>The read of <c>done</c> or <c>value</c> that follows the load
    /// <paramref name="load"/>, or null.</summary>
    private Insn? ResultRead(Insn load)
        => _insns.TryGetValue(load.Next, out var read) && !read.IsExit && !read.IsLabel && read.Op == Opcode.LoadProperty
            && _chunk.Constants[read.A] is "done" or "value"
            ? read
            : null;

    /// <summary>Declares the locals of the virtual slots, none virtual, and
    /// leaves before any work when the frame's locals have escaped.</summary>
    private void EmitVirtualResultsPrologue()
    {
        if (_virtualSlots.Count == 0)
        {
            return;
        }

        var start = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg, ArgFrame);
        _il.Emit(OpCodes.Ldfld, JitMembers.FrameLocalsEscaped);
        _il.Emit(OpCodes.Brfalse, start);
        _il.Emit(OpCodes.Ldc_I4, _header);
        _il.Emit(OpCodes.Stloc, _resume);
        _il.Emit(OpCodes.Br, _return);
        _il.MarkLabel(start);
        _partsStatus = _il.DeclareLocal(typeof(int));
        foreach (var result in _virtualSlots.Values)
        {
            result.Virtual = _il.DeclareLocal(typeof(bool));
            result.Value = _il.DeclareLocal(typeof(JsValue));
            result.Done = _il.DeclareLocal(typeof(bool));
        }
    }

    /// <summary>A store to a virtual slot's frame slot outside a call: the
    /// slot holds what the frame holds.</summary>
    private void EmitClearVirtual(Insn insn)
    {
        if (_virtualSlots.TryGetValue(insn.A, out var result))
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, result.Virtual);
        }
    }

    /// <summary>At a call site whose result a virtual slot stores: steps a
    /// generator through <see cref="JsVm.JitGeneratorNextParts"/> when the
    /// callee is the realm's original next, and marks the slot virtual when
    /// the step gave a plain result. Every other path through the call site
    /// marks the slot not virtual. Emitted after the call's resume offset is stored.</summary>
    private void EmitVirtualCall(Insn insn, int first, int calleeDepth, LocalBuilder result, Label done)
    {
        if (!_virtualCalls.TryGetValue(insn.Ip, out var target))
        {
            return;
        }

        var generic = _il.DefineLabel();
        if (_stack[calleeDepth] is InLocal { Kind: LocalKind.Value })
        {
            _il.Emit(OpCodes.Ldloca, ValueLocal(calleeDepth));
            _il.Emit(OpCodes.Ldfld, JitMembers.ValueRef);
            _il.Emit(OpCodes.Ldloc, _realm!);
            _il.Emit(OpCodes.Ldfld, RealmGeneratorNext);
            _il.Emit(OpCodes.Bne_Un, generic);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Ldarg, ArgFrames);
            EmitLoadValue(first);
            if (insn.A == 1)
            {
                EmitLoadValue(calleeDepth + 1);
            }
            else
            {
                EmitConstant(JsValue.Undefined);
            }

            _il.Emit(OpCodes.Ldloca, target.Value);
            _il.Emit(OpCodes.Ldloca, target.Done);
            _il.Emit(OpCodes.Call, GeneratorNextParts);
            _il.Emit(OpCodes.Stloc, _partsStatus!);
            _il.Emit(OpCodes.Ldloc, _partsStatus!);
            _il.Emit(OpCodes.Brfalse, generic);
            _il.Emit(OpCodes.Ldloc, _partsStatus!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Stloc, target.Virtual);
            // The store after the call writes an object result to the frame
            // slot and skips a virtual one.
            _il.Emit(OpCodes.Ldloc, target.Value);
            _il.Emit(OpCodes.Stloc, result);
            _il.Emit(OpCodes.Br, done);
        }

        // The call may exit to the interpreter, which must find the last result.
        _il.MarkLabel(generic);
        EmitMaterialize(target);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, target.Virtual);
    }

    /// <summary>A store to a virtual slot, which follows its call: a virtual
    /// result leaves the frame slot as it is, since an exit writes the
    /// result there. Returns false when the slot is not virtual.</summary>
    private bool EmitVirtualStore(Insn store)
    {
        if (!_virtualSlots.TryGetValue(store.A, out var target))
        {
            return false;
        }

        var top = _stack.Count - 1;
        var skip = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, target.Virtual);
        _il.Emit(OpCodes.Brtrue, skip);
        _il.Emit(OpCodes.Ldloc, _locals);
        _il.Emit(OpCodes.Ldc_I4, store.A);
        EmitLoadValue(top);
        _il.Emit(OpCodes.Stelem, typeof(JsValue));
        _il.MarkLabel(skip);
        _stack.RemoveAt(top);
        return true;
    }

    /// <summary>A load of a virtual slot and the property read after it:
    /// reads the IL local of a virtual result, else the frame slot and the
    /// property as the two instructions would. Returns false when the load
    /// is not of a virtual slot.</summary>
    private bool EmitVirtualRead(Insn load)
    {
        if (!_virtualSlots.TryGetValue(load.A, out var source) || ResultRead(load) is not { } read
            || !_fusedReads.Contains(read.Ip))
        {
            return false;
        }

        var depth = _stack.Count;
        var slow = _il.DefineLabel();
        var join = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, source.Virtual);
        _il.Emit(OpCodes.Brfalse, slow);
        if ((string)_chunk.Constants[read.A]! == "done")
        {
            _il.Emit(OpCodes.Ldloc, source.Done);
            _il.Emit(OpCodes.Call, JitMembers.BooleanValue);
        }
        else
        {
            _il.Emit(OpCodes.Ldloc, source.Value);
        }

        _il.Emit(OpCodes.Stloc, ValueLocal(depth));
        _il.Emit(OpCodes.Br, join);

        _il.MarkLabel(slow);
        _il.Emit(OpCodes.Ldloc, _locals);
        _il.Emit(OpCodes.Ldc_I4, load.A);
        _il.Emit(OpCodes.Ldelem, typeof(JsValue));
        PushResult(LocalKind.Value);
        if (load.Op == Opcode.LoadLocalChecked)
        {
            EmitTdzCheck(ValueLocal(depth), load);
        }

        StoreIp(read.Next);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        EmitLoadValue(depth);
        _il.Emit(OpCodes.Ldc_I4, read.A);
        _il.Emit(OpCodes.Ldc_I4, read.B);
        _il.Emit(OpCodes.Call, JitMembers.LoadProperty);
        ReplaceTop(1, LocalKind.Value);
        EmitInvalidateGlobals(_stack, read.Next);
        _il.MarkLabel(join);
        return true;
    }

    /// <summary>Before an exit: allocates the result object of each virtual
    /// slot into its frame slot.</summary>
    private void EmitMaterializeResults()
    {
        foreach (var result in _virtualSlots.Values)
        {
            EmitMaterialize(result);
        }
    }

    private void EmitMaterialize(VirtualResult result)
    {
        {
            var skip = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, result.Virtual);
            _il.Emit(OpCodes.Brfalse, skip);
            _il.Emit(OpCodes.Ldloc, _locals);
            _il.Emit(OpCodes.Ldc_I4, result.Slot);
            _il.Emit(OpCodes.Ldarg, ArgVm);
            _il.Emit(OpCodes.Ldloc, result.Value);
            _il.Emit(OpCodes.Ldloc, result.Done);
            _il.Emit(OpCodes.Call, IterResult);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
            _il.MarkLabel(skip);
        }
    }
}
