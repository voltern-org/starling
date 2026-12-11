// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Js.Bytecode;

namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    // Readers without a bounds check, for RunFastOps only. It runs them on the
    // code of a chunk that ChunkBuilder.Build made (Chunk.HasBuilderLayout),
    // with a locals array of at least Chunk.LocalCount elements, at an offset
    // where the checked opcode read found an instruction. The ranges then
    // follow from how the builder and the compiler lay out bytecode:
    //   - The builder appends an instruction with all of its operand bytes.
    //   - The compiler ends every body with an instruction that does not
    //     continue, so an instruction that can continue has a successor.
    //   - A jump lands on the first byte of an instruction.
    //   - Build rejects a chunk where the slot operand of an opcode that
    //     RunFastOps executes is at or above LocalCount.
    //   - The builder rejects a LoadConst operand that AddConstant did not
    //     return, and LiteralValues has one element for each constant.
    // The operand stack keeps its bounds checks: its depth has no such proof.

    /// <summary>The bytecode byte at <paramref name="at"/>, within the
    /// current instruction or the one after it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte OperandByte(byte[] code, int at)
    {
        Debug.Assert((uint)at < (uint)code.Length);
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(code), (nint)(uint)at);
    }

    /// <summary>The little-endian u16 operand at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OperandU16(byte[] code, int at)
    {
        Debug.Assert(at >= 0 && at + 1 < code.Length);
        ref var first = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(code), (nint)(uint)at);
        return BitConverter.IsLittleEndian
            ? Unsafe.ReadUnaligned<ushort>(ref first)
            : first | (Unsafe.Add(ref first, 1) << 8);
    }

    /// <summary>The little-endian i32 operand at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OperandI32(byte[] code, int at)
    {
        Debug.Assert(at >= 0 && at + 3 < code.Length);
        ref var first = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(code), (nint)(uint)at);
        return BitConverter.IsLittleEndian
            ? Unsafe.ReadUnaligned<int>(ref first)
            : first | (Unsafe.Add(ref first, 1) << 8) | (Unsafe.Add(ref first, 2) << 16) | (Unsafe.Add(ref first, 3) << 24);
    }

    /// <summary>The local that a slot operand names.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref JsValue LocalSlot(JsValue[] locals, int slot)
    {
        Debug.Assert((uint)slot < (uint)locals.Length);
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(locals), (nint)(uint)slot);
    }

    /// <summary>The literal that a LoadConst operand of <paramref name="chunk"/> names.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref readonly JsValue Literal(Chunk chunk, int index)
    {
        var literals = chunk.LiteralValues;
        Debug.Assert((uint)index < (uint)literals.Length);
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(literals), (nint)(uint)index);
    }
}
