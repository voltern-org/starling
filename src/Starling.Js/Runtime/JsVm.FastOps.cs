// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Bytecode;

namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    /// <summary>The opcodes that <see cref="RunFastOps"/> may execute,
    /// numbered densely so its switch compiles to one jump table. The opcode
    /// values themselves are sparse, which splits a switch on them into
    /// clusters joined by compare chains.</summary>
    private enum FastOp : byte
    {
        None,
        Nop,
        LoadConst,
        LoadTrue,
        LoadFalse,
        LoadNull,
        LoadUndefined,
        LoadZero,
        DeclareLocal,
        LoadLocal,
        StoreLocal,
        LoadCellLocal,
        StoreCellLocal,
        LoadUpvalue,
        StoreUpvalue,
        Pop,
        Dup,
        Dup2,
        Swap,
        Add,
        Sub,
        Mul,
        Div,
        Mod,
        BitAnd,
        BitOr,
        BitXor,
        Shl,
        Shr,
        Ushr,
        Inc,
        Dec,
        StrictEq,
        StrictNEq,
        Lt,
        LtEq,
        Gt,
        GtEq,
        Not,
        Jump,
        JumpIfTrue,
        JumpIfFalse,
        JumpIfNotNullish,
        LoadProperty,
        StoreProperty,
        LoadLocalChecked,
        LoadComputed,
    }

    /// <summary>The <see cref="FastOp"/> of each opcode byte, or
    /// <see cref="FastOp.None"/>. Dispatch tests it before it calls out, so
    /// other opcodes pay one load.</summary>
    private static readonly FastOp[] s_fastOps = BuildFastOps(inLoop: false);

    /// <summary>The <see cref="FastOp"/> of each opcode byte inside
    /// <see cref="RunFastOps"/>. Dispatch does not enter the loop for
    /// property access, so a miss costs no call.</summary>
    private static readonly FastOp[] s_fastLoopOps = BuildFastOps(inLoop: true);

    private enum NumberOpKind : byte
    {
        None,
        Arithmetic,
        Comparison,
    }

    /// <summary>The binary opcodes that <see cref="NumberArithmetic"/> and
    /// <see cref="NumberComparison"/> evaluate, indexed by opcode byte.</summary>
    private static readonly NumberOpKind[] s_numberOpKinds = BuildNumberOpKinds();

    private static NumberOpKind[] BuildNumberOpKinds()
    {
        var table = new NumberOpKind[256];
        foreach (var op in (ReadOnlySpan<Opcode>)[
            Opcode.Add, Opcode.Sub, Opcode.Mul, Opcode.Div, Opcode.Mod,
            Opcode.BitAnd, Opcode.BitOr, Opcode.BitXor, Opcode.Shl, Opcode.Shr, Opcode.Ushr])
        {
            table[(byte)op] = NumberOpKind.Arithmetic;
        }

        foreach (var op in (ReadOnlySpan<Opcode>)[
            Opcode.StrictEq, Opcode.StrictNEq, Opcode.Lt, Opcode.LtEq, Opcode.Gt, Opcode.GtEq])
        {
            table[(byte)op] = NumberOpKind.Comparison;
        }

        return table;
    }

    private static FastOp[] BuildFastOps(bool inLoop)
    {
        var table = new FastOp[256];
        Opcode[] ops =
        [
            Opcode.Nop,
            Opcode.LoadConst,
            Opcode.LoadTrue,
            Opcode.LoadFalse,
            Opcode.LoadNull,
            Opcode.LoadUndefined,
            Opcode.LoadZero,
            Opcode.DeclareLocal,
            Opcode.LoadLocal,
            Opcode.StoreLocal,
            Opcode.LoadCellLocal,
            Opcode.StoreCellLocal,
            Opcode.LoadUpvalue,
            Opcode.StoreUpvalue,
            Opcode.Pop,
            Opcode.Dup,
            Opcode.Dup2,
            Opcode.Swap,
            Opcode.Add,
            Opcode.Sub,
            Opcode.Mul,
            Opcode.Div,
            Opcode.Mod,
            Opcode.BitAnd,
            Opcode.BitOr,
            Opcode.BitXor,
            Opcode.Shl,
            Opcode.Shr,
            Opcode.Ushr,
            Opcode.Inc,
            Opcode.Dec,
            Opcode.StrictEq,
            Opcode.StrictNEq,
            Opcode.Lt,
            Opcode.LtEq,
            Opcode.Gt,
            Opcode.GtEq,
            Opcode.Not,
            Opcode.Jump,
            Opcode.JumpIfTrue,
            Opcode.JumpIfFalse,
            Opcode.JumpIfNotNullish,
            Opcode.LoadProperty,
            Opcode.StoreProperty,
            Opcode.LoadLocalChecked,
            Opcode.LoadComputed,
        ];
        for (var i = 0; i < ops.Length; i++)
        {
            // The FastOp members follow the order of this list.
            System.Diagnostics.Debug.Assert(((FastOp)(i + 1)).ToString() == ops[i].ToString());
            table[(byte)ops[i]] = (FastOp)(i + 1);
        }

        if (!inLoop)
        {
            table[(byte)Opcode.LoadProperty] = FastOp.None;
            table[(byte)Opcode.StoreProperty] = FastOp.None;
            table[(byte)Opcode.LoadComputed] = FastOp.None;
        }

        return table;
    }

    /// <summary>Runs the simple opcodes that start at <paramref name="ipRef"/>
    /// until one needs Dispatch: an opcode outside <see cref="FastOp"/>, an
    /// operand outside its fast path (a non-Number operand for arithmetic, a
    /// full operand stack, a non-Cell binding, a property access that needs
    /// a lookup), or a back edge that the JIT tier must observe. Leaves that
    /// opcode at <paramref name="ipRef"/>. Returns true if the data slot or
    /// indexed read already missed, so Dispatch can skip that check.</summary>
    /// <remarks>Dispatch keeps ip, sp and the stack in memory because its
    /// helpers take them by reference and its locals exceed what the JIT
    /// tracks. This method holds them in registers. It never grows the stack,
    /// switches frames, or runs code that can re-enter the VM, so it needs no
    /// flush. Its frame exists only during the call, so it adds nothing to the
    /// native cost of a barrier frame. Straight-line code always ends, so it
    /// counts only back edges toward the abort check that Dispatch makes on
    /// its step count. AggressiveOptimization compiles it optimized on first
    /// call: cold scripts call it many times before tiering would promote it,
    /// and NativeAOT code has no tiered profile either.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private bool RunFastOps(CallFrame frame, byte[] code, JsValue[] stack, JsValue[] locals,
        ref int ipRef, ref int spRef, ref int maxSpRef, ref int stepRef)
    {
        const int AbortCheckMask = 0x3FF;
        var chunk = frame.Chunk;
        if (!chunk.HasBuilderLayout || code != chunk.Code || locals.Length < chunk.LocalCount)
        {
            // The readers without a bounds check rely on the builder's layout
            // of this code and on a full locals array.
            return false;
        }

        var ip = ipRef;
        var sp = spRef;
        var maxSp = maxSpRef;
        var steps = stepRef;
        var readMiss = false;
        bool condition;

        while (true)
        {
            switch (s_fastLoopOps[code[ip]])
            {
                case FastOp.Nop:
                    ip += 1;
                    break;

                // ----- Constants -----
                case FastOp.LoadConst:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    JsValue.Copy(in Literal(chunk, OperandU16(code, ip + 1)), ref stack[sp++]);
                    ip += 3;
                    goto Pushed;
                case FastOp.LoadTrue:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    stack[sp++] = JsValue.Boolean(true);
                    ip += 1;
                    goto Pushed;
                case FastOp.LoadFalse:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    stack[sp++] = JsValue.Boolean(false);
                    ip += 1;
                    goto Pushed;
                case FastOp.LoadNull:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    stack[sp++] = JsValue.Null;
                    ip += 1;
                    goto Pushed;
                case FastOp.LoadUndefined:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    stack[sp++] = default;
                    ip += 1;
                    goto Pushed;
                case FastOp.LoadZero:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    stack[sp++] = JsValue.Number(0);
                    ip += 1;
                    goto Pushed;

                // ----- Locals -----
                case FastOp.DeclareLocal:
                    LocalSlot(locals, OperandU16(code, ip + 1)) = default;
                    ip += 3;
                    break;
                case FastOp.LoadLocalChecked:
                    {
                        // Dispatch throws for a binding in its temporal dead
                        // zone. Any other binding reads as LoadLocal does.
                        ref var binding = ref LocalSlot(locals, OperandU16(code, ip + 1));
                        if (binding.IsObject && ReferenceEquals(binding.AsObject, _runtime.Realm.TdzSentinel))
                        {
                            goto Decline;
                        }

                        goto case FastOp.LoadLocal;
                    }
                case FastOp.LoadLocal:
                    {
                        var slot = OperandU16(code, ip + 1);
                        ref var local = ref LocalSlot(locals, slot);

                        // Fuse adjacent operations only when neither can run script or throw.
                        switch ((Opcode)OperandByte(code, ip + 3))
                        {
                            // `x++` or `x--` as a statement:
                            // LoadLocal s; Inc|Dec; StoreLocal s.
                            case Opcode.Inc:
                            case Opcode.Dec:
                                if (local.Kind == JsValueKind.Number
                                    && (Opcode)OperandByte(code, ip + 4) == Opcode.StoreLocal
                                    && OperandU16(code, ip + 5) == slot)
                                {
                                    local = JsValue.Number(local.NumericPayload
                                        + ((Opcode)OperandByte(code, ip + 3) == Opcode.Inc ? 1 : -1));
                                    ip += 7;
                                    goto Next;
                                }

                                break;

                            case Opcode.LoadProperty:
                                {
                                    if (sp >= stack.Length)
                                    {
                                        goto Decline;
                                    }

                                    var cacheId = OperandU16(code, ip + 6);
                                    if (cacheId != 0xFFFF
                                        && JitTryLoadDataProperty(this, frame, ref local, OperandU16(code, ip + 4), cacheId, out stack[sp]))
                                    {
                                        sp++;
                                        ip += 8;
                                        goto Pushed;
                                    }

                                    JsValue.Copy(in local, ref stack[sp++]);
                                    ip += 3;
                                    goto ReadMiss;
                                }

                            // A numeric right operand cannot be an uninitialized binding.
                            case Opcode.LoadLocal:
                            case Opcode.LoadLocalChecked:
                            case Opcode.LoadConst:
                                {
                                    var op = (Opcode)OperandByte(code, ip + 6);
                                    var kind = s_numberOpKinds[(byte)op];
                                    if ((kind == NumberOpKind.None && op != Opcode.LoadComputed) || sp >= stack.Length)
                                    {
                                        break;
                                    }

                                    var index = OperandU16(code, ip + 4);
                                    ref readonly var right = ref (Opcode)OperandByte(code, ip + 3) == Opcode.LoadConst
                                        ? ref Literal(chunk, index)
                                        : ref LocalSlot(locals, index);
                                    if (op == Opcode.LoadComputed)
                                    {
                                        // A miss needs both operands. Let the normal load check
                                        // uninitialized bindings and grow the stack if needed.
                                        if (sp + 1 >= stack.Length
                                            || (right.IsObject && ReferenceEquals(right.AsObject, _runtime.Realm.TdzSentinel)))
                                        {
                                            break;
                                        }

                                        if (!right.IsNumber || !TryLoadIndexed(in local, in right, out stack[sp]))
                                        {
                                            JsValue.Copy(in local, ref stack[sp++]);
                                            JsValue.Copy(in right, ref stack[sp++]);
                                            ip += 6;
                                            goto ReadMiss;
                                        }

                                        sp++;
                                        ip += 7;
                                        goto Pushed;
                                    }

                                    if (local.Kind != JsValueKind.Number || right.Kind != JsValueKind.Number)
                                    {
                                        break;
                                    }

                                    ip += 7;
                                    if (kind == NumberOpKind.Comparison)
                                    {
                                        condition = NumberComparison(op, local.NumericPayload, right.NumericPayload);
                                        goto Condition;
                                    }

                                    var result = JsValue.Number(NumberArithmetic(op, local.NumericPayload, right.NumericPayload));
                                    if ((Opcode)OperandByte(code, ip) == Opcode.StoreLocal)
                                    {
                                        LocalSlot(locals, OperandU16(code, ip + 1)) = result;
                                        ip += 3;
                                        goto Next;
                                    }

                                    stack[sp++] = result;
                                    goto Pushed;
                                }

                            // A local tested by a conditional jump.
                            case Opcode.JumpIfFalse:
                                {
                                    var d = OperandI32(code, ip + 4);
                                    if (ToBooleanFast(in local))
                                    {
                                        ip += 8;
                                        goto Next;
                                    }

                                    ip += 8 + d;
                                    if (d < 0)
                                    {
                                        goto BackEdge;
                                    }

                                    goto Next;
                                }
                        }

                        if (sp >= stack.Length)
                        {
                            goto Decline;
                        }

                        JsValue.Copy(in local, ref stack[sp++]);
                        ip += 3;
                        goto Pushed;
                    }
                case FastOp.StoreLocal:
                    JsValue.Copy(in stack[--sp], ref LocalSlot(locals, OperandU16(code, ip + 1)));
                    ip += 3;
                    break;
                case FastOp.LoadCellLocal:
                    {
                        if (sp >= stack.Length
                            || LocalSlot(locals, OperandU16(code, ip + 1)).AsObjectOrNull is not Cell cell)
                        {
                            goto Decline;
                        }

                        JsValue.Copy(in cell.Value, ref stack[sp++]);
                        ip += 3;
                        goto Pushed;
                    }
                case FastOp.StoreCellLocal:
                    {
                        if (LocalSlot(locals, OperandU16(code, ip + 1)).AsObjectOrNull is not Cell cell)
                        {
                            goto Decline;
                        }

                        JsValue.Copy(in stack[--sp], ref cell.Value);
                        ip += 3;
                        break;
                    }
                case FastOp.LoadUpvalue:
                    {
                        // Every upvalue is a Cell; Dispatch handles the rest.
                        if (sp >= stack.Length
                            || frame.Upvalues is not JsValue[] upvalues
                            || upvalues[OperandU16(code, ip + 1)].AsObjectOrNull is not Cell cell)
                        {
                            goto Decline;
                        }

                        JsValue.Copy(in cell.Value, ref stack[sp++]);
                        ip += 3;
                        goto Pushed;
                    }
                case FastOp.StoreUpvalue:
                    {
                        if (frame.Upvalues is not JsValue[] upvalues
                            || upvalues[OperandU16(code, ip + 1)].AsObjectOrNull is not Cell cell)
                        {
                            goto Decline;
                        }

                        JsValue.Copy(in stack[--sp], ref cell.Value);
                        ip += 3;
                        break;
                    }

                // ----- Stack manipulation -----
                case FastOp.Pop:
                    sp--;
                    ip += 1;
                    break;
                case FastOp.Dup:
                    if (sp >= stack.Length)
                    {
                        goto Decline;
                    }

                    JsValue.Copy(in stack[sp - 1], ref stack[sp]);
                    sp++;
                    ip += 1;
                    goto Pushed;
                case FastOp.Dup2:
                    // (..., a, b) → (..., a, b, a, b)
                    if (sp + 1 >= stack.Length)
                    {
                        goto Decline;
                    }

                    JsValue.Copy(in stack[sp - 2], ref stack[sp]);
                    JsValue.Copy(in stack[sp - 1], ref stack[sp + 1]);
                    sp += 2;
                    ip += 1;
                    goto Pushed;
                case FastOp.Swap:
                    {
                        var b = stack[sp - 1];
                        stack[sp - 1] = stack[sp - 2];
                        stack[sp - 2] = b;
                        ip += 1;
                        break;
                    }

                // ----- Number arithmetic (§6.1.6.1) -----
                // Bitwise operands go through ToInt32 (§7.1.6); shift counts
                // use their low five bits.
                case FastOp.Add:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(a + b);
                        goto Binary;
                    }
                case FastOp.Sub:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(a - b);
                        goto Binary;
                    }
                case FastOp.Mul:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(a * b);
                        goto Binary;
                    }
                case FastOp.Div:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(a / b);
                        goto Binary;
                    }
                case FastOp.Mod:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberRemainder(a, b));
                        goto Binary;
                    }
                case FastOp.BitAnd:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberToInt32(a) & NumberToInt32(b));
                        goto Binary;
                    }
                case FastOp.BitOr:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberToInt32(a) | NumberToInt32(b));
                        goto Binary;
                    }
                case FastOp.BitXor:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberToInt32(a) ^ NumberToInt32(b));
                        goto Binary;
                    }
                case FastOp.Shl:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberToInt32(a) << (NumberToInt32(b) & 31));
                        goto Binary;
                    }
                case FastOp.Shr:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number(NumberToInt32(a) >> (NumberToInt32(b) & 31));
                        goto Binary;
                    }
                case FastOp.Ushr:
                    {
                        if (!Numbers(stack, sp, out var a, out var b))
                        {
                            goto Decline;
                        }

                        stack[sp - 2] = JsValue.Number((uint)NumberToInt32(a) >> (NumberToInt32(b) & 31));
                        goto Binary;
                    }
                case FastOp.Inc:
                case FastOp.Dec:
                    {
                        ref var top = ref stack[sp - 1];
                        if (top.Kind != JsValueKind.Number)
                        {
                            goto Decline;
                        }

                        top = JsValue.Number(top.NumericPayload + ((Opcode)OperandByte(code, ip) == Opcode.Inc ? 1 : -1));
                        ip += 1;
                        break;
                    }

                // ----- Comparison -----
                // §7.2.16 IsStrictlyEqual neither throws nor runs user code,
                // so every operand pair stays here.
                case FastOp.StrictEq:
                case FastOp.StrictNEq:
                    {
                        ref readonly var a = ref stack[sp - 2];
                        ref readonly var b = ref stack[sp - 1];
                        bool equal;
                        if (a.Kind == JsValueKind.Number && b.Kind == JsValueKind.Number)
                        {
                            // A NaN operand makes == false, as in JS.
                            equal = a.NumericPayload == b.NumericPayload;
                        }
                        else
                        {
                            equal = JsValue.StrictEquals(a, b);
                        }

                        condition = equal == ((Opcode)OperandByte(code, ip) == Opcode.StrictEq);
                        sp -= 2;
                        ip += 1;
                        goto Condition;
                    }
                case FastOp.Lt:
                case FastOp.LtEq:
                case FastOp.Gt:
                case FastOp.GtEq:
                    {
                        ref readonly var a = ref stack[sp - 2];
                        ref readonly var b = ref stack[sp - 1];
                        if (a.Kind != JsValueKind.Number || b.Kind != JsValueKind.Number)
                        {
                            goto Decline;
                        }

                        // §7.2.13 IsLessThan: a NaN operand makes every C#
                        // ordering false, as the undefined result does in JS.
                        var x = a.NumericPayload;
                        var y = b.NumericPayload;
                        condition = (Opcode)OperandByte(code, ip) switch
                        {
                            Opcode.Lt => x < y,
                            Opcode.LtEq => x <= y,
                            Opcode.Gt => x > y,
                            _ => x >= y,
                        };
                        sp -= 2;
                        ip += 1;
                        goto Condition;
                    }
                case FastOp.Not:
                    {
                        ref var top = ref stack[sp - 1];
                        top = JsValue.Boolean(!ToBooleanFast(in top));
                        ip += 1;
                        break;
                    }

                // ----- Control flow -----
                case FastOp.Jump:
                    {
                        var d = OperandI32(code, ip + 1);
                        if (d < 0 && JitMode != Jit.JitMode.Off)
                        {
                            goto Decline;
                        }

                        ip += 5 + d;
                        if (d < 0)
                        {
                            goto BackEdge;
                        }

                        break;
                    }
                case FastOp.JumpIfTrue:
                    {
                        var d = OperandI32(code, ip + 1);
                        if (d < 0 && JitMode != Jit.JitMode.Off)
                        {
                            goto Decline;
                        }

                        if (!ToBooleanFast(in stack[--sp]))
                        {
                            ip += 5;
                            break;
                        }

                        ip += 5 + d;
                        if (d < 0)
                        {
                            goto BackEdge;
                        }

                        break;
                    }
                case FastOp.JumpIfFalse:
                    {
                        var d = OperandI32(code, ip + 1);
                        if (ToBooleanFast(in stack[--sp]))
                        {
                            ip += 5;
                            break;
                        }

                        ip += 5 + d;
                        if (d < 0)
                        {
                            goto BackEdge;
                        }

                        break;
                    }
                case FastOp.JumpIfNotNullish:
                    {
                        var d = OperandI32(code, ip + 1);
                        ip += stack[--sp].IsNullish ? 5 : 5 + d;
                        break;
                    }

                // A hole can have an inherited getter. Leave both operands intact on a miss.
                case FastOp.LoadComputed:
                    {
                        if (!TryLoadIndexed(in stack[sp - 2], in stack[sp - 1], out var indexed))
                        {
                            goto ReadMiss;
                        }

                        JsValue.Copy(in indexed, ref stack[sp - 2]);
                        goto Binary;
                    }
                case FastOp.LoadProperty:
                    {
                        var cacheId = OperandU16(code, ip + 3);
                        ref var receiver = ref stack[sp - 1];
                        if (cacheId == 0xFFFF
                            || !JitTryLoadDataProperty(this, frame, ref receiver, OperandU16(code, ip + 1), cacheId, out var value))
                        {
                            goto ReadMiss;
                        }

                        JsValue.Copy(in value, ref receiver);
                        ip += 5;
                        break;
                    }
                case FastOp.StoreProperty:
                    {
                        var cacheId = OperandU16(code, ip + 3);
                        ref var receiver = ref stack[sp - 2];
                        if (cacheId == 0xFFFF || !receiver.IsObject)
                        {
                            goto Decline;
                        }

                        var o = receiver.AsObject;
                        ref readonly var ic = ref chunk.Caches[cacheId];
                        var sh = o.Shape;
                        if (sh is null || !ReferenceEquals(sh, ic.Shape) || ic.Kind != InlineCacheKind.StoreSlot
                            || !o.SupportsInlineCache)
                        {
                            goto Decline;
                        }

                        ref var value = ref stack[sp - 1];
                        o.WriteSlot(ic.Slot, value);
                        JsValue.Copy(in value, ref receiver);
                        sp--;
                        ip += 5;
                        break;
                    }

                default:
                    goto Decline;
            }

            goto Next;

        Binary:
            sp--;
            ip += 1;
            goto Next;

            // A comparison result feeds a conditional jump right after it
            // without a trip through the operand stack.
        Condition:
            {
                var jump = (Opcode)OperandByte(code, ip);
                if (jump != Opcode.JumpIfFalse && jump != Opcode.JumpIfTrue)
                {
                    stack[sp++] = JsValue.Boolean(condition);
                    goto Pushed;
                }

                var d = OperandI32(code, ip + 1);
                if (jump == Opcode.JumpIfTrue && d < 0 && JitMode != Jit.JitMode.Off)
                {
                    // Dispatch runs the jump and reports the back edge.
                    stack[sp++] = JsValue.Boolean(condition);
                    maxSp = Math.Max(maxSp, sp);
                    goto Decline;
                }

                if (condition != (jump == Opcode.JumpIfTrue))
                {
                    ip += 5;
                    goto Next;
                }

                ip += 5 + d;
                if (d >= 0)
                {
                    goto Next;
                }
            }

        BackEdge:
            if ((++steps & AbortCheckMask) == 0)
            {
                _runtime.AbortToken.ThrowIfCancellationRequested();
            }

            goto Next;

        Pushed:
            if (sp > maxSp)
            {
                maxSp = sp;
            }

        Next:
            continue;

        ReadMiss:
            maxSp = Math.Max(maxSp, sp);
            readMiss = true;
        Decline:
            break;
        }

        ipRef = ip;
        spRef = sp;
        maxSpRef = maxSp;
        stepRef = steps;
        return readMiss;
    }

    /// <summary>§7.1.2 ToBoolean with the Boolean and Number cases inline. A
    /// Number is false for ±0 and NaN, the only values whose magnitude is not
    /// greater than 0; a Boolean payload is 1 or 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ToBooleanFast(in JsValue v) =>
        v.Kind is JsValueKind.Boolean or JsValueKind.Number
            ? Math.Abs(v.NumericPayload) > 0
            : JsValue.ToBoolean(v);

    /// <summary>The result of a binary arithmetic or bitwise opcode on two
    /// Numbers (§6.1.6.1). Bitwise operands go through ToInt32 (§7.1.6);
    /// shift counts use their low five bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double NumberArithmetic(Opcode op, double a, double b) => op switch
    {
        Opcode.Add => a + b,
        Opcode.Sub => a - b,
        Opcode.Mul => a * b,
        Opcode.Div => a / b,
        Opcode.Mod => NumberRemainder(a, b),
        Opcode.BitAnd => NumberToInt32(a) & NumberToInt32(b),
        Opcode.BitOr => NumberToInt32(a) | NumberToInt32(b),
        Opcode.BitXor => NumberToInt32(a) ^ NumberToInt32(b),
        Opcode.Shl => NumberToInt32(a) << (NumberToInt32(b) & 31),
        Opcode.Shr => NumberToInt32(a) >> (NumberToInt32(b) & 31),
        _ => (uint)NumberToInt32(a) >> (NumberToInt32(b) & 31),
    };

    /// <summary>The result of a comparison opcode on two Numbers. A NaN
    /// operand makes every C# comparison but != false, which matches
    /// §7.2.13 IsLessThan and §6.1.6.1.13 Number::equal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NumberComparison(Opcode op, double a, double b) => op switch
    {
        Opcode.Lt => a < b,
        Opcode.LtEq => a <= b,
        Opcode.Gt => a > b,
        Opcode.GtEq => a >= b,
        Opcode.StrictEq => a == b,
        _ => a != b,
    };

    /// <summary>Reads the two operands on top of <paramref name="stack"/>
    /// when both are Numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Numbers(JsValue[] stack, int sp, out double a, out double b)
    {
        ref readonly var left = ref stack[sp - 2];
        ref readonly var right = ref stack[sp - 1];
        a = left.NumericPayload;
        b = right.NumericPayload;
        return left.Kind == JsValueKind.Number && right.Kind == JsValueKind.Number;
    }
}
