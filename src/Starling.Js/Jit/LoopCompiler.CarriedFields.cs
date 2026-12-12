// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed partial class LoopCompiler
{
    private sealed record CarriedFields(Insn Update, Insn Input, Insn Argument, Insn Read, List<Insn> Expression)
    {
        public required string LastName { get; init; }
        public required LocalBuilder[] Current { get; init; }
        public required LocalBuilder[] Invariant { get; init; }
        public required LocalBuilder Prototype { get; init; }
        public required LocalBuilder Changed { get; init; }
        public required LocalBuilder LastRead { get; init; }
    }

    private CarriedFields? _carried;

    private void ChooseCarriedFields(List<Insn> ordered, PairPlan pair)
    {
        // A local assigned from a.f(b.g(k)) can stay in registers across back-edges
        // if its only other use is a numeric method and no script can observe it.
        var start = ordered.IndexOf(pair.First) - 7;
        if (start < 0 || _frameMayCatch || _typing == LocalTyping.Values || ordered.Count < start + 10)
        {
            return;
        }

        var update = ordered[start];
        var input = ordered[start + 3];
        var arg = ordered[start + 6];
        if (update.Op != Opcode.LoadLocal || input.Op != Opcode.LoadLocal || input.A == update.A
            || ordered[start + 1].Op != Opcode.Dup || ordered[start + 2].Op != Opcode.LoadProperty
            || ordered[start + 4].Op != Opcode.Dup || ordered[start + 5].Op != Opcode.LoadProperty
            || ordered[start + 9] is not { Op: Opcode.StoreLocal } store || store.A != update.A
            || !_promoted.ContainsKey(update.A) || !_promoted.ContainsKey(input.A) || !NumericLoad(arg))
        {
            return;
        }

        bool NumericLoad(Insn op) => op.Op == Opcode.LoadZero || op.Op == Opcode.LoadConst && _chunk.Constants[op.A] is double
            || op.Op == Opcode.LoadLocal && op.A != update.A && op.A != input.A && _promoted.ContainsKey(op.A);

        var read = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var op = ordered[i];
            if (op.IsExit || (op.IsLabel && op.Ip != _header))
            {
                return;
            }

            if (i >= start && i < start + 10 || read >= 0 && i < read + 5)
            {
                continue;
            }

            if (op.Op == Opcode.LoadLocal && op.A == update.A && read < 0 && i + 4 < ordered.Count
                && ordered[i + 1].Op == Opcode.Dup && ordered[i + 2].Op == Opcode.LoadProperty
                && ordered[i + 3].Op == Opcode.LoadLocal && ordered[i + 3].A == input.A
                && ordered[i + 4] is { Op: Opcode.CallMethod, A: 1 })
            {
                read = i;
                continue;
            }

            if (!NumericLoad(op) && !(op.Op == Opcode.StoreLocal && op.A != update.A && op.A != input.A && _promoted.ContainsKey(op.A))
                && op.Op is not (Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div or Opcode.Inc or Opcode.Dec
                    or Opcode.Lt or Opcode.Gt or Opcode.LtEq or Opcode.GtEq or Opcode.JumpIfFalse or Opcode.JumpIfTrue or Opcode.Jump))
            {
                return;
            }
        }

        if (read < 0 || CachedMethod(ordered[read + 2]) is not { } reader)
        {
            return;
        }

        var body = reader.Body;
        var decoder = new LoopCompiler(body, 0, body.Code.Length, 0, MaxFunctionStack, LocalTyping.Doubles, function: true);
        var expression = ReadFieldExpression(body, decoder, 0, pair.Guard.Fields, false, out var name);
        if (expression is null || name is null)
        {
            return;
        }

        string Key(int index) => (string)_chunk.Constants[ordered[index].A]!;
        var methods = new MethodPair.LoopMethods(Key(start + 5), Key(start + 2), Key(read + 2), reader.JitEntry!);
        _pair = pair with { Guard = pair.Guard with { Methods = methods } };
        foreach (var (slot, kind) in _promoted)
        {
            if (slot == update.A || slot == input.A)
            {
                _promoted[slot] = LocalKind.Value;
            }
            else if (kind == LocalKind.Value)
            {
                // The reader's return was unknown during widening. Guard every other
                // local as numeric so arithmetic cannot invoke user coercion hooks.
                _promoted[slot] = LocalKind.Number;
            }
        }

        _carried = new CarriedFields(update, input, arg, ordered[read], expression)
        {
            LastName = name,
            Current = NumberFields(pair.Guard.Fields.SlotCount),
            Invariant = NumberFields(pair.Guard.Fields.SlotCount),
            Prototype = _il.DeclareLocal(typeof(JsObject)),
            Changed = _il.DeclareLocal(typeof(bool)),
            LastRead = _il.DeclareLocal(typeof(string)),
        };
        for (var i = 1; i < 10; i++)
        {
            _fusedReads.Add(ordered[start + i].Ip);
        }

        for (var i = 1; i < 5; i++)
        {
            _fusedReads.Add(ordered[read + i].Ip);
        }
    }

    private LocalBuilder[] NumberFields(int count)
    {
        var fields = new LocalBuilder[count];
        for (var i = 0; i < count; i++)
        {
            fields[i] = _il.DeclareLocal(typeof(double));
        }

        return fields;
    }

    private void EmitCarriedGuards(CarriedFields plan, Label bail)
    {
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Call, JitMembers.LoopPair);
        _il.Emit(OpCodes.Ldloc, _realm!);
        _il.Emit(OpCodes.Ldarg, ArgFrames);
        _il.Emit(OpCodes.Ldloc, _slotLocals[plan.Update.A]);
        _il.Emit(OpCodes.Ldloc, _slotLocals[plan.Input.A]);
        _il.Emit(OpCodes.Call, JitMembers.MatchLoop);
        _il.Emit(OpCodes.Stloc, plan.Prototype);
        _il.Emit(OpCodes.Ldloc, plan.Prototype);
        _il.Emit(OpCodes.Brfalse, bail);
        EmitReadFields(_slotLocals[plan.Update.A], plan.Current, bail);
        EmitReadFields(_slotLocals[plan.Input.A], plan.Invariant, bail);
    }

    private bool EmitCarriedOperation(Insn insn, CarriedFields plan)
    {
        if (insn == plan.Update)
        {
            var arg = plan.Argument;
            if (arg.Op == Opcode.LoadLocal)
            {
                _il.Emit(OpCodes.Ldloc, _slotLocals[arg.A]);
                if (_promoted[arg.A] == LocalKind.Int32)
                {
                    _il.Emit(OpCodes.Conv_R8);
                }
            }
            else
            {
                _il.Emit(OpCodes.Ldc_R8, arg.Op == Opcode.LoadZero ? 0d : (double)_chunk.Constants[arg.A]!);
            }

            EmitFieldUpdate(_pair!, plan.Current, plan.Invariant);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Stloc, plan.Changed);
            _il.Emit(OpCodes.Ldstr, _pair!.LastName);
        }
        else if (insn == plan.Read)
        {
            EmitFieldMath(plan.Expression, plan.Current, plan.Invariant);
            PushResult(LocalKind.Number);
            _il.Emit(OpCodes.Ldstr, plan.LastName);
        }
        else
        {
            return false;
        }

        _il.Emit(OpCodes.Stloc, plan.LastRead);
        return true;
    }

    private void EmitFieldUpdate(PairPlan pair, LocalBuilder[] current, LocalBuilder[] input)
    {
        var scalar = _il.DeclareLocal(typeof(double));
        _il.Emit(OpCodes.Stloc, scalar);
        var temporary = NumberFields(current.Length);
        EmitFieldMath(pair.Produce, input, [scalar]);
        Save(temporary);
        EmitFieldMath(pair.Consume, current, temporary);
        Save(current);

        // Commit all fields together: later expressions may still read earlier fields.
        void Save(LocalBuilder[] fields)
        {
            for (var i = fields.Length - 1; i >= 0; i--)
            {
                _il.Emit(OpCodes.Stloc, fields[i]);
            }
        }
    }

    private void EmitFieldMath(List<Insn> expression, LocalBuilder[] receiver, LocalBuilder[] argument)
    {
        foreach (var op in expression)
        {
            if (op.Op is Opcode.LoadThis or Opcode.LoadThisChecked or Opcode.LoadLocal)
            {
                _il.Emit(OpCodes.Ldloc, (op.Op == Opcode.LoadLocal ? argument : receiver)[op.A]);
            }
            else
            {
                _il.Emit(op.Op switch { Opcode.Add => OpCodes.Add, Opcode.Sub => OpCodes.Sub, Opcode.Mul => OpCodes.Mul, _ => OpCodes.Div });
            }
        }
    }

    private void EmitCarriedResult(CarriedFields plan)
    {
        var done = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, plan.LastRead);
        _il.Emit(OpCodes.Brfalse, done);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldloc, plan.LastRead);
        _il.Emit(OpCodes.Call, JitMembers.NotePropertyLoad);
        _il.Emit(OpCodes.Ldloc, plan.Changed);
        _il.Emit(OpCodes.Brfalse, done);
        EmitFieldObject(plan.Prototype, plan.Current);
        _il.Emit(OpCodes.Stloc, _slotLocals[plan.Update.A]);
        _il.MarkLabel(done);
    }

    private void EmitFieldObject(LocalBuilder prototype, LocalBuilder[] fields)
    {
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Call, JitMembers.LoopPair);
        _il.Emit(OpCodes.Ldloc, _realm!);
        _il.Emit(OpCodes.Ldloc, prototype);
        _il.Emit(OpCodes.Ldc_I4, fields.Length);
        _il.Emit(OpCodes.Newarr, typeof(JsValue));
        for (var i = 0; i < fields.Length; i++)
        {
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4, i);
            EmitLoadAsValue(fields[i], LocalKind.Number);
            _il.Emit(OpCodes.Stelem, typeof(JsValue));
        }

        _il.Emit(OpCodes.Call, JitMembers.CreateResult);
    }
}
