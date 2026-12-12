// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed partial class LoopCompiler
{
    // Cold exits snapshot the stack during initialization. Only the properties
    // already defined at that offset belong on the interpreter's object.
    private sealed record Literal(Insn[] Definitions, LocalBuilder[] Fields, int Count) : Entry;

    // A second set of fields keeps the previous iteration's value intact
    // until every initializer has finished and StoreLocal commits the new one.
    private sealed record ScalarSlot(Literal Value, LocalBuilder Active);

    private readonly Dictionary<int, Literal> _literals = [];
    private readonly Dictionary<int, ScalarSlot> _scalarSlots = [];
    private readonly Dictionary<int, LocalBuilder> _scalarReads = [];

    private void ChooseScalarLiteral(Insn start)
    {
        // Bound the reconstruction code at each exit.
        if (_generator || _frameMayCatch || _chunk.HasDirectEval || _literals.Count >= 8)
        {
            return;
        }

        var definitions = new List<Insn>();
        var next = start.Next;
        while (_insns.TryGetValue(next, out var insn) && !insn.IsExit && !insn.IsLabel
            && !insn.Ends && insn.Target < 0)
        {
            next = insn.Next;
            var baseDepth = insn.DepthIn - StackEffect(insn).Pops;
            if (baseDepth < start.DepthIn)
            {
                // The literal is an operand, not the receiver (e.g. a nested object).
                return;
            }

            if (baseDepth > start.DepthIn)
            {
                // A typed store can terminate fallthrough even inside an expression.
                if (insn.Op is Opcode.StoreLocal or Opcode.StoreGlobal)
                {
                    return;
                }

                continue;
            }

            if (insn.Op == Opcode.DefineDataProperty && definitions.Count < 8)
            {
                definitions.Add(insn);
                continue;
            }

            if (insn.Op == Opcode.LoadProperty && FieldIndex(definitions, insn) >= 0)
            {
                _literals.Add(start.Ip, new Literal([.. definitions], DeclareFields(definitions.Count), 0));
            }
            else if (insn.Op == Opcode.StoreLocal && OnlyOwnReads(insn, definitions))
            {
                var literal = new Literal([.. definitions], DeclareFields(definitions.Count), 0);
                _literals.Add(start.Ip, literal);
                var stored = new Literal(literal.Definitions, DeclareFields(definitions.Count), definitions.Count);
                _scalarSlots.Add(insn.A, new ScalarSlot(stored, _il.DeclareLocal(typeof(bool))));
                foreach (var load in _insns.Values)
                {
                    if (!load.IsExit && load.A == insn.A && load.Op is Opcode.LoadLocal or Opcode.LoadLocalChecked)
                    {
                        _scalarReads.Add(load.Ip, stored.Fields[FieldIndex(definitions, _insns[load.Next])]);
                        _fusedReads.Add(load.Next);
                    }
                }
            }

            return;
        }
    }

    private LocalBuilder[] DeclareFields(int count)
    {
        var fields = new LocalBuilder[count];
        for (var i = 0; i < count; i++)
        {
            fields[i] = _il.DeclareLocal(typeof(JsValue));
        }

        return fields;
    }

    private int FieldIndex(IReadOnlyList<Insn> definitions, Insn read)
    {
        // Duplicate keys keep their original position but the last value wins.
        for (var i = definitions.Count - 1; i >= 0; i--)
        {
            if (Equals(_chunk.Constants[definitions[i].A], _chunk.Constants[read.A]))
            {
                return i;
            }
        }

        return -1;
    }

    private bool OnlyOwnReads(Insn store, List<Insn> definitions)
    {
        var slot = store.A;
        if (_promoted.GetValueOrDefault(slot) != LocalKind.Value || _cellSlots.Contains(slot))
        {
            return false;
        }

        // Every read must follow this one store without an intervening entry
        // or redeclaration. No call, capture or alias can observe identity.
        var end = int.MaxValue;
        var last = store.Ip;
        foreach (var use in _insns.Values)
        {
            if (use.Ip > store.Ip && use.IsLabel)
            {
                end = Math.Min(end, use.Ip);
            }

            if (use.IsExit || use == store)
            {
                continue;
            }

            if (use.Op == Opcode.MakeClosure)
            {
                foreach (var capture in ((JsFunction)_chunk.Constants[use.A]!).Captures)
                {
                    if (capture.IsLocalCapture && capture.Index == slot)
                    {
                        return false;
                    }
                }
            }

            if (use.A != slot || (!UsesSlot(use.Op) && use.Op != Opcode.ForOfStep))
            {
                continue;
            }

            if (use.Op is Opcode.DeclareLocal or Opcode.DeclareLocalTdz)
            {
                if (use.Ip > store.Ip)
                {
                    end = Math.Min(end, use.Ip);
                }

                continue;
            }

            if (use.Op is not (Opcode.LoadLocal or Opcode.LoadLocalChecked) || use.Ip < store.Ip
                || !_insns.TryGetValue(use.Next, out var read) || read.IsLabel || read.IsExit
                || read.Op != Opcode.LoadProperty || FieldIndex(definitions, read) < 0)
            {
                return false;
            }

            last = Math.Max(last, read.Ip);
        }

        return last > store.Ip && last < end;
    }

    private bool EmitScalarInstruction(Insn insn)
    {
        var top = _stack.Count - 1;
        switch (insn.Op)
        {
            case Opcode.NewObject when _literals.TryGetValue(insn.Ip, out var literal):
                _stack.Add(literal);
                return true;
            case Opcode.DefineDataProperty when _stack[top - 1] is Literal building:
                EmitLoadValue(top);
                _il.Emit(OpCodes.Stloc, building.Fields[building.Count]);
                _stack.RemoveAt(top);
                _stack[top - 1] = building with { Count = building.Count + 1 };
                return true;
            case Opcode.LoadProperty when _stack[top] is Literal source:
                EmitScalarName(insn);
                _il.Emit(OpCodes.Ldloc, source.Fields[FieldIndex(source.Definitions, insn)]);
                ReplaceTop(1, LocalKind.Value);
                return true;
            case Opcode.StoreLocal when _stack[top] is Literal complete:
                var target = _scalarSlots[insn.A];
                for (var i = 0; i < complete.Count; i++)
                {
                    _il.Emit(OpCodes.Ldloc, complete.Fields[i]);
                    _il.Emit(OpCodes.Stloc, target.Value.Fields[i]);
                }

                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stloc, target.Active);
                _stack.RemoveAt(top);
                return true;
            case Opcode.LoadLocal or Opcode.LoadLocalChecked when _scalarReads.TryGetValue(insn.Ip, out var field):
                EmitScalarName(_insns[insn.Next]);
                _il.Emit(OpCodes.Ldloc, field);
                PushResult(LocalKind.Value);
                return true;
            case Opcode.DeclareLocal or Opcode.DeclareLocalTdz when _scalarSlots.TryGetValue(insn.A, out var slot):
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, slot.Active);
                break;
        }

        return false;
    }

    private void EmitScalarName(Insn read)
    {
        if (_lastGlobalLoad is not null)
        {
            _il.Emit(OpCodes.Ldc_I4, read.A);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
            return;
        }

        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldstr, (string)_chunk.Constants[read.A]!);
        _il.Emit(OpCodes.Call, JitMembers.NotePropertyLoad);
    }

    private void EmitScalarSlots()
    {
        foreach (var (slot, scalar) in _scalarSlots)
        {
            var skip = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, scalar.Active);
            _il.Emit(OpCodes.Brfalse, skip);
            if (_slotLocals.TryGetValue(slot, out var promoted))
            {
                EmitLiteral(scalar.Value);
                _il.Emit(OpCodes.Stloc, promoted);
            }
            else
            {
                // A loop leaves lexical bindings with TDZ checks in the frame.
                _il.Emit(OpCodes.Ldloc, _locals);
                _il.Emit(OpCodes.Ldc_I4, slot);
                EmitLiteral(scalar.Value);
                _il.Emit(OpCodes.Stelem, typeof(JsValue));
            }

            _il.MarkLabel(skip);
        }
    }

    private void EmitLiteral(Literal literal)
    {
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Call, JitMembers.NewObject);
        _il.Emit(OpCodes.Stloc, ValueTemp());
        for (var i = 0; i < literal.Count; i++)
        {
            _il.Emit(OpCodes.Ldarg, ArgVm);
            EmitHelperFrame();
            _il.Emit(OpCodes.Ldloc, ValueTemp());
            _il.Emit(OpCodes.Ldloc, literal.Fields[i]);
            _il.Emit(OpCodes.Ldc_I4, literal.Definitions[i].A);
            _il.Emit(OpCodes.Ldc_I4, literal.Definitions[i].B);
            _il.Emit(OpCodes.Call, JitMembers.DefineDataProperty);
        }

        _il.Emit(OpCodes.Ldloc, ValueTemp());
    }
}
