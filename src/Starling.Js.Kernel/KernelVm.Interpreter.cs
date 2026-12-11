// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Kernel;

internal interface IExecutionMode
{
    /// <summary>Check the stack and code bounds before every instruction.</summary>
    static abstract bool Checked { get; }
}

internal readonly struct FastMode : IExecutionMode
{
    public static bool Checked => false;
}

internal readonly struct CheckedMode : IExecutionMode
{
    public static bool Checked => true;
}

// The interpreter. It reads operands, locals and the operand stack through
// pointers without a check, because CodeBlockBuilder proved each operand and
// the stack depth, and a call checks the stack limit before it makes a frame.
// A value that a script controls (an array index, a callee, a receiver, a
// captured slot) is checked here before it is used as an address.
public sealed unsafe partial class KernelVm
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadU16(byte* ip) => Unsafe.ReadUnaligned<ushort>(ip);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadI32(byte* ip) => Unsafe.ReadUnaligned<int>(ip);

    /// <summary>Runs the current frame until the entry frame that C# code
    /// started returns, and gives its result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Value Execute<TMode>()
        where TMode : struct, IExecutionMode
    {
        const int AbortCheckMask = 0x3FF;
        var frame = _frame;
        var block = frame->Code;
        var ip = frame->Ip;
        var fp = frame->Locals;
        var sp = _sp;
        var constants = block->Constants;

        // The operands of a call, set by the opcode that jumps to CallCommon.
        Value callee;
        Value thisValue;
        Value* argBase;
        int argc;
        Value* resultSlot;
        FrameFlags callFlags;
        Value result;
        var backEdges = 0;

        while (true)
        {
            if (TMode.Checked)
            {
                CheckBounds(block, fp, sp, ip);
            }

            switch ((Op)(*ip++))
            {
                case Op.Halt:
                    result = sp > fp + block->LocalCount ? sp[-1] : Value.Undefined;
                    goto ReturnCommon;

                case Op.LoadConst:
                    *sp++ = constants[ReadU16(ip)];
                    ip += 2;
                    continue;

                case Op.LoadFunction:
                    {
                        var info = block->Functions[ReadU16(ip)];
                        ip += 2;
                        _sp = sp;
                        *sp++ = Value.FromCell(NewTopLevelFunction(info));
                        continue;
                    }

                case Op.MakeClosure:
                    {
                        var info = block->Functions[ReadU16(ip)];
                        ip += 2;
                        _sp = sp;
                        var closure = MakeClosure(frame, info, sp);
                        *sp++ = closure;
                        continue;
                    }

                case Op.LoadTrue:
                    *sp++ = Value.True;
                    continue;
                case Op.LoadFalse:
                    *sp++ = Value.False;
                    continue;
                case Op.LoadNull:
                    *sp++ = Value.Null;
                    continue;
                case Op.LoadUndefined:
                    *sp++ = Value.Undefined;
                    continue;
                case Op.LoadZero:
                    *sp++ = Value.FromInt32(0);
                    continue;

                case Op.LoadLocal:
                    *sp++ = fp[ReadU16(ip)];
                    ip += 2;
                    continue;
                case Op.StoreLocal:
                    fp[ReadU16(ip)] = *--sp;
                    ip += 2;
                    continue;
                case Op.DeclareLocal:
                    fp[ReadU16(ip)] = Value.Undefined;
                    ip += 2;
                    continue;

                case Op.InitCellLocal:
                    _sp = sp;
                    fp[ReadU16(ip)] = Value.FromCell(NewBox(Value.Undefined));
                    ip += 2;
                    continue;
                case Op.InitCellLocalTdz:
                    _sp = sp;
                    fp[ReadU16(ip)] = Value.FromCell(NewBox(Value.Uninitialized));
                    ip += 2;
                    continue;
                case Op.PromoteParamCell:
                    {
                        var slot = ReadU16(ip);
                        ip += 2;
                        _sp = sp;

                        // The argument stays in its local while the box is allocated.
                        var box = NewBox(Value.Undefined);
                        Cell.Field(box, Cell.BoxValue) = fp[slot];
                        fp[slot] = Value.FromCell(box);
                        continue;
                    }

                case Op.LoadCellLocal:
                case Op.LoadCellLocalChecked:
                    {
                        var box = fp[ReadU16(ip)];
                        ip += 2;
                        if (!Cell.Is(box, CellKind.Box))
                        {
                            throw NotABox();
                        }

                        var value = Cell.Field(box.AsCell, Cell.BoxValue);
                        if (value.IsUninitialized && ip[-3] == (byte)Op.LoadCellLocalChecked)
                        {
                            _sp = sp;
                            throw ReferenceError("Cannot access a binding before its initialization");
                        }

                        *sp++ = value;
                        continue;
                    }

                case Op.StoreCellLocal:
                    {
                        var box = fp[ReadU16(ip)];
                        ip += 2;
                        if (!Cell.Is(box, CellKind.Box))
                        {
                            throw NotABox();
                        }

                        Cell.Field(box.AsCell, Cell.BoxValue) = *--sp;
                        continue;
                    }

                case Op.LoadUpvalue:
                case Op.LoadUpvalueChecked:
                    {
                        // Link proved the index is below the capture count, and a
                        // function with captures always has its upvalue cell.
                        var box = frame->Upvalues[ReadU16(ip)];
                        ip += 2;
                        if (!Cell.Is(box, CellKind.Box))
                        {
                            throw NotABox();
                        }

                        var value = Cell.Field(box.AsCell, Cell.BoxValue);
                        if (value.IsUninitialized && ip[-3] == (byte)Op.LoadUpvalueChecked)
                        {
                            _sp = sp;
                            throw ReferenceError("Cannot access a binding before its initialization");
                        }

                        *sp++ = value;
                        continue;
                    }

                case Op.StoreUpvalue:
                    {
                        var box = frame->Upvalues[ReadU16(ip)];
                        ip += 2;
                        if (!Cell.Is(box, CellKind.Box))
                        {
                            throw NotABox();
                        }

                        Cell.Field(box.AsCell, Cell.BoxValue) = *--sp;
                        continue;
                    }

                case Op.LoadGlobalChecked:
                    {
                        var index = ReadU16(ip);
                        ip += 2;
                        var cache = block->GlobalCaches + index;
                        if (Cell.ShapeId(_global) == cache->ShapeId)
                        {
                            *sp++ = *cache->Slot;
                            continue;
                        }

                        _sp = sp;
                        var value = LoadGlobalSlow(block->Atoms[index], cache, out var isGetter, out callee);
                        if (isGetter)
                        {
                            *sp = Value.FromCell(_global);
                            thisValue = *sp;
                            argBase = sp + 1;
                            argc = 0;
                            resultSlot = sp;
                            callFlags = FrameFlags.None;
                            sp++;
                            goto CallCommon;
                        }

                        *sp++ = value;
                        continue;
                    }

                case Op.StoreGlobal:
                    {
                        var index = ReadU16(ip);
                        ip += 2;
                        var cache = block->GlobalCaches + index;
                        if (Cell.ShapeId(_global) == cache->ShapeId)
                        {
                            *cache->Slot = *--sp;
                            continue;
                        }

                        _sp = sp;
                        StoreGlobalSlow(block->Atoms[index], sp[-1], cache, block->IsStrict || frame->ClassDepth > 0);
                        sp--;
                        continue;
                    }

                case Op.DeclareGlobalVar:
                    _sp = sp;
                    DeclareGlobal(block->Atoms[ReadU16(ip)]);
                    ip += 2;
                    continue;

                case Op.GlobalDeclInstantiation:
                    _sp = sp;
                    InstantiateGlobals((Bytecode.GlobalDecls)_chunks[block->ChunkIndex].Constants[ReadU16(ip)]!);
                    ip += 2;
                    continue;

                case Op.Pop:
                    sp--;
                    continue;
                case Op.Dup:
                    *sp = sp[-1];
                    sp++;
                    continue;

                case Op.Add:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        if ((left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32)
                        {
                            var sum = (long)left.AsInt32 + right.AsInt32;
                            sp[-1] = sum == (int)sum ? Value.FromInt32((int)sum) : Value.FromDouble(sum);
                            continue;
                        }

                        if (left.IsNumber && right.IsNumber)
                        {
                            sp[-1] = Value.FromDouble(left.AsNumber + right.AsNumber);
                            continue;
                        }

                        sp[-1] = Value.FromDouble(ToNumberSlow(left) + ToNumberSlow(right));
                        continue;
                    }

                case Op.Sub:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        if ((left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32)
                        {
                            var difference = (long)left.AsInt32 - right.AsInt32;
                            sp[-1] = difference == (int)difference ? Value.FromInt32((int)difference) : Value.FromDouble(difference);
                            continue;
                        }

                        sp[-1] = left.IsNumber && right.IsNumber
                            ? Value.FromDouble(left.AsNumber - right.AsNumber)
                            : Value.FromDouble(ToNumberSlow(left) - ToNumberSlow(right));
                        continue;
                    }

                case Op.Mul:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        if ((left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32)
                        {
                            var a = left.AsInt32;
                            var b = right.AsInt32;
                            var product = (long)a * b;

                            // A zero product of a negative operand is negative zero, which no int32 holds.
                            if (product == (int)product && (product != 0 || (a | b) >= 0))
                            {
                                sp[-1] = Value.FromInt32((int)product);
                                continue;
                            }

                            sp[-1] = Value.FromDouble((double)a * b);
                            continue;
                        }

                        sp[-1] = left.IsNumber && right.IsNumber
                            ? Value.FromDouble(left.AsNumber * right.AsNumber)
                            : Value.FromDouble(ToNumberSlow(left) * ToNumberSlow(right));
                        continue;
                    }

                case Op.Neg:
                    {
                        var operand = sp[-1];
                        if (operand.IsInt32)
                        {
                            var i = operand.AsInt32;
                            sp[-1] = i != 0 && i != int.MinValue ? Value.FromInt32(-i) : Value.FromDouble(-(double)i);
                            continue;
                        }

                        sp[-1] = Value.FromDouble(-(operand.IsNumber ? operand.AsDouble : ToNumberSlow(operand)));
                        continue;
                    }

                case Op.Inc:
                    {
                        var operand = sp[-1];
                        if (operand.IsInt32)
                        {
                            var i = operand.AsInt32;
                            sp[-1] = i != int.MaxValue ? Value.FromInt32(i + 1) : Value.FromDouble(i + 1.0);
                            continue;
                        }

                        sp[-1] = Value.FromDouble((operand.IsNumber ? operand.AsDouble : ToNumberSlow(operand)) + 1);
                        continue;
                    }

                case Op.Dec:
                    {
                        var operand = sp[-1];
                        if (operand.IsInt32)
                        {
                            var i = operand.AsInt32;
                            sp[-1] = i != int.MinValue ? Value.FromInt32(i - 1) : Value.FromDouble(i - 1.0);
                            continue;
                        }

                        sp[-1] = Value.FromDouble((operand.IsNumber ? operand.AsDouble : ToNumberSlow(operand)) - 1);
                        continue;
                    }

                case Op.BitAnd:
                    sp--;
                    sp[-1] = Value.FromInt32(ToInt32(sp[-1]) & ToInt32(sp[0]));
                    continue;
                case Op.BitOr:
                    sp--;
                    sp[-1] = Value.FromInt32(ToInt32(sp[-1]) | ToInt32(sp[0]));
                    continue;
                case Op.BitXor:
                    sp--;
                    sp[-1] = Value.FromInt32(ToInt32(sp[-1]) ^ ToInt32(sp[0]));
                    continue;
                case Op.Shl:
                    sp--;
                    sp[-1] = Value.FromInt32(ToInt32(sp[-1]) << (ToInt32(sp[0]) & 31));
                    continue;
                case Op.Ushr:
                    sp--;
                    sp[-1] = Value.FromUInt32((uint)ToInt32(sp[-1]) >> (ToInt32(sp[0]) & 31));
                    continue;

                case Op.Lt:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        sp[-1] = (left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32
                            ? Value.FromBoolean(left.AsInt32 < right.AsInt32)
                            : Value.FromBoolean(ToNumber(left) < ToNumber(right));
                        continue;
                    }

                case Op.LtEq:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        sp[-1] = (left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32
                            ? Value.FromBoolean(left.AsInt32 <= right.AsInt32)
                            : Value.FromBoolean(ToNumber(left) <= ToNumber(right));
                        continue;
                    }

                case Op.Gt:
                    {
                        var right = sp[-1];
                        var left = sp[-2];
                        sp--;
                        sp[-1] = (left.Bits & right.Bits) >= Value.Int32Tag && Value.HasInt32
                            ? Value.FromBoolean(left.AsInt32 > right.AsInt32)
                            : Value.FromBoolean(ToNumber(left) > ToNumber(right));
                        continue;
                    }

                case Op.StrictEq:
                    sp--;
                    sp[-1] = Value.FromBoolean(StrictEquals(sp[-1], sp[0]));
                    continue;

                case Op.LoadProperty:
                    {
                        var nameIndex = ReadU16(ip);
                        var cacheId = ReadU16(ip + 2);
                        ip += 4;
                        var receiver = sp[-1];
                        var cache = cacheId != 0xFFFF ? block->Caches + cacheId : _uncached;
                        if (receiver.IsCell)
                        {
                            var obj = receiver.AsCell;

                            // Only a JS object of the cached shape has this word, so the cached slot is inside it.
                            if (Cell.ShapeId(obj) == cache->ShapeId)
                            {
                                var kind = cache->Kind;
                                if (kind == InlineCacheKind.OwnSlot)
                                {
                                    var offset = cache->Offset;
                                    sp[-1] = offset >= 0
                                        ? *(Value*)(obj + offset)
                                        : ((Value*)(Cell.Field(obj, Cell.AuxOffset).AsCell + Cell.ValuesItems))[~offset];
                                    continue;
                                }

                                if (kind == InlineCacheKind.ArrayLength)
                                {
                                    sp[-1] = Value.FromUInt32(*(uint*)(obj + Cell.ArrayLength));
                                    continue;
                                }

                                if (cache->Epoch == _epoch)
                                {
                                    if (kind == InlineCacheKind.ProtoSlot)
                                    {
                                        sp[-1] = *cache->Slot;
                                        continue;
                                    }

                                    if (kind == InlineCacheKind.ProtoGetter)
                                    {
                                        // The epoch is unchanged, so the slot still holds the accessor cell.
                                        callee = Cell.Field((*cache->Slot).AsCell, Cell.AccessorGetter);
                                        if (callee.IsUndefined)
                                        {
                                            sp[-1] = Value.Undefined;
                                            continue;
                                        }

                                        thisValue = receiver;
                                        argBase = sp;
                                        argc = 0;
                                        resultSlot = sp - 1;
                                        callFlags = FrameFlags.None;
                                        goto CallCommon;
                                    }
                                }
                            }
                        }

                        _sp = sp;
                        var value = GetPropertySlow(receiver, block->Atoms[nameIndex], cache, out var isGetter, out callee);
                        if (isGetter)
                        {
                            thisValue = receiver;
                            argBase = sp;
                            argc = 0;
                            resultSlot = sp - 1;
                            callFlags = FrameFlags.None;
                            goto CallCommon;
                        }

                        sp[-1] = value;
                        continue;
                    }

                case Op.StoreProperty:
                    {
                        var nameIndex = ReadU16(ip);
                        var cacheId = ReadU16(ip + 2);
                        ip += 4;
                        var value = sp[-1];
                        var receiver = sp[-2];
                        var cache = cacheId != 0xFFFF ? block->Caches + cacheId : _uncached;
                        if (receiver.IsCell)
                        {
                            var obj = receiver.AsCell;
                            if (Cell.ShapeId(obj) == cache->ShapeId)
                            {
                                var kind = cache->Kind;
                                if (kind == InlineCacheKind.StoreSlot)
                                {
                                    var offset = cache->Offset;
                                    if (offset >= 0)
                                    {
                                        *(Value*)(obj + offset) = value;
                                    }
                                    else
                                    {
                                        ((Value*)(Cell.Field(obj, Cell.AuxOffset).AsCell + Cell.ValuesItems))[~offset] = value;
                                    }

                                    sp[-2] = value;
                                    sp--;
                                    continue;
                                }

                                if (kind == InlineCacheKind.StoreAdd && cache->Epoch == _epoch && TryAddCached(obj, cache, value))
                                {
                                    sp[-2] = value;
                                    sp--;
                                    continue;
                                }
                            }
                        }

                        _sp = sp;
                        SetPropertySlow(receiver, block->Atoms[nameIndex], value, cache, block->IsStrict || frame->ClassDepth > 0);
                        sp[-2] = value;
                        sp--;
                        continue;
                    }

                case Op.DefineDataProperty:
                    {
                        var nameIndex = ReadU16(ip);
                        var cacheId = ReadU16(ip + 2);
                        ip += 4;
                        var value = sp[-1];
                        var target = sp[-2];
                        var cache = cacheId != 0xFFFF ? block->Caches + cacheId : _uncached;
                        if (target.IsCell && Cell.ShapeId(target.AsCell) == cache->ShapeId
                            && cache->Kind == InlineCacheKind.DefineAdd && TryAddCached(target.AsCell, cache, value))
                        {
                            sp--;
                            continue;
                        }

                        _sp = sp;
                        DefineDataPropertySlow(target, block->Atoms[nameIndex], value, cache);
                        sp--;
                        continue;
                    }

                case Op.LoadComputed:
                    {
                        var key = sp[-1];
                        var target = sp[-2];
                        sp--;
                        if (Cell.Is(target, CellKind.Array) && TryIndex(key, out var index))
                        {
                            var array = target.AsCell;

                            // An index below the length is below the capacity of the elements cell.
                            if (index < *(uint*)(array + Cell.ArrayLength))
                            {
                                var element = ((Value*)(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems))[index];
                                if (!element.IsHole)
                                {
                                    sp[-1] = element;
                                    continue;
                                }
                            }
                        }

                        _sp = sp + 1;
                        sp[-1] = GetElementSlow(target, key);
                        continue;
                    }

                case Op.StoreComputed:
                    {
                        var value = sp[-1];
                        var key = sp[-2];
                        var target = sp[-3];
                        if (Cell.Is(target, CellKind.Array) && TryIndex(key, out var index)
                            && index < *(uint*)(target.AsCell + Cell.ArrayLength))
                        {
                            ((Value*)(Cell.Field(target.AsCell, Cell.ArrayElements).AsCell + Cell.ValuesItems))[index] = value;
                        }
                        else
                        {
                            _sp = sp;
                            SetElementSlow(target, key, value);
                        }

                        sp -= 2;
                        sp[-1] = value;
                        continue;
                    }

                case Op.NewObject:
                    _sp = sp;
                    *sp++ = Value.FromCell(AllocateObject(_literalShape));
                    continue;

                case Op.NewArray:
                    _sp = sp;
                    *sp++ = Value.FromCell(NewArray());
                    continue;

                case Op.ArrayAppend:
                    {
                        var target = sp[-2];
                        if (!Cell.Is(target, CellKind.Array))
                        {
                            throw new InvalidOperationException("ArrayAppend needs an array.");
                        }

                        _sp = sp;
                        ArrayAppend(target.AsCell, sp[-1]);
                        sp--;
                        continue;
                    }

                case Op.Call:
                    argc = *ip++;
                    argBase = sp - argc;
                    resultSlot = argBase - 1;
                    callee = *resultSlot;
                    thisValue = Value.Undefined;
                    callFlags = FrameFlags.None;
                    goto CallCommon;

                case Op.CallMethod:
                    argc = *ip++;
                    argBase = sp - argc;
                    callee = argBase[-1];
                    resultSlot = argBase - 2;
                    thisValue = *resultSlot;
                    callFlags = FrameFlags.None;
                    goto CallCommon;

                case Op.New:
                    argc = *ip++;
                    argBase = sp - argc;
                    resultSlot = argBase - 1;
                    callee = *resultSlot;
                    _sp = sp;

                    // The receiver is rooted by the frame that CallCommon makes; nothing allocates before that.
                    thisValue = ConstructReceiver(callee);
                    callFlags = FrameFlags.Construct;
                    goto CallCommon;

                case Op.Return:
                    result = *--sp;
                    goto ReturnCommon;

                case Op.ReturnUndefined:
                    result = Value.Undefined;
                    goto ReturnCommon;

                case Op.Jump:
                    {
                        var offset = ReadI32(ip);
                        ip += 4 + offset;
                        if (offset < 0)
                        {
                            goto BackEdge;
                        }

                        continue;
                    }

                case Op.JumpIfTrue:
                    {
                        var condition = *--sp;
                        var offset = ReadI32(ip);
                        ip += 4;
                        if (ToBoolean(condition))
                        {
                            ip += offset;
                            if (offset < 0)
                            {
                                goto BackEdge;
                            }
                        }

                        continue;
                    }

                case Op.JumpIfFalse:
                    {
                        var condition = *--sp;
                        var offset = ReadI32(ip);
                        ip += 4;
                        if (!ToBoolean(condition))
                        {
                            ip += offset;
                            if (offset < 0)
                            {
                                goto BackEdge;
                            }
                        }

                        continue;
                    }

                case Op.EnterTry:
                    {
                        var catchOffset = ReadI32(ip);
                        var finallyOffset = ReadI32(ip + 4);
                        ip += 8;
                        if (_tryTop == MaxTryRecords)
                        {
                            _sp = sp;
                            throw RangeError("Maximum call stack size exceeded");
                        }

                        var record = _tries + _tryTop++;
                        record->CatchIp = catchOffset == -1 ? null : ip + catchOffset;
                        record->FinallyIp = finallyOffset == -1 ? null : ip + finallyOffset;
                        record->StackBase = sp;
                        record->Phase = TryPhase.Body;
                        record->Pending = Completion.None;
                        record->PendingValue = Value.Undefined;
                        record->Handles = _handleTop;
                        continue;
                    }

                case Op.LeaveTry:
                    {
                        var record = OwnTryRecord(frame);
                        if (record->FinallyIp != null && record->Phase != TryPhase.Finally)
                        {
                            record->Phase = TryPhase.Finally;
                            record->Pending = Completion.Normal;
                            ip = record->FinallyIp;
                        }
                        else
                        {
                            _tryTop--;
                        }

                        continue;
                    }

                case Op.EndFinally:
                    {
                        var record = OwnTryRecord(frame);
                        var pending = record->Pending;
                        var pendingValue = record->PendingValue;
                        _tryTop--;
                        if (pending == Completion.Throw)
                        {
                            _sp = sp;
                            _pendingException = pendingValue;
                            throw new JsThrowSignal();
                        }

                        if (pending == Completion.Return)
                        {
                            result = pendingValue;
                            goto ReturnCommon;
                        }

                        continue;
                    }

                case Op.GetIterator:
                    _sp = sp;
                    sp[-1] = GetIterator(sp[-1]);
                    continue;

                case Op.ForOfStep:
                    {
                        var record = fp[ReadU16(ip)];
                        var doneOffset = ReadI32(ip + 2);
                        ip += 6;
                        if (!Cell.Is(record, CellKind.ForOfRecord))
                        {
                            throw new InvalidOperationException("ForOfStep needs a for-of record.");
                        }

                        // The engine makes the same two checks on every step.
                        var iterator = Cell.Field(record.AsCell, Cell.ForOfIterator);
                        if (!Cell.Is(iterator, CellKind.ArrayIterator)
                            || Cell.Field(record.AsCell, Cell.ForOfNext) != _intrinsics[Intrinsic.ArrayIteratorNext])
                        {
                            throw new KernelUnsupportedException("A for-of step that is not an array step is outside the kernel subset.");
                        }

                        if (StepArrayIterator(iterator.AsCell, out var element))
                        {
                            *sp++ = element;
                            continue;
                        }

                        *(long*)(record.AsCell + Cell.ForOfDone) = 1;
                        ip += doneOffset;
                        if (doneOffset < 0)
                        {
                            goto BackEdge;
                        }

                        continue;
                    }

                case Op.IteratorCloseFinally:
                    {
                        var record = *--sp;
                        var pending = OwnTryRecord(frame)->Pending;
                        if (pending != Completion.Normal)
                        {
                            _sp = sp + 1;
                            frame->Ip = ip;
                            CloseIterator(record, pending == Completion.Throw);
                        }

                        continue;
                    }

                case Op.LoadThisChecked:
                    {
                        var receiver = frame->This;
                        if (receiver.IsUninitialized)
                        {
                            _sp = sp;
                            throw ReferenceError("Must call super constructor before accessing 'this'");
                        }

                        *sp++ = receiver;
                        continue;
                    }

                case Op.BuildClass:
                    {
                        var template = (Bytecode.ClassTemplate)_chunks[block->ChunkIndex].Constants[ReadU16(ip)]!;
                        ip += 2;
                        _sp = sp;
                        *sp++ = BuildClass(frame, template);
                        continue;
                    }

                case Op.EnterClassDefinition:
                    frame->ClassDepth++;
                    continue;
                case Op.ExitClassDefinition:
                    frame->ClassDepth--;
                    continue;

                default:
                    throw new InvalidOperationException("The interpreter read an opcode outside the kernel subset.");
            }

        BackEdge:
            // Only a loop runs without a bound that the VM sets, so a
            // backward jump is where the host can stop a script.
            if ((++backEdges & AbortCheckMask) == 0)
            {
                AbortToken.ThrowIfCancellationRequested();
            }

            continue;

        CallCommon:
            {
                // The arguments are at argBase and stay on the operand stack for the whole call.
                if (!callee.IsCell)
                {
                    _sp = sp;
                    throw TypeError("The callee is not a function");
                }

                var function = callee.AsCell;
                var kind = Cell.Kind(function);
                if (kind == CellKind.Function)
                {
                    var info = *(FunctionInfo**)(function + Cell.FunctionInfo);
                    var target = info->Code;
                    if (target == null)
                    {
                        _sp = sp;
                        target = Link(info);
                    }

                    if ((callFlags & FrameFlags.Construct) == 0)
                    {
                        if ((info->Flags & FunctionFlags.ClassConstructor) != 0)
                        {
                            _sp = sp;
                            throw TypeError("Class constructor cannot be invoked without 'new'");
                        }

                        // A sloppy function sees the global object for a missing receiver.
                        if ((info->Flags & FunctionFlags.Strict) == 0 && !Cell.IsObject(thisValue))
                        {
                            thisValue = SloppyThis(thisValue);
                        }
                    }

                    var localCount = target->LocalCount;
                    var newSp = argBase + localCount;
                    if (newSp + target->MaxStack > _stackLimit || frame == _frameLimit)
                    {
                        _sp = sp;
                        throw RangeError("Maximum call stack size exceeded");
                    }

                    // Arguments are the first locals. Missing ones and the other locals start undefined.
                    for (var local = argBase + argc; local < newSp; local++)
                    {
                        *local = Value.Undefined;
                    }

                    frame->Ip = ip;
                    frame++;
                    frame->Code = target;
                    frame->Locals = argBase;
                    frame->ResultSlot = resultSlot;
                    frame->Function = function;
                    frame->This = thisValue;
                    var upvalues = Cell.Field(function, Cell.FunctionUpvalues);
                    frame->Upvalues = upvalues.IsCell ? (Value*)(upvalues.AsCell + Cell.ValuesItems) : null;
                    frame->TryBase = _tryTop;
                    frame->Flags = callFlags;
                    frame->ClassDepth = 0;
                    _frame = frame;

                    block = target;
                    constants = target->Constants;
                    ip = target->Code;
                    fp = argBase;
                    sp = newSp;
                    continue;
                }

                if (kind == CellKind.NativeFunction)
                {
                    var behavior = (NativeBehavior)(*(long*)(function + Cell.NativeBehavior));
                    if (behavior == NativeBehavior.FunctionCall)
                    {
                        // Function.prototype.call: the receiver is the function to call
                        // and the first argument is its receiver. The rest stay in place.
                        callee = thisValue;
                        if (argc == 0)
                        {
                            thisValue = Value.Undefined;
                        }
                        else
                        {
                            thisValue = *argBase;
                            argBase++;
                            argc--;
                        }

                        callFlags = FrameFlags.None;
                        goto CallCommon;
                    }

                    if ((callFlags & FrameFlags.Construct) != 0 && behavior != NativeBehavior.Constructor)
                    {
                        _sp = sp;
                        throw TypeError("The callee is not a constructor");
                    }

                    // A native reads its receiver below its first argument.
                    argBase[-1] = thisValue;
                    frame->Ip = ip;
                    Value returned;
                    if (behavior == NativeBehavior.Host)
                    {
                        // The arguments end at the operand stack top, and the
                        // frame has a free slot there for the result.
                        argBase[argc] = Value.Undefined;
                        _sp = argBase + argc + 1;
                        var handles = _handleTop;
                        var context = new CallContext(this, argBase, argc);
                        ((delegate* managed<ref CallContext, void>)(*(nint*)(function + Cell.NativeEntry)))(ref context);
                        _handleTop = handles;
                        returned = argBase[argc];
                    }
                    else
                    {
                        _sp = argBase + argc;
                        returned = ((delegate* managed<KernelVm, Value*, int, Value>)(*(nint*)(function + Cell.NativeEntry)))(this, argBase, argc);
                    }

                    *resultSlot = returned;
                    sp = resultSlot + 1;
                    continue;
                }

                _sp = sp;
                throw TypeError("The callee is not a function");
            }

        ReturnCommon:
            {
                // A finally block of this frame runs before the frame returns.
                while (_tryTop > frame->TryBase)
                {
                    var record = _tries + (_tryTop - 1);
                    if (record->FinallyIp != null && record->Phase != TryPhase.Finally)
                    {
                        record->Phase = TryPhase.Finally;
                        record->Pending = Completion.Return;
                        record->PendingValue = result;
                        sp = record->StackBase;
                        ip = record->FinallyIp;
                        goto NextInstruction;
                    }

                    _tryTop--;
                }

                var flags = frame->Flags;
                if ((flags & FrameFlags.Construct) != 0 && !Cell.IsObject(result))
                {
                    result = frame->This;
                }

                var slot = frame->ResultSlot;
                *slot = result;
                frame--;
                _frame = frame;
                if ((flags & FrameFlags.Entry) != 0)
                {
                    _sp = slot + 1;
                    return result;
                }

                block = frame->Code;
                constants = block->Constants;
                ip = frame->Ip;
                fp = frame->Locals;
                sp = slot + 1;
            }

        NextInstruction:
            ;
        }
    }

    private static void CheckBounds(CodeBlock* block, Value* fp, Value* sp, byte* ip)
    {
        var stackBase = fp + block->LocalCount;
        if (sp < stackBase || sp > stackBase + block->MaxStack || ip < block->Code || ip >= block->Code + block->CodeLength)
        {
            throw new InvalidOperationException("The interpreter left the bounds that the verifier proved.");
        }
    }

    private static InvalidOperationException NotABox() => new("A captured variable slot holds no box.");

    /// <summary>The newest try record, which the running frame must own.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TryRecord* OwnTryRecord(Frame* frame)
    {
        if (_tryTop <= frame->TryBase)
        {
            throw new InvalidOperationException("The frame has no open try block.");
        }

        return _tries + (_tryTop - 1);
    }

    /// <summary>Adds a property along a cached transition when the slot has
    /// room. The cached shape matched, so the next shape and the offset are
    /// those of this object's kind and inline capacity.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAddCached(byte* obj, InlineCache* cache, Value value)
    {
        var offset = cache->Offset;
        if (offset >= 0)
        {
            *(Value*)(obj + offset) = value;
        }
        else
        {
            var aux = Cell.Field(obj, Cell.AuxOffset);
            if (!aux.IsCell || ~offset >= ValuesCapacity(aux.AsCell))
            {
                return false;
            }

            ((Value*)(aux.AsCell + Cell.ValuesItems))[~offset] = value;
        }

        *(uint*)(obj + Cell.ShapeIdOffset) = cache->NextShapeId;
        if ((obj[Cell.FlagsOffset] & Cell.PrototypeFlag) != 0)
        {
            BumpEpoch();
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ToNumber(Value value) => value.IsNumber ? value.AsNumber : ToNumberSlow(value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double ToNumberSlow(Value value)
    {
        if (value.IsNumber)
        {
            return value.AsNumber;
        }

        return value.Bits switch
        {
            Value.UndefinedBits => double.NaN,
            Value.NullBits or Value.FalseBits => 0,
            Value.TrueBits => 1,
            _ => throw new KernelUnsupportedException("A number conversion of a string or an object is outside the kernel subset."),
        };
    }

    /// <summary>ToInt32. An int32 passes through; a double converts through
    /// int64, whose low 32 bits are the result unless the conversion saturated.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ToInt32(Value value)
    {
        if (value.IsInt32)
        {
            return value.AsInt32;
        }

        if (value.IsNumber)
        {
            var wide = (long)value.AsDouble;
            if (wide != long.MinValue && wide != long.MaxValue)
            {
                return (int)wide;
            }
        }

        return ToInt32Slow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ToInt32Slow(Value value)
    {
        var number = ToNumberSlow(value);
        if (!double.IsFinite(number))
        {
            return 0;
        }

        var modulo = Math.IEEERemainder(Math.Truncate(number), 4294967296.0);
        return (int)(long)modulo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ToBoolean(Value value)
    {
        if (value.IsBoolean)
        {
            return value.Bits == Value.TrueBits;
        }

        if (value.IsInt32)
        {
            return value.AsInt32 != 0;
        }

        if (value.IsNumber)
        {
            var number = value.AsDouble;
            return number != 0 && !double.IsNaN(number);
        }

        return ToBooleanSlow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ToBooleanSlow(Value value) =>
        value.IsCell && (Cell.Kind(value.AsCell) != CellKind.String || *(long*)(value.AsCell + Cell.StringLength) != 0);

    private static bool StrictEquals(Value left, Value right)
    {
        if (left.Bits == right.Bits)
        {
            // The same bits are the same value, except a NaN, which is a double.
            return !left.IsNumber || left.IsInt32 || !double.IsNaN(left.AsDouble);
        }

        if (left.IsNumber && right.IsNumber)
        {
            return left.AsNumber == right.AsNumber;
        }

        if (Cell.Is(left, CellKind.String) && Cell.Is(right, CellKind.String))
        {
            var leftLength = (int)*(long*)(left.AsCell + Cell.StringLength);
            var rightLength = (int)*(long*)(right.AsCell + Cell.StringLength);
            return new ReadOnlySpan<char>(left.AsCell + Cell.StringChars, leftLength)
                .SequenceEqual(new ReadOnlySpan<char>(right.AsCell + Cell.StringChars, rightLength));
        }

        return false;
    }

    private Value SloppyThis(Value receiver)
    {
        if (receiver.IsNullish)
        {
            return Value.FromCell(_global);
        }

        throw new KernelUnsupportedException("A primitive receiver of a sloppy function is outside the kernel subset.");
    }

    /// <summary>
    /// True when a frame of this entry has a catch or finally block for the
    /// value in flight. It runs as an exception filter, while the frames of
    /// nested entries are still on the stack, so it changes nothing. A nested
    /// entry that cannot handle the value then lets it pass without a
    /// rethrow, and a throw at any depth of C# recursion unwinds once.
    /// </summary>
    private bool HasHandler(Frame* entry)
    {
        // The try records of this entry end where those of the next entry start.
        var end = _tryTop;
        for (var frame = entry + 1; frame <= _frame; frame++)
        {
            if ((frame->Flags & FrameFlags.Entry) != 0)
            {
                end = frame->TryBase;
                break;
            }
        }

        for (var i = end - 1; i >= entry->TryBase; i--)
        {
            var record = _tries + i;
            if ((record->Phase == TryPhase.Body && record->CatchIp != null)
                || (record->FinallyIp != null && record->Phase != TryPhase.Finally))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the handler for the thrown value in flight, from the current
    /// frame down to <paramref name="entry"/>. On true the current frame and
    /// its saved position are the handler's. On false the frames from
    /// <paramref name="entry"/> up are gone and the value is still in flight.
    /// </summary>
    private bool Unwind(Frame* entry)
    {
        while (true)
        {
            var frame = _frame;
            while (_tryTop > frame->TryBase)
            {
                var record = _tries + (_tryTop - 1);
                if (record->Phase == TryPhase.Body && record->CatchIp != null)
                {
                    record->Phase = TryPhase.Catch;
                    *record->StackBase = _pendingException;
                    _pendingException = Value.Undefined;
                    _handleTop = record->Handles;
                    _sp = record->StackBase + 1;
                    frame->Ip = record->CatchIp;
                    return true;
                }

                if (record->FinallyIp != null && record->Phase != TryPhase.Finally)
                {
                    record->Phase = TryPhase.Finally;
                    record->Pending = Completion.Throw;
                    record->PendingValue = _pendingException;
                    _pendingException = Value.Undefined;
                    _handleTop = record->Handles;
                    _sp = record->StackBase;
                    frame->Ip = record->FinallyIp;
                    return true;
                }

                _tryTop--;
            }

            _frame = frame - 1;
            if (frame == entry)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Starts an entry frame for a code block and runs it to its return. The
    /// arguments are copied to the VM stack before anything can allocate. The
    /// result is rooted only until the caller's next allocation.
    /// </summary>
    private Value Enter(CodeBlock* block, byte* function, Value thisValue, Value* args, int argc, FrameFlags flags)
    {
        ThrowIfCollecting();
        EnsureNativeStack();
        var savedSp = _sp;
        var savedTry = _tryTop;
        var savedFrame = _frame;
        var savedHandles = _handleTop;
        var resultSlot = savedSp;
        var locals = resultSlot + 1;
        var localCount = block->LocalCount;
        if (locals + localCount + block->MaxStack > _stackLimit || savedFrame == _frameLimit)
        {
            throw RangeError("Maximum call stack size exceeded");
        }

        *resultSlot = Value.Undefined;
        for (var i = 0; i < localCount; i++)
        {
            locals[i] = i < argc ? args[i] : Value.Undefined;
        }

        var entry = savedFrame + 1;
        entry->Code = block;
        entry->Ip = block->Code;
        entry->Locals = locals;
        entry->ResultSlot = resultSlot;
        entry->Function = function;
        entry->This = thisValue;
        var upvalues = function != null ? Cell.Field(function, Cell.FunctionUpvalues) : Value.Undefined;
        entry->Upvalues = upvalues.IsCell ? (Value*)(upvalues.AsCell + Cell.ValuesItems) : null;
        entry->TryBase = savedTry;
        entry->Flags = flags | FrameFlags.Entry;
        entry->ClassDepth = 0;
        _frame = entry;
        _sp = locals + localCount;
        try
        {
            while (true)
            {
                try
                {
                    return _stress ? Execute<CheckedMode>() : Execute<FastMode>();
                }
                catch (JsThrowSignal) when (HasHandler(entry))
                {
                    // The nested entries above this one have restored their
                    // state, so the frames of this entry are current again.
                    if (!Unwind(entry))
                    {
                        throw new InvalidOperationException("The handler of a thrown value is gone.");
                    }
                }
            }
        }
        finally
        {
            _frame = savedFrame;
            _sp = savedSp;
            _tryTop = savedTry;
            _handleTop = savedHandles;
        }
    }

    /// <summary>
    /// A getter, a setter or a host function re-enters the interpreter on the
    /// C# stack. A script controls how deep that goes, so the depth ends in a
    /// RangeError before the C# stack does.
    /// </summary>
    private void EnsureNativeStack()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw RangeError("Maximum call stack size exceeded");
        }
    }

    /// <summary>Calls a function value from C# code. The arguments may be in
    /// C# memory; they are copied to the VM stack first.</summary>
    internal Value CallFunction(Value callee, Value thisValue, Value* args, int argc)
    {
        while (Cell.Is(callee, CellKind.NativeFunction)
            && (NativeBehavior)(*(long*)(callee.AsCell + Cell.NativeBehavior)) == NativeBehavior.FunctionCall)
        {
            callee = thisValue;
            thisValue = argc > 0 ? args[0] : Value.Undefined;
            if (argc > 0)
            {
                args++;
                argc--;
            }
        }

        if (Cell.Is(callee, CellKind.Function))
        {
            var function = callee.AsCell;
            var info = *(FunctionInfo**)(function + Cell.FunctionInfo);

            // The callee is not rooted while its code is linked, so keep it in a handle.
            var mark = _handleTop;
            Protect(callee);
            Protect(thisValue);
            var block = info->Code != null ? info->Code : Link(info);
            _handleTop = mark;
            if ((info->Flags & FunctionFlags.ClassConstructor) != 0)
            {
                throw TypeError("Class constructor cannot be invoked without 'new'");
            }

            if ((info->Flags & FunctionFlags.Strict) == 0 && !Cell.IsObject(thisValue))
            {
                thisValue = SloppyThis(thisValue);
            }

            return Enter(block, function, thisValue, args, argc, FrameFlags.None);
        }

        if (Cell.Is(callee, CellKind.NativeFunction))
        {
            // Lay out the receiver, the arguments and a result slot on the VM
            // stack, where a native expects them.
            ThrowIfCollecting();
            EnsureNativeStack();
            var savedSp = _sp;
            var savedHandles = _handleTop;
            if (savedSp + argc + 2 > _stackLimit)
            {
                throw RangeError("Maximum call stack size exceeded");
            }

            *savedSp = thisValue;
            for (var i = 0; i < argc; i++)
            {
                savedSp[i + 1] = args[i];
            }

            savedSp[argc + 1] = Value.Undefined;
            _sp = savedSp + argc + 2;
            try
            {
                var native = callee.AsCell;
                if ((NativeBehavior)(*(long*)(native + Cell.NativeBehavior)) == NativeBehavior.Host)
                {
                    var context = new CallContext(this, savedSp + 1, argc);
                    ((delegate* managed<ref CallContext, void>)(*(nint*)(native + Cell.NativeEntry)))(ref context);
                    return savedSp[argc + 1];
                }

                return ((delegate* managed<KernelVm, Value*, int, Value>)(*(nint*)(native + Cell.NativeEntry)))(this, savedSp + 1, argc);
            }
            finally
            {
                _sp = savedSp;
                _handleTop = savedHandles;
            }
        }

        throw TypeError("The callee is not a function");
    }
}
