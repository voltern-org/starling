// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Kernel;

/// <summary>
/// One JS value in 8 bytes. A cell reference is the cell's address. A number
/// is an int32 under <see cref="Int32Tag"/>, or a double with
/// <see cref="DoubleOffset"/> added to its bits. Every other value is a small
/// constant with bit 1 set. No value has all bits clear, so zeroed memory is
/// never a valid value.
/// </summary>
internal readonly struct Value : IEquatable<Value>
{
    internal const ulong DoubleOffset = 1UL << 49;
    internal const ulong Int32Tag = 0xFFFE_0000_0000_0000;

    // A cell address has neither a number bit nor bit 1.
    private const ulong NotCellMask = Int32Tag | 0x2;
    private const ulong CanonicalNaN = 0x7FF8_0000_0000_0000;

    internal const ulong NullBits = 0x02;
    internal const ulong FalseBits = 0x06;
    internal const ulong TrueBits = 0x07;
    internal const ulong UndefinedBits = 0x0A;
    internal const ulong HoleBits = 0x12;
    internal const ulong UninitializedBits = 0x1A;
    internal const ulong PoisonBits = 0x22;

    /// <summary>False in the build that stores every number as a double.</summary>
    internal static bool HasInt32
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if KERNEL_DOUBLES_ONLY
        get => false;
#else
        get => true;
#endif
    }

    public readonly ulong Bits;

    internal Value(ulong bits) => Bits = bits;

    public static Value Null => new(NullBits);

    public static Value False => new(FalseBits);

    public static Value True => new(TrueBits);

    public static Value Undefined => new(UndefinedBits);

    /// <summary>An array element that holds no value.</summary>
    public static Value Hole => new(HoleBits);

    /// <summary>A lexical binding, or <c>this</c>, before its initialization.</summary>
    public static Value Uninitialized => new(UninitializedBits);

    /// <summary>What stress mode writes over a freed cell.</summary>
    public static Value Poison => new(PoisonBits);

    public bool IsCell
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits & NotCellMask) == 0;
    }

    public bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits >= DoubleOffset;
    }

    public bool IsInt32
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => HasInt32 && Bits >= Int32Tag;
    }

    public bool IsUndefined => Bits == UndefinedBits;

    public bool IsNull => Bits == NullBits;

    // Null and Undefined differ only in bit 3.
    public bool IsNullish => (Bits & ~8UL) == NullBits;

    public bool IsBoolean => (Bits & ~1UL) == FalseBits;

    public bool IsHole => Bits == HoleBits;

    public bool IsUninitialized => Bits == UninitializedBits;

    /// <summary>The int32. The caller has checked <see cref="IsInt32"/>.</summary>
    public int AsInt32
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)Bits;
    }

    /// <summary>The double. The caller has checked <see cref="IsNumber"/> and not <see cref="IsInt32"/>.</summary>
    public double AsDouble
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => BitConverter.UInt64BitsToDouble(Bits - DoubleOffset);
    }

    /// <summary>The number. The caller has checked <see cref="IsNumber"/>.</summary>
    public double AsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsInt32 ? (int)Bits : BitConverter.UInt64BitsToDouble(Bits - DoubleOffset);
    }

    /// <summary>The cell address. The caller has checked <see cref="IsCell"/>.</summary>
    public unsafe byte* AsCell
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (byte*)Bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value FromInt32(int value) =>
        HasInt32 ? new(Int32Tag | (uint)value) : FromDouble(value);

    /// <summary>
    /// Encodes a double that VM arithmetic produced. A NaN from arithmetic on
    /// encoded numbers has no payload, so the sum cannot reach
    /// <see cref="Int32Tag"/> or wrap into the cell range. A double from any
    /// other source goes through <see cref="FromUntrustedDouble"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value FromDouble(double value) =>
        new(BitConverter.DoubleToUInt64Bits(value) + DoubleOffset);

    /// <summary>Encodes a double from a host or a constant pool, where a NaN
    /// may carry a payload.</summary>
    public static Value FromUntrustedDouble(double value) =>
        double.IsNaN(value) ? new(CanonicalNaN + DoubleOffset) : FromDouble(value);

    /// <summary>Encodes a number as an int32 when it is one, except negative zero.</summary>
    public static Value FromNumber(double value)
    {
        if (HasInt32)
        {
            var i = (int)value;
            if (i == value && (i != 0 || !double.IsNegative(value)))
            {
                return new(Int32Tag | (uint)i);
            }
        }

        return FromUntrustedDouble(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value FromUInt32(uint value) =>
        value <= int.MaxValue ? FromInt32((int)value) : FromDouble(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value FromBoolean(bool value) => new(value ? TrueBits : FalseBits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe Value FromCell(byte* cell) => new((ulong)cell);

    public bool Equals(Value other) => Bits == other.Bits;

    public override bool Equals(object? obj) => obj is Value other && Bits == other.Bits;

    public override int GetHashCode() => Bits.GetHashCode();

    public static bool operator ==(Value left, Value right) => left.Bits == right.Bits;

    public static bool operator !=(Value left, Value right) => left.Bits != right.Bits;
}
