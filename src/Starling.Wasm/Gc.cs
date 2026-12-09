// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Wasm;

sealed partial class Exec
{
    static long nextGcId = 1;

    void GcOp(Frame frame, Instr ins)
    {
        switch (ins.A)
        {
            case 0: StructNew(frame, ins.B, useDefault: false); return;
            case 1: StructNew(frame, ins.B, useDefault: true); return;
            case 2 or 3 or 4: StructGet(frame, ins.B, ins.D, ins.A); return;
            case 5: StructSet(frame, ins.B, ins.D); return;
            case 6: ArrayNew(frame, ins.B, useDefault: false); return;
            case 7: ArrayNew(frame, ins.B, useDefault: true); return;
            case 8: ArrayFixed(frame, ins.B, (int)ins.Imm); return;
            case 9: ArrayFromData(frame, ins.B, ins.D); return;
            case 10: ArrayFromElem(frame, ins.B, ins.D); return;
            case 11 or 12 or 13: ArrayGet(frame, ins.B, ins.A); return;
            case 14: ArraySet(frame, ins.B); return;
            case 15: ArrayLen(); return;
            case 16: ArrayFill(frame, ins.B); return;
            case 17: ArrayCopy(frame, ins.B, ins.D); return;
            case 18: ArrayInitData(frame, ins.B, ins.D); return;
            case 19: ArrayInitElem(frame, ins.B, ins.D); return;
            case 20 or 21:
                Push(Casts(frame.Inst, PopSlot(), HeapOf(ins)) ? 1u : 0u);
                return;
            case 22 or 23:
                var cast = PopSlot();
                if (!Casts(frame.Inst, cast, HeapOf(ins)))
                {
                    Trap(TrapCode.CastFailure);
                    return;
                }
                PushSlot(cast);
                return;
            case 26: Convert(internalize: true); return;
            case 27: Convert(internalize: false); return;
            case 28:
                PushSlot(new Slot { Ref = new I31Obj((int)(PopU32() & 0x7FFF_FFFF)) });
                return;
            case 29 or 30:
                I31Get(ins.A == 29);
                return;
        }
    }

    void CastBranch(Frame frame, Instr ins)
    {
        bool fail = (ins.Imm & (1UL << 62)) != 0;
        var slot = PopSlot();
        bool hit = Casts(frame.Inst, slot, Unpack(ins.ImmHi));
        PushSlot(slot);
        if (hit != fail)
        {
            Branch(frame, ins.A, ins.B, ins.D);
        }
    }

    void StructNew(Frame frame, int typeIndex, bool useDefault)
    {
        var type = frame.Inst.Module.Types[typeIndex];
        var fields = new Slot[type.Fields.Length];
        if (useDefault)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i] = DefaultOf(frame, type.Fields[i]);
            }
        }
        else
        {
            for (int i = fields.Length - 1; i >= 0; i--)
            {
                fields[i] = StoreField(PopSlot(), type.Fields[i].Pack);
            }
        }
        PushSlot(new Slot { Ref = Allocate(new StructObj(typeIndex, frame.Inst.Module.Types, fields)) });
    }

    void StructGet(Frame frame, int typeIndex, int field, int opcode)
    {
        var slot = PopSlot();
        if (slot.Ref is not StructObj obj)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        var stored = obj.Fields[field];
        int pack = frame.Inst.Module.Types[typeIndex].Fields[field].Pack;
        if (pack == 0)
        {
            PushSlot(stored);
        }
        else
        {
            Push(Extend(stored.Lo, pack, opcode == 3));
        }
    }

    void StructSet(Frame frame, int typeIndex, int field)
    {
        var value = PopSlot();
        var slot = PopSlot();
        if (slot.Ref is not StructObj obj)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        obj.Fields[field] = StoreField(value, frame.Inst.Module.Types[typeIndex].Fields[field].Pack);
    }

    void ArrayNew(Frame frame, int typeIndex, bool useDefault)
    {
        uint count = PopU32();
        var field = frame.Inst.Module.Types[typeIndex].Fields[0];
        var fill = useDefault ? DefaultOf(frame, field) : StoreField(PopSlot(), field.Pack);
        PushSlot(new Slot { Ref = Allocate(MakeArray(frame, typeIndex, count, fill)) });
    }

    void ArrayFixed(Frame frame, int typeIndex, int count)
    {
        var field = frame.Inst.Module.Types[typeIndex].Fields[0];
        var items = new Slot[count];
        for (int i = count - 1; i >= 0; i--)
        {
            items[i] = StoreField(PopSlot(), field.Pack);
        }

        var array = new ArrayObj(typeIndex, frame.Inst.Module.Types, items);
        PushSlot(new Slot { Ref = Allocate(array) });
    }

    void ArrayFromData(Frame frame, int typeIndex, int dataIndex)
    {
        uint count = PopU32();
        uint offset = PopU32();
        var field = frame.Inst.Module.Types[typeIndex].Fields[0];
        int size = StorageSize(field);
        var data = frame.Inst.DataSegs[dataIndex];
        if (!FitsBytes(offset, (ulong)count * (ulong)size, data.Length))
        {
            Trap(TrapCode.MemoryBounds);
            return;
        }
        var items = new Slot[(int)count];
        for (uint n = 0; n < count; n++)
        {
            items[n] = LoadStorage(data, (int)(offset + n * (uint)size), field);
        }

        PushSlot(new Slot { Ref = Allocate(new ArrayObj(typeIndex, frame.Inst.Module.Types, items)) });
    }

    void ArrayFromElem(Frame frame, int typeIndex, int elemIndex)
    {
        uint count = PopU32();
        uint offset = PopU32();
        var items = frame.Inst.ElemSegs[elemIndex];
        if (ArrayOob(items.Length, offset, count))
        {
            Trap(TrapCode.TableBounds);
            return;
        }
        var copy = new Slot[(int)count];
        for (uint n = 0; n < count; n++)
        {
            copy[n] = items[offset + n];
        }

        PushSlot(new Slot { Ref = Allocate(new ArrayObj(typeIndex, frame.Inst.Module.Types, copy)) });
    }

    void ArrayGet(Frame frame, int typeIndex, int opcode)
    {
        uint index = PopU32();
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        if (ArrayOob(array.Items.Length, index, 1))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        var stored = array.Items[index];
        int pack = frame.Inst.Module.Types[typeIndex].Fields[0].Pack;
        if (pack == 0)
        {
            PushSlot(stored);
        }
        else
        {
            Push(Extend(stored.Lo, pack, opcode == 12));
        }
    }

    void ArraySet(Frame frame, int typeIndex)
    {
        var value = PopSlot();
        uint index = PopU32();
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        if (ArrayOob(array.Items.Length, index, 1))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        array.Items[index] = StoreField(value, frame.Inst.Module.Types[typeIndex].Fields[0].Pack);
    }

    void ArrayLen()
    {
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        Push((uint)array.Items.Length);
    }

    void ArrayFill(Frame frame, int typeIndex)
    {
        uint count = PopU32();
        var value = PopSlot();
        uint index = PopU32();
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        if (ArrayOob(array.Items.Length, index, count))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        var stored = StoreField(value, frame.Inst.Module.Types[typeIndex].Fields[0].Pack);
        for (uint n = 0; n < count; n++)
        {
            array.Items[index + n] = stored;
        }
    }

    void ArrayCopy(Frame frame, int destType, int srcType)
    {
        _ = destType;
        uint count = PopU32();
        uint srcIndex = PopU32();
        var srcSlot = PopSlot();
        uint destIndex = PopU32();
        var destSlot = PopSlot();
        if (srcSlot.Ref is not ArrayObj src || destSlot.Ref is not ArrayObj dest)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        if (ArrayOob(src.Items.Length, srcIndex, count) || ArrayOob(dest.Items.Length, destIndex, count))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        int pack = frame.Inst.Module.Types[srcType].Fields[0].Pack;
        if (count == 0)
        {
            return;
        }

        var saved = new Slot[(int)count];
        for (uint n = 0; n < count; n++)
        {
            saved[n] = StoreField(src.Items[srcIndex + n], pack);
        }

        for (uint n = 0; n < count; n++)
        {
            dest.Items[destIndex + n] = saved[n];
        }
    }

    void ArrayInitData(Frame frame, int typeIndex, int dataIndex)
    {
        uint count = PopU32();
        uint offset = PopU32();
        uint index = PopU32();
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        var field = frame.Inst.Module.Types[typeIndex].Fields[0];
        int size = StorageSize(field);
        var data = frame.Inst.DataSegs[dataIndex];
        if (ArrayOob(array.Items.Length, index, count))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        if (!FitsBytes(offset, (ulong)count * (ulong)size, data.Length))
        {
            Trap(TrapCode.MemoryBounds);
            return;
        }
        for (uint n = 0; n < count; n++)
        {
            array.Items[index + n] = LoadStorage(data, (int)(offset + n * (uint)size), field);
        }
    }

    void ArrayInitElem(Frame frame, int typeIndex, int elemIndex)
    {
        _ = typeIndex;
        uint count = PopU32();
        uint offset = PopU32();
        uint index = PopU32();
        var slot = PopSlot();
        if (slot.Ref is not ArrayObj array)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        var elems = frame.Inst.ElemSegs[elemIndex];
        if (ArrayOob(array.Items.Length, index, count))
        {
            Trap(TrapCode.ArrayBounds);
            return;
        }
        if (ArrayOob(elems.Length, offset, count))
        {
            Trap(TrapCode.TableBounds);
            return;
        }
        for (uint n = 0; n < count; n++)
        {
            array.Items[index + n] = elems[offset + n];
        }
    }

    void Convert(bool internalize)
    {
        var slot = PopSlot();
        if (slot.Ref is null)
        {
            PushSlot(new Slot { NullHeap = internalize ? HeapKind.None : HeapKind.NoExtern });
            return;
        }
        if (internalize)
        {
            switch (slot.Ref)
            {
                case ExternWrap wrap:
                    PushSlot(Unwrap(wrap));
                    return;
                case ExternId ext:
                    PushSlot(new Slot { Lo = ext.Id, Ref = new AnyHost(ext.Id) });
                    return;
                default:
                    PushSlot(slot);
                    return;
            }
        }
        if (slot.Ref is AnyHost host)
        {
            PushSlot(new Slot { Lo = host.Id, Ref = new ExternId(host.Id) });
            return;
        }
        ulong id = slot.Ref is ExternId already ? already.Id : 0;
        PushSlot(new Slot { Lo = id, Ref = new ExternWrap(slot.Ref, id) });
    }

    void I31Get(bool signed)
    {
        var slot = PopSlot();
        if (slot.Ref is not I31Obj i31)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        int value = i31.Value;
        if (signed)
        {
            value = unchecked((value << 1) >> 1);
        }

        Push(unchecked((uint)value));
    }

    static Slot Unwrap(ExternWrap wrap) => wrap.Inner switch
    {
        ExternId ext => new Slot { Lo = ext.Id, Ref = ext },
        AnyHost host => new Slot { Lo = host.Id, Ref = new ExternId(host.Id) },
        I31Obj or StructObj or ArrayObj or FuncObj => new Slot { Ref = wrap.Inner },
        _ => new Slot { Ref = wrap.Inner },
    };

    ArrayObj MakeArray(Frame frame, int typeIndex, uint count, Slot fill)
    {
        if (count > 1_000_000)
        {
            throw new ExhaustionException();
        }

        var items = new Slot[(int)count];
        if (fill.Lo != 0 || fill.Hi != 0 || fill.Ref is not null || fill.NullHeap != 0)
        {
            for (uint n = 0; n < count; n++)
            {
                items[n] = fill;
            }
        }

        return new ArrayObj(typeIndex, frame.Inst.Module.Types, items);
    }

    static Slot DefaultOf(Frame frame, FieldType field)
    {
        if (!field.Type.IsRef)
        {
            return default;
        }

        return new Slot { NullHeap = WasmTypes.NullBottom(frame.Inst.Module.Types, field.Type) };
    }

    static Slot StoreField(Slot value, int pack)
    {
        if (pack == 8)
        {
            value.Lo &= 0xFF;
        }
        else if (pack == 16)
        {
            value.Lo &= 0xFFFF;
        }

        return value;
    }

    static ulong Extend(ulong value, int pack, bool signed)
    {
        if (pack == 8)
        {
            return signed ? unchecked((uint)(sbyte)(byte)value) : (byte)value;
        }

        return signed ? unchecked((uint)(short)(ushort)value) : (ushort)value;
    }

    static int StorageSize(FieldType field) => field.Pack switch
    {
        8 => 1,
        16 => 2,
        _ => field.Type.Kind switch
        {
            StackType.I64 or StackType.F64 => 8,
            StackType.V128 => 16,
            _ => 4,
        },
    };

    static Slot LoadStorage(byte[] data, int address, FieldType field)
    {
        if (field.Pack == 8)
        {
            return new Slot(data[address]);
        }

        if (field.Pack == 16)
        {
            return new Slot(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(address)));
        }

        if (field.Type.Kind == StackType.V128)
        {
            return new Slot
            {
                Lo = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(address)),
                Hi = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(address + 8)),
            };
        }

        if (field.Type.Kind is StackType.I64 or StackType.F64)
        {
            return new Slot(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(address)));
        }

        return new Slot(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(address)));
    }

    static bool Casts(WasmInstance inst, Slot slot, RType target)
    {
        if (slot.Ref is null)
        {
            return WasmTypes.RefTest([], new RType { Nullable = true, Heap = slot.NullHeap }, inst.Module.Types, target);
        }

        if (slot.Ref is AnyHost)
        {
            return target.Heap == HeapKind.Any;
        }

        if (slot.Ref is ExternWrap or ExternId)
        {
            return WasmTypes.RefTest([], new RType { Heap = HeapKind.Extern }, inst.Module.Types, target);
        }

        if (slot.Ref is I31Obj)
        {
            return WasmTypes.RefTest([], new RType { Heap = HeapKind.I31 }, inst.Module.Types, target);
        }

        if (slot.Ref is FuncObj func)
        {
            return WasmTypes.RefTest(func.Instance.Module.Types,
                new RType { Heap = HeapKind.Def, Index = func.TypeIndex }, inst.Module.Types, target);
        }

        if (slot.Ref is StructObj structure)
        {
            return WasmTypes.RefTest(structure.Types,
                new RType { Heap = HeapKind.Def, Index = structure.TypeIndex }, inst.Module.Types, target);
        }

        if (slot.Ref is ArrayObj array)
        {
            return WasmTypes.RefTest(array.Types,
                new RType { Heap = HeapKind.Def, Index = array.TypeIndex }, inst.Module.Types, target);
        }

        return false;
    }

    static RType HeapOf(Instr ins) => new()
    {
        Heap = (HeapKind)ins.B,
        Index = ins.D,
        Nullable = ins.A is 21 or 23,
    };

    static RType Unpack(ulong bits) => new()
    {
        Index = unchecked((int)(uint)bits),
        Heap = (HeapKind)((bits >> 32) & 0xFF),
        Nullable = (bits & (1UL << 40)) != 0,
    };

    static bool ArrayOob(int length, uint index, uint count)
    {
        ulong end = (ulong)index + count;
        return end < index || end > (uint)length;
    }

    static bool FitsBytes(uint offset, ulong bytes, int space) =>
        bytes <= (ulong)space && offset <= (ulong)space - bytes;

    static StructObj Allocate(StructObj obj)
    {
        obj.Id = (ulong)Interlocked.Increment(ref nextGcId);
        return obj;
    }

    static ArrayObj Allocate(ArrayObj obj)
    {
        obj.Id = (ulong)Interlocked.Increment(ref nextGcId);
        return obj;
    }
}
