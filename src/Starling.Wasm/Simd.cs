// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;

namespace Starling.Wasm;

sealed partial class Exec
{
    // Lane 0 is the least significant end of the v128. Lo holds the first eight
    // bytes and Hi the next eight. The top-of-stack operand is the right-hand side.
    void Simd(Frame frame, Instr ins)
    {
        switch (ins.A)
        {
            case 0x00: LoadCopy(frame, ins, 16); return;
            case >= 0x01 and <= 0x06: LoadWiden(frame, ins, ins.A); return;
            case >= 0x07 and <= 0x0A: LoadSplat(frame, ins, 1 << (ins.A - 0x07)); return;
            case 0x0B: StoreCopy(frame, ins); return;
            case 0x0C: PushV(ins.Imm, ins.ImmHi); return;
            case 0x0D: Shuffle(ins); return;
            case 0x0E: Swizzle(); return;
            case >= 0x0F and <= 0x14: Splat(ins.A); return;
            case >= 0x15 and <= 0x22: LaneAccess(ins.A, ins.B); return;
            case >= 0x23 and <= 0x40: CmpInt(ins.A); return;
            case >= 0x41 and <= 0x4C: CmpFloat(ins.A); return;
            case >= 0x4D and <= 0x52: Bitwise(ins.A); return;
            case 0x53: AnyTrue(); return;
            case >= 0x54 and <= 0x57: LoadLane(frame, ins, 1 << (ins.A - 0x54)); return;
            case >= 0x58 and <= 0x5B: StoreLane(frame, ins, 1 << (ins.A - 0x58)); return;
            case 0x5C or 0x5D: LoadZero(frame, ins, ins.A == 0x5C ? 4 : 8); return;
            case 0x5E: DemoteZero(); return;
            case 0x5F: PromoteLow(); return;
            case 0x60 or 0x61: AbsNeg(1, ins.A == 0x61); return;
            case 0x62: Popcnt(); return;
            case 0x63: AllTrue(1); return;
            case 0x64: Bitmask(1); return;
            case 0x65 or 0x66: Narrow(2, ins.A == 0x66); return;
            case >= 0x67 and <= 0x6A: RoundLanes(4, ins.A - 0x67); return;
            case >= 0x6B and <= 0x6D: Shift(1, ins.A - 0x6B); return;
            case 0x6E or 0x71: IntAdd(1, ins.A == 0x71); return;
            case 0x6F or 0x70: Sat(1, sub: false, unsigned: ins.A == 0x70); return;
            case 0x72 or 0x73: Sat(1, sub: true, unsigned: ins.A == 0x73); return;
            case 0x74: RoundLanes(8, 0); return;
            case 0x75: RoundLanes(8, 1); return;
            case >= 0x76 and <= 0x79: MinMax(1, ins.A - 0x76); return;
            case 0x7A: RoundLanes(8, 2); return;
            case 0x7B: Avgr(1); return;
            case >= 0x7C and <= 0x7F: Pairwise(ins.A <= 0x7D ? 1 : 2, (ins.A & 1) == 0); return;
            case 0x80 or 0x81: AbsNeg(2, ins.A == 0x81); return;
            case 0x82: Q15(); return;
            case 0x83: AllTrue(2); return;
            case 0x84: Bitmask(2); return;
            case 0x85 or 0x86: Narrow(4, ins.A == 0x86); return;
            case >= 0x87 and <= 0x8A: Extend(1, ins.A - 0x87); return;
            case >= 0x8B and <= 0x8D: Shift(2, ins.A - 0x8B); return;
            case 0x8E or 0x91: IntAdd(2, ins.A == 0x91); return;
            case 0x8F or 0x90: Sat(2, sub: false, unsigned: ins.A == 0x90); return;
            case 0x92 or 0x93: Sat(2, sub: true, unsigned: ins.A == 0x93); return;
            case 0x94: RoundLanes(8, 3); return;
            case 0x95: IntMul(2); return;
            case >= 0x96 and <= 0x99: MinMax(2, ins.A - 0x96); return;
            case 0x9B: Avgr(2); return;
            case >= 0x9C and <= 0x9F: ExtMul(1, ins.A - 0x9C); return;
            case 0xA0 or 0xA1: AbsNeg(4, ins.A == 0xA1); return;
            case 0xA3: AllTrue(4); return;
            case 0xA4: Bitmask(4); return;
            case >= 0xA7 and <= 0xAA: Extend(2, ins.A - 0xA7); return;
            case >= 0xAB and <= 0xAD: Shift(4, ins.A - 0xAB); return;
            case 0xAE or 0xB1: IntAdd(4, ins.A == 0xB1); return;
            case 0xB5: IntMul(4); return;
            case >= 0xB6 and <= 0xB9: MinMax(4, ins.A - 0xB6); return;
            case 0xBA: Dot(); return;
            case >= 0xBC and <= 0xBF: ExtMul(2, ins.A - 0xBC); return;
            case 0xC0 or 0xC1: AbsNeg(8, ins.A == 0xC1); return;
            case 0xC3: AllTrue(8); return;
            case 0xC4: Bitmask(8); return;
            case >= 0xC7 and <= 0xCA: Extend(4, ins.A - 0xC7); return;
            case >= 0xCB and <= 0xCD: Shift(8, ins.A - 0xCB); return;
            case 0xCE or 0xD1: IntAdd(8, ins.A == 0xD1); return;
            case 0xD5: IntMul(8); return;
            case >= 0xD6 and <= 0xDB: CmpLanes(8, I64Pred(ins.A)); return;
            case >= 0xDC and <= 0xDF: ExtMul(4, ins.A - 0xDC); return;
            case 0xE0: FloatSign(4, neg: false); return;
            case 0xE1: FloatSign(4, neg: true); return;
            case 0xE3: FloatSqrt(4); return;
            case >= 0xE4 and <= 0xEB: FloatBin(4, ins.A - 0xE4); return;
            case 0xEC: FloatSign(8, neg: false); return;
            case 0xED: FloatSign(8, neg: true); return;
            case 0xEF: FloatSqrt(8); return;
            case >= 0xF0 and <= 0xF7: FloatBin(8, ins.A - 0xF0); return;
            case 0xF8 or 0xF9: TruncSatF32(ins.A == 0xF9); return;
            case 0xFA or 0xFB: ConvertF32(ins.A == 0xFB); return;
            case 0xFC or 0xFD: TruncSatF64Zero(ins.A == 0xFD); return;
            case 0xFE or 0xFF: ConvertLowF64(ins.A == 0xFF); return;
            case >= 0x100 and <= 0x113: Relaxed(ins.A); return;
            default: Trap(TrapCode.Unreachable); return;
        }
    }

    void Relaxed(int op)
    {
        switch (op)
        {
            case 0x100: Swizzle(); return;
            case 0x101: TruncSatF32(false); return;
            case 0x102: TruncSatF32(true); return;
            case 0x103: TruncSatF64Zero(false); return;
            case 0x104: TruncSatF64Zero(true); return;
            case 0x105: Madd(4, false); return;
            case 0x106: Madd(4, true); return;
            case 0x107: Madd(8, false); return;
            case 0x108: Madd(8, true); return;
            case >= 0x109 and <= 0x10C: Bitwise(0x52); return;
            case 0x10D: FloatBin(4, 4); return;
            case 0x10E: FloatBin(4, 5); return;
            case 0x10F: FloatBin(8, 4); return;
            case 0x110: FloatBin(8, 5); return;
            case 0x111: Q15(); return;
            case 0x112: DotI8(); return;
            default: DotI8Add(); return;
        }
    }

    void Madd(int size, bool negate)
    {
        Span<byte> c = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopBytes(c);
        PopBytes(b);
        PopBytes(a);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            if (size == 4)
            {
                float av = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(a, i, 4));
                float bv = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(b, i, 4));
                float cv = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(c, i, 4));
                float value = negate ? -(av * bv) + cv : av * bv + cv;
                WriteLane(dst, i, 4, float.IsNaN(value) ? CanonF32 : BitConverter.SingleToUInt32Bits(value));
            }
            else
            {
                double av = BitConverter.UInt64BitsToDouble(ReadUnsigned(a, i, 8));
                double bv = BitConverter.UInt64BitsToDouble(ReadUnsigned(b, i, 8));
                double cv = BitConverter.UInt64BitsToDouble(ReadUnsigned(c, i, 8));
                double value = negate ? -(av * bv) + cv : av * bv + cv;
                WriteLane(dst, i, 8, double.IsNaN(value) ? CanonF64 : BitConverter.DoubleToUInt64Bits(value));
            }
        }
        PushBytes(dst);
    }

    void DotI8()
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 8; i++)
        {
            int sum = (int)(ReadSigned(a, i * 2, 1) * ReadSigned(b, i * 2, 1)
                + ReadSigned(a, i * 2 + 1, 1) * ReadSigned(b, i * 2 + 1, 1));
            WriteLane(dst, i, 2, unchecked((ushort)sum));
        }
        PushBytes(dst);
    }

    void DotI8Add()
    {
        Span<byte> c = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopBytes(c);
        PopBytes(b);
        PopBytes(a);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            int sum = (int)ReadUnsigned(c, i, 4);
            for (int k = 0; k < 4; k++)
            {
                sum += (int)(ReadSigned(a, i * 4 + k, 1) * ReadSigned(b, i * 4 + k, 1));
            }

            WriteLane(dst, i, 4, unchecked((uint)sum));
        }
        PushBytes(dst);
    }

    void LoadCopy(Frame frame, Instr ins, int size)
    {
        int addr = MemAddress(frame, ins.D, ins.Imm, size);
        PushBytes(frame.Inst.Memories[ins.D].Data.AsSpan(addr, size));
    }

    void LoadWiden(Frame frame, Instr ins, int op)
    {
        int srcSize = 1 << ((op - 1) / 2);
        bool signed = (op & 1) == 1;
        int lanes = 8 / srcSize;
        int addr = MemAddress(frame, ins.D, ins.Imm, 8);
        var src = frame.Inst.Memories[ins.D].Data.AsSpan(addr, 8);
        Span<byte> dst = stackalloc byte[16];
        int dstSize = srcSize * 2;
        for (int i = 0; i < lanes; i++)
        {
            ulong value = signed
                ? (ulong)ReadSigned(src, i, srcSize)
                : ReadUnsigned(src, i, srcSize);
            WriteLane(dst, i, dstSize, value);
        }
        PushBytes(dst);
    }

    void LoadSplat(Frame frame, Instr ins, int size)
    {
        int addr = MemAddress(frame, ins.D, ins.Imm, size);
        var src = frame.Inst.Memories[ins.D].Data.AsSpan(addr, size);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 16; i += size)
        {
            src.CopyTo(dst.Slice(i, size));
        }

        PushBytes(dst);
    }

    void LoadZero(Frame frame, Instr ins, int size)
    {
        int addr = MemAddress(frame, ins.D, ins.Imm, size);
        Span<byte> dst = stackalloc byte[16];
        dst.Clear();
        frame.Inst.Memories[ins.D].Data.AsSpan(addr, size).CopyTo(dst);
        PushBytes(dst);
    }

    void LoadLane(Frame frame, Instr ins, int size)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        int addr = MemAddress(frame, ins.D, ins.Imm, size);
        frame.Inst.Memories[ins.D].Data.AsSpan(addr, size).CopyTo(raw.Slice(ins.B * size, size));
        PushBytes(raw);
    }

    void StoreCopy(Frame frame, Instr ins)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        int addr = MemAddress(frame, ins.D, ins.Imm, 16);
        raw.CopyTo(frame.Inst.Memories[ins.D].Data.AsSpan(addr, 16));
    }

    void StoreLane(Frame frame, Instr ins, int size)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        int addr = MemAddress(frame, ins.D, ins.Imm, size);
        raw.Slice(ins.B * size, size).CopyTo(frame.Inst.Memories[ins.D].Data.AsSpan(addr, size));
    }

    void Shuffle(Instr ins)
    {
        Span<byte> mask = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(mask, ins.Imm);
        BinaryPrimitives.WriteUInt64LittleEndian(mask[8..], ins.ImmHi);
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            int index = mask[i];
            dst[i] = index < 16 ? a[index] : b[index - 16];
        }
        PushBytes(dst);
    }

    void Swizzle()
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            dst[i] = b[i] < 16 ? a[b[i]] : (byte)0;
        }

        PushBytes(dst);
    }

    void Splat(int op)
    {
        Span<byte> dst = stackalloc byte[16];
        switch (op)
        {
            case 0x0F:
                dst.Fill((byte)PopU32());
                break;
            case 0x10:
                ushort h = (ushort)PopU32();
                for (int i = 0; i < 8; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(dst[(i * 2)..], h);
                }

                break;
            case 0x11 or 0x13:
                uint w = PopU32();
                for (int i = 0; i < 4; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst[(i * 4)..], w);
                }

                break;
            default:
                ulong d = Pop();
                BinaryPrimitives.WriteUInt64LittleEndian(dst, d);
                BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], d);
                break;
        }
        PushBytes(dst);
    }

    void LaneAccess(int op, int lane)
    {
        int size = op switch
        {
            >= 0x15 and <= 0x17 => 1,
            >= 0x18 and <= 0x1A => 2,
            0x1D or 0x1E or 0x21 or 0x22 => 8,
            _ => 4,
        };
        bool replace = op is 0x17 or 0x1A or 0x1C or 0x1E or 0x20 or 0x22;
        bool signed = op is 0x15 or 0x18;
        if (replace)
        {
            ulong scalar = size == 8 ? Pop() : PopU32();
            Span<byte> raw = stackalloc byte[16];
            PopBytes(raw);
            WriteLane(raw, lane, size, scalar);
            PushBytes(raw);
            return;
        }
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        if (size == 8)
        {
            Push(ReadUnsigned(src, lane, size));
        }
        else if (signed)
        {
            Push((uint)ReadSigned(src, lane, size));
        }
        else
        {
            Push((uint)ReadUnsigned(src, lane, size));
        }
    }

    void CmpInt(int op)
    {
        int index = op - 0x23;
        CmpLanes(1 << (index / 10), index % 10);
    }

    static int I64Pred(int op) => (op - 0xD6) switch
    {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 4,
        4 => 6,
        _ => 8,
    };

    void CmpLanes(int size, int pred)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            long sa = ReadSigned(a, i, size);
            long sb = ReadSigned(b, i, size);
            ulong ua = ReadUnsigned(a, i, size);
            ulong ub = ReadUnsigned(b, i, size);
            bool pass = pred switch
            {
                0 => ua == ub,
                1 => ua != ub,
                2 => sa < sb,
                3 => ua < ub,
                4 => sa > sb,
                5 => ua > ub,
                6 => sa <= sb,
                7 => ua <= ub,
                8 => sa >= sb,
                _ => ua >= ub,
            };
            dst.Slice(i * size, size).Fill(pass ? (byte)0xFF : (byte)0);
        }
        PushBytes(dst);
    }

    void CmpFloat(int op)
    {
        bool wide = op >= 0x47;
        int pred = wide ? op - 0x47 : op - 0x41;
        int size = wide ? 8 : 4;
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            bool pass;
            if (wide)
            {
                double af = BitConverter.UInt64BitsToDouble(ReadUnsigned(a, i, 8));
                double bf = BitConverter.UInt64BitsToDouble(ReadUnsigned(b, i, 8));
                pass = pred switch
                {
                    0 => af == bf,
                    1 => af != bf,
                    2 => af < bf,
                    3 => af > bf,
                    4 => af <= bf,
                    _ => af >= bf,
                };
            }
            else
            {
                float af = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(a, i, 4));
                float bf = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(b, i, 4));
                pass = pred switch
                {
                    0 => af == bf,
                    1 => af != bf,
                    2 => af < bf,
                    3 => af > bf,
                    4 => af <= bf,
                    _ => af >= bf,
                };
            }
            dst.Slice(i * size, size).Fill(pass ? (byte)0xFF : (byte)0);
        }
        PushBytes(dst);
    }

    void Bitwise(int op)
    {
        if (op == 0x4D)
        {
            var value = PopSlot();
            PushV(~value.Lo, ~value.Hi);
            return;
        }
        if (op == 0x52)
        {
            var mask = PopSlot();
            var second = PopSlot();
            var first = PopSlot();
            PushV(
                (first.Lo & mask.Lo) | (second.Lo & ~mask.Lo),
                (first.Hi & mask.Hi) | (second.Hi & ~mask.Hi));
            return;
        }
        var right = PopSlot();
        var left = PopSlot();
        (ulong lo, ulong hi) = op switch
        {
            0x4E => (left.Lo & right.Lo, left.Hi & right.Hi),
            0x4F => (left.Lo & ~right.Lo, left.Hi & ~right.Hi),
            0x50 => (left.Lo | right.Lo, left.Hi | right.Hi),
            _ => (left.Lo ^ right.Lo, left.Hi ^ right.Hi),
        };
        PushV(lo, hi);
    }

    void AnyTrue()
    {
        var value = PopSlot();
        Push((value.Lo | value.Hi) != 0 ? 1u : 0u);
    }

    void AllTrue(int size)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            if (ReadUnsigned(raw, i, size) == 0)
            {
                Push(0u);
                return;
            }
        }
        Push(1u);
    }

    void Bitmask(int size)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        int lanes = 16 / size;
        uint result = 0;
        for (int i = 0; i < lanes; i++)
        {
            if ((raw[i * size + size - 1] & 0x80) != 0)
            {
                result |= 1u << i;
            }
        }

        Push(result);
    }

    void AbsNeg(int size, bool neg)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            long value = ReadSigned(raw, i, size);
            if (neg || value < 0)
            {
                value = unchecked(-value);
            }

            WriteLane(dst, i, size, unchecked((ulong)value));
        }
        PushBytes(dst);
    }

    void Popcnt()
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            dst[i] = (byte)BitOperations.PopCount((uint)raw[i]);
        }

        PushBytes(dst);
    }

    void Narrow(int srcSize, bool unsignedDest)
    {
        int count = 16 / srcSize;
        int dstSize = srcSize / 2;
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        NarrowHalf(a, dst, 0, count, srcSize, dstSize, unsignedDest);
        NarrowHalf(b, dst, count, count, srcSize, dstSize, unsignedDest);
        PushBytes(dst);
    }

    static void NarrowHalf(ReadOnlySpan<byte> src, Span<byte> dst, int dstLane, int count, int srcSize, int dstSize, bool unsignedDest)
    {
        long max = dstSize == 1 ? 255 : 65535;
        for (int i = 0; i < count; i++)
        {
            long value = ReadSigned(src, i, srcSize);
            if (unsignedDest)
            {
                if (value < 0)
                {
                    value = 0;
                }
                else if (value > max)
                {
                    value = max;
                }
            }
            else
            {
                value = ClampSigned(value, dstSize);
            }

            WriteLane(dst, dstLane + i, dstSize, unchecked((ulong)value));
        }
    }

    void Shift(int size, int mode)
    {
        int count = PopI32() & (size * 8 - 1);
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong value = mode switch
            {
                0 => ReadUnsigned(raw, i, size) << count,
                1 => unchecked((ulong)(ReadSigned(raw, i, size) >> count)),
                _ => ReadUnsigned(raw, i, size) >> count,
            };
            WriteLane(dst, i, size, value);
        }
        PushBytes(dst);
    }

    void IntAdd(int size, bool sub)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong left = ReadUnsigned(a, i, size);
            ulong right = ReadUnsigned(b, i, size);
            WriteLane(dst, i, size, sub ? left - right : left + right);
        }
        PushBytes(dst);
    }

    void IntMul(int size)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong left = ReadUnsigned(a, i, size);
            ulong right = ReadUnsigned(b, i, size);
            ulong product = size switch
            {
                2 => (ushort)(left * right),
                4 => (uint)left * (uint)right,
                _ => left * right,
            };
            WriteLane(dst, i, size, product);
        }
        PushBytes(dst);
    }

    void Sat(int size, bool sub, bool unsigned)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        ulong max = size == 1 ? 255ul : 65535ul;
        for (int i = 0; i < lanes; i++)
        {
            ulong value;
            if (unsigned)
            {
                ulong left = ReadUnsigned(a, i, size);
                ulong right = ReadUnsigned(b, i, size);
                if (sub)
                {
                    value = left < right ? 0 : left - right;
                }
                else
                {
                    value = left + right;
                    if (value > max)
                    {
                        value = max;
                    }
                }
            }
            else
            {
                long left = ReadSigned(a, i, size);
                long right = ReadSigned(b, i, size);
                value = unchecked((ulong)ClampSigned(sub ? left - right : left + right, size));
            }
            WriteLane(dst, i, size, value);
        }
        PushBytes(dst);
    }

    void MinMax(int size, int which)
    {
        bool max = which >= 2;
        bool unsigned = (which & 1) == 1;
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            bool takeLeft = unsigned
                ? max
                    ? ReadUnsigned(a, i, size) > ReadUnsigned(b, i, size)
                    : ReadUnsigned(a, i, size) < ReadUnsigned(b, i, size)
                : max
                    ? ReadSigned(a, i, size) > ReadSigned(b, i, size)
                    : ReadSigned(a, i, size) < ReadSigned(b, i, size);
            (takeLeft ? a : b).Slice(i * size, size).CopyTo(dst.Slice(i * size, size));
        }
        PushBytes(dst);
    }

    void Avgr(int size)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong value = (ReadUnsigned(a, i, size) + ReadUnsigned(b, i, size) + 1) / 2;
            WriteLane(dst, i, size, value);
        }
        PushBytes(dst);
    }

    void Pairwise(int srcSize, bool signed)
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        int pairs = 8 / srcSize;
        int dstSize = srcSize * 2;
        for (int i = 0; i < pairs; i++)
        {
            ulong sum = signed
                ? unchecked((ulong)(ReadSigned(src, i * 2, srcSize) + ReadSigned(src, i * 2 + 1, srcSize)))
                : ReadUnsigned(src, i * 2, srcSize) + ReadUnsigned(src, i * 2 + 1, srcSize);
            WriteLane(dst, i, dstSize, sum);
        }
        PushBytes(dst);
    }

    void Q15()
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 8; i++)
        {
            int product = ReadLane16(a, i) * ReadLane16(b, i);
            int rounded = (product + 0x4000) >> 15;
            WriteLane(dst, i, 2, unchecked((ulong)ClampSigned(rounded, 2)));
        }
        PushBytes(dst);
    }

    void Dot()
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            int first = ReadLane16(a, i * 2) * ReadLane16(b, i * 2);
            int second = ReadLane16(a, i * 2 + 1) * ReadLane16(b, i * 2 + 1);
            WriteLane(dst, i, 4, unchecked((uint)(first + second)));
        }
        PushBytes(dst);
    }

    void Extend(int srcSize, int which)
    {
        bool high = (which & 1) == 1;
        bool signed = which < 2;
        Widen(srcSize, high, signed, multiply: false);
    }

    void ExtMul(int srcSize, int which)
    {
        bool high = (which & 1) == 1;
        bool signed = which < 2;
        Widen(srcSize, high, signed, multiply: true);
    }

    void Widen(int srcSize, bool high, bool signed, bool multiply)
    {
        int lanes = 8 / srcSize;
        int origin = high ? 8 : 0;
        int dstSize = srcSize * 2;
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        if (multiply)
        {
            PopTwo(a, b);
        }
        else
        {
            PopBytes(a);
        }

        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < lanes; i++)
        {
            int at = origin + i * srcSize;
            ulong value = multiply
                ? signed ? SignedProduct(a, b, at, srcSize) : UnsignedProduct(a, b, at, srcSize)
                : signed ? unchecked((ulong)ReadSignedAt(a, at, srcSize)) : ReadUnsignedAt(a, at, srcSize);
            WriteLane(dst, i, dstSize, value);
        }
        PushBytes(dst);
    }

    void RoundLanes(int size, int mode)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            if (size == 4)
            {
                ulong bits = ReadUnsigned(raw, i, 4);
                ulong rounded = mode switch
                {
                    0 => RoundF32(bits, MathF.Ceiling),
                    1 => RoundF32(bits, MathF.Floor),
                    2 => RoundF32(bits, MathF.Truncate),
                    _ => RoundF32(bits, static value => MathF.Round(value, MidpointRounding.ToEven)),
                };
                WriteLane(dst, i, 4, rounded);
            }
            else
            {
                ulong bits = ReadUnsigned(raw, i, 8);
                ulong rounded = mode switch
                {
                    0 => RoundF64(bits, Math.Ceiling),
                    1 => RoundF64(bits, Math.Floor),
                    2 => RoundF64(bits, Math.Truncate),
                    _ => RoundF64(bits, static value => Math.Round(value, MidpointRounding.ToEven)),
                };
                WriteLane(dst, i, 8, rounded);
            }
        }
        PushBytes(dst);
    }

    void FloatSign(int size, bool neg)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        ulong sign = size == 4 ? 0x8000_0000ul : 0x8000_0000_0000_0000ul;
        ulong keep = size == 4 ? 0x7FFF_FFFFul : 0x7FFF_FFFF_FFFF_FFFFul;
        for (int i = 0; i < lanes; i++)
        {
            ulong bits = ReadUnsigned(raw, i, size);
            WriteLane(dst, i, size, neg ? bits ^ sign : bits & keep);
        }
        PushBytes(dst);
    }

    void FloatSqrt(int size)
    {
        Span<byte> raw = stackalloc byte[16];
        PopBytes(raw);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong bits = ReadUnsigned(raw, i, size);
            WriteLane(dst, i, size, size == 4 ? SqrtF32(bits) : SqrtF64(bits));
        }
        PushBytes(dst);
    }

    void FloatBin(int size, int mode)
    {
        Span<byte> b = stackalloc byte[16];
        Span<byte> a = stackalloc byte[16];
        PopTwo(a, b);
        Span<byte> dst = stackalloc byte[16];
        int lanes = 16 / size;
        for (int i = 0; i < lanes; i++)
        {
            ulong left = ReadUnsigned(a, i, size);
            ulong right = ReadUnsigned(b, i, size);
            ulong value = size == 4 ? F32Lane(left, right, mode) : F64Lane(left, right, mode);
            WriteLane(dst, i, size, value);
        }
        PushBytes(dst);
    }

    static ulong F32Lane(ulong left, ulong right, int mode)
    {
        uint a = (uint)left;
        uint b = (uint)right;
        return mode switch
        {
            0 => F32Arith(a, b, static (x, y) => x + y),
            1 => F32Arith(a, b, static (x, y) => x - y),
            2 => F32Arith(a, b, static (x, y) => x * y),
            3 => F32Arith(a, b, static (x, y) => x / y),
            4 => MinF32(b, a),
            5 => MaxF32(b, a),
            6 => PMinF32(a, b),
            _ => PMaxF32(a, b),
        };
    }

    static ulong F64Lane(ulong left, ulong right, int mode) => mode switch
    {
        0 => F64Arith(left, right, static (x, y) => x + y),
        1 => F64Arith(left, right, static (x, y) => x - y),
        2 => F64Arith(left, right, static (x, y) => x * y),
        3 => F64Arith(left, right, static (x, y) => x / y),
        4 => MinF64(right, left),
        5 => MaxF64(right, left),
        6 => PMinF64(left, right),
        _ => PMaxF64(left, right),
    };

    static uint F32Arith(uint aBits, uint bBits, Func<float, float, float> op)
    {
        float value = op(BitConverter.UInt32BitsToSingle(aBits), BitConverter.UInt32BitsToSingle(bBits));
        return float.IsNaN(value) ? (uint)CanonF32 : BitConverter.SingleToUInt32Bits(value);
    }

    static ulong F64Arith(ulong aBits, ulong bBits, Func<double, double, double> op)
    {
        double value = op(BitConverter.UInt64BitsToDouble(aBits), BitConverter.UInt64BitsToDouble(bBits));
        return double.IsNaN(value) ? CanonF64 : BitConverter.DoubleToUInt64Bits(value);
    }

    // The right operand wins only when it compares strictly less (pmin) or greater (pmax).
    // Ties, signed zeros, and NaNs keep the left operand and its payload.
    static uint PMinF32(uint aBits, uint bBits)
    {
        float a = BitConverter.UInt32BitsToSingle(aBits);
        float b = BitConverter.UInt32BitsToSingle(bBits);
        return b < a ? bBits : aBits;
    }

    static uint PMaxF32(uint aBits, uint bBits)
    {
        float a = BitConverter.UInt32BitsToSingle(aBits);
        float b = BitConverter.UInt32BitsToSingle(bBits);
        return a < b ? bBits : aBits;
    }

    static ulong PMinF64(ulong aBits, ulong bBits)
    {
        double a = BitConverter.UInt64BitsToDouble(aBits);
        double b = BitConverter.UInt64BitsToDouble(bBits);
        return b < a ? bBits : aBits;
    }

    static ulong PMaxF64(ulong aBits, ulong bBits)
    {
        double a = BitConverter.UInt64BitsToDouble(aBits);
        double b = BitConverter.UInt64BitsToDouble(bBits);
        return a < b ? bBits : aBits;
    }

    void DemoteZero()
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        dst.Clear();
        for (int i = 0; i < 2; i++)
        {
            double value = BitConverter.UInt64BitsToDouble(ReadUnsigned(src, i, 8));
            float narrowed = (float)value;
            uint bits = float.IsNaN(narrowed) ? (uint)CanonF32 : BitConverter.SingleToUInt32Bits(narrowed);
            WriteLane(dst, i, 4, bits);
        }
        PushBytes(dst);
    }

    void PromoteLow()
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 2; i++)
        {
            float value = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(src, i, 4));
            ulong bits = float.IsNaN(value) ? CanonF64 : BitConverter.DoubleToUInt64Bits(value);
            WriteLane(dst, i, 8, bits);
        }
        PushBytes(dst);
    }

    void TruncSatF32(bool unsigned)
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            float value = BitConverter.UInt32BitsToSingle((uint)ReadUnsigned(src, i, 4));
            WriteLane(dst, i, 4, unsigned ? SatI32U(value) : SatI32S(value));
        }
        PushBytes(dst);
    }

    void TruncSatF64Zero(bool unsigned)
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        dst.Clear();
        for (int i = 0; i < 2; i++)
        {
            double value = BitConverter.UInt64BitsToDouble(ReadUnsigned(src, i, 8));
            WriteLane(dst, i, 4, unsigned ? SatI32U(value) : SatI32S(value));
        }
        PushBytes(dst);
    }

    void ConvertF32(bool unsigned)
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            uint bits = (uint)ReadUnsigned(src, i, 4);
            float value = unsigned ? (float)bits : unchecked((int)bits);
            WriteLane(dst, i, 4, BitConverter.SingleToUInt32Bits(value));
        }
        PushBytes(dst);
    }

    void ConvertLowF64(bool unsigned)
    {
        Span<byte> src = stackalloc byte[16];
        PopBytes(src);
        Span<byte> dst = stackalloc byte[16];
        for (int i = 0; i < 2; i++)
        {
            uint bits = (uint)ReadUnsigned(src, i, 4);
            double value = unsigned ? (double)bits : unchecked((int)bits);
            WriteLane(dst, i, 8, BitConverter.DoubleToUInt64Bits(value));
        }
        PushBytes(dst);
    }

    void PushV(ulong lo, ulong hi) => PushSlot(new Slot { Lo = lo, Hi = hi });

    void PopBytes(Span<byte> dst)
    {
        var slot = PopSlot();
        BinaryPrimitives.WriteUInt64LittleEndian(dst, slot.Lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], slot.Hi);
    }

    void PushBytes(ReadOnlySpan<byte> src) =>
        PushV(BinaryPrimitives.ReadUInt64LittleEndian(src), BinaryPrimitives.ReadUInt64LittleEndian(src[8..]));

    void PopTwo(Span<byte> left, Span<byte> right)
    {
        PopBytes(right);
        PopBytes(left);
    }

    static long ReadSigned(ReadOnlySpan<byte> raw, int lane, int size) =>
        ReadSignedAt(raw, lane * size, size);

    static ulong ReadUnsigned(ReadOnlySpan<byte> raw, int lane, int size) =>
        ReadUnsignedAt(raw, lane * size, size);

    static long ReadSignedAt(ReadOnlySpan<byte> raw, int at, int size) => size switch
    {
        1 => (sbyte)raw[at],
        2 => BinaryPrimitives.ReadInt16LittleEndian(raw[at..]),
        4 => BinaryPrimitives.ReadInt32LittleEndian(raw[at..]),
        _ => BinaryPrimitives.ReadInt64LittleEndian(raw[at..]),
    };

    static ulong ReadUnsignedAt(ReadOnlySpan<byte> raw, int at, int size) => size switch
    {
        1 => raw[at],
        2 => BinaryPrimitives.ReadUInt16LittleEndian(raw[at..]),
        4 => BinaryPrimitives.ReadUInt32LittleEndian(raw[at..]),
        _ => BinaryPrimitives.ReadUInt64LittleEndian(raw[at..]),
    };

    static short ReadLane16(ReadOnlySpan<byte> raw, int lane) =>
        BinaryPrimitives.ReadInt16LittleEndian(raw[(lane * 2)..]);

    static void WriteLane(Span<byte> raw, int lane, int size, ulong value)
    {
        int at = lane * size;
        switch (size)
        {
            case 1: raw[at] = (byte)value; break;
            case 2: BinaryPrimitives.WriteUInt16LittleEndian(raw[at..], (ushort)value); break;
            case 4: BinaryPrimitives.WriteUInt32LittleEndian(raw[at..], (uint)value); break;
            default: BinaryPrimitives.WriteUInt64LittleEndian(raw[at..], value); break;
        }
    }

    static long ClampSigned(long value, int size)
    {
        int bits = size * 8;
        long min = -1L << (bits - 1);
        long max = (1L << (bits - 1)) - 1;
        if (value < min)
        {
            return min;
        }

        if (value > max)
        {
            return max;
        }

        return value;
    }

    static ulong SignedProduct(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int at, int size) => size switch
    {
        1 => unchecked((ulong)(long)((sbyte)a[at] * (sbyte)b[at])),
        2 => unchecked((ulong)(long)(BinaryPrimitives.ReadInt16LittleEndian(a[at..]) * BinaryPrimitives.ReadInt16LittleEndian(b[at..]))),
        _ => unchecked((ulong)((long)BinaryPrimitives.ReadInt32LittleEndian(a[at..]) * BinaryPrimitives.ReadInt32LittleEndian(b[at..]))),
    };

    static ulong UnsignedProduct(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int at, int size) => size switch
    {
        1 => (ulong)(a[at] * b[at]),
        2 => (ulong)BinaryPrimitives.ReadUInt16LittleEndian(a[at..]) * BinaryPrimitives.ReadUInt16LittleEndian(b[at..]),
        _ => (ulong)BinaryPrimitives.ReadUInt32LittleEndian(a[at..]) * BinaryPrimitives.ReadUInt32LittleEndian(b[at..]),
    };
}
