// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed partial class LoopCompiler
{
    private sealed record InlineCall(int Index, Insn Call, JitFunctionEntry Target, Chunk Body, List<Insn> Expression)
    {
        public required LocalKind Result { get; init; }
        public required string? LastName { get; init; }
    }

    private InlineCall? _inline;
    private readonly Dictionary<string, LocalBuilder> _inlineNumbers = new(StringComparer.Ordinal);

    private InlineCall? ChooseInlineCall(JsVm vm, int index, JsFunction fn)
    {
        // No jump or argument evaluation may change the target between its guarded load and the call.
        foreach (var load in _insns.Values)
        {
            if (load.IsExit || load.A != index || load.Op is not (Opcode.LoadGlobal or Opcode.LoadGlobalChecked))
            {
                continue;
            }

            var argc = 0;
            var ip = load.Next;
            while (_insns.TryGetValue(ip, out var next) && !next.IsLabel && !next.IsExit)
            {
                if (next.Op == Opcode.Call && next.A == argc && fn.JitEntry!.Has(argc))
                {
                    return NumericExpression(vm, index, next, fn);
                }

                if (next.Op is not (Opcode.LoadLocal or Opcode.LoadZero)
                    && !(next.Op == Opcode.LoadConst && _chunk.Constants[next.A] is double))
                {
                    break;
                }

                argc++;
                ip = next.Next;
            }
        }

        return null;
    }

    private static InlineCall? NumericExpression(JsVm vm, int index, Insn call, JsFunction fn)
    {
        var body = fn.Body;
        var decoder = new LoopCompiler(body, 0, body.Code.Length, 0, MaxFunctionStack, LocalTyping.Doubles, function: true);
        var expression = new List<Insn>();
        string? lastName = null;
        var depth = 0;
        var ip = 0;
        // Bound code growth and the extra operand locals in the caller.
        while (ip < body.Code.Length && expression.Count < 24)
        {
            var op = decoder.Decode(ip);
            switch (op.Op)
            {
                case Opcode.LoadLocal when op.A < call.A:
                case Opcode.LoadZero:
                case Opcode.LoadConst when body.Constants[op.A] is double:
                    depth++;
                    break;
                case Opcode.LoadGlobal:
                case Opcode.LoadGlobalChecked:
                    lastName = (string)body.Constants[op.A]!;
                    if (!vm.JitReadGlobalNumber(lastName, out _))
                    {
                        return null;
                    }

                    depth++;
                    break;
                case Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div or Opcode.Mod or Opcode.Pow
                    or Opcode.BitOr or Opcode.BitAnd or Opcode.BitXor or Opcode.Shl or Opcode.Shr or Opcode.Ushr when depth >= 2:
                    depth--;
                    break;
                case Opcode.Return when depth == 1:
                    return new InlineCall(index, call, fn.JitEntry!, body, expression)
                    {
                        LastName = lastName,
                        Result = InlineKind(expression[^1].Op),
                    };
                default:
                    return null;
            }

            expression.Add(op);
            ip = op.Next;
        }

        return null;
    }

    private static LocalKind InlineKind(Opcode op) => op is Opcode.BitOr or Opcode.BitAnd or Opcode.BitXor
        or Opcode.Shl or Opcode.Shr ? LocalKind.Int32 : LocalKind.Number;

    // The callee and its globals share the same invalidation boundary after a helper runs script.
    private void EmitInlineGuards(int index, Label fail)
    {
        if (_inline is not { } plan || index != plan.Index)
        {
            return;
        }

        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Ldloc, _globalLocals[index]);
        _il.Emit(OpCodes.Ldloc, _realm!);
        _il.Emit(OpCodes.Ldarg, ArgFrames);
        _il.Emit(OpCodes.Call, JitMembers.Matches);
        _il.Emit(OpCodes.Brfalse, fail);
        foreach (var op in plan.Expression)
        {
            if (op.Op is Opcode.LoadGlobal or Opcode.LoadGlobalChecked)
            {
                var name = (string)plan.Body.Constants[op.A]!;
                if (!_inlineNumbers.TryGetValue(name, out var local))
                {
                    local = _il.DeclareLocal(typeof(double));
                    _inlineNumbers.Add(name, local);
                }

                _il.Emit(OpCodes.Ldarg, ArgVm);
                _il.Emit(OpCodes.Ldstr, name);
                _il.Emit(OpCodes.Ldloca, local);
                _il.Emit(OpCodes.Call, JitMembers.ReadGlobalNumber);
                _il.Emit(OpCodes.Brfalse, fail);
            }
        }
    }

    private void EmitInlineCall(InlineCall plan)
    {
        var first = _stack.Count - plan.Call.A;
        for (var i = first; i < _stack.Count; i++)
        {
            if (NeedsCheck(_stack[i]))
            {
                EmitNumberCheck(_stack[i], i, ColdExit([.. _stack], ~plan.Call.Ip));
            }
        }

        // Keep the original operands intact until every guard has passed. No operation below
        // can run script or throw. Use doubles for arithmetic so overflow needs no callee frame.
        foreach (var op in plan.Expression)
        {
            switch (op.Op)
            {
                case Opcode.LoadLocal:
                    EmitLoadDouble(_stack[first + op.A], first + op.A);
                    PushResult(LocalKind.Number);
                    break;
                case Opcode.LoadZero:
                case Opcode.LoadConst:
                    _stack.Add(new Known(JsValue.Number(op.Op == Opcode.LoadZero ? 0 : (double)plan.Body.Constants[op.A]!)));
                    break;
                case Opcode.LoadGlobal:
                case Opcode.LoadGlobalChecked:
                    _il.Emit(OpCodes.Ldloc, _inlineNumbers[(string)plan.Body.Constants[op.A]!]);
                    PushResult(LocalKind.Number);
                    break;
                default:
                    var d = _stack.Count - 2;
                    EmitNumberBinary(op.Op, _stack[d], _stack[d + 1], d);
                    ReplaceTop(2, InlineKind(op.Op));
                    break;
            }
        }

        if (plan.LastName is not null)
        {
            _il.Emit(OpCodes.Ldc_I4, JitLoopClosure.InlineNameIndex);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad!);
        }

        if (plan.Result == LocalKind.Int32)
        {
            EmitLoadInt32(_stack[^1], _stack.Count - 1);
        }
        else
        {
            EmitLoadDouble(_stack[^1], _stack.Count - 1);
        }

        ReplaceTop(plan.Call.A + 2, plan.Result);
    }
}
