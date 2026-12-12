// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Number fast paths that compiled loop code inlines. Each returns
/// exactly what the interpreter's operator returns for Number operands.</summary>
internal static class JitOps
{
    /// <summary>Truncates toward zero. Returns <see cref="int.MinValue"/> for
    /// NaN and for values outside the int32 range, so a caller that sees
    /// <see cref="int.MinValue"/> must check the double itself.</summary>
    /// <remarks>A plain conversion saturates, which costs a compare and a
    /// select on the dependency chain of every integer fast path.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Truncate(double d)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.ConvertToInt32WithTruncation(Vector128.CreateScalarUnsafe(d));
        }

        return d > -2147483649.0 && d < 2147483648.0 ? (int)d : int.MinValue;
    }

    /// <summary>Whether <paramref name="truncated"/>, the <see cref="Truncate"/>
    /// of <paramref name="d"/>, equals <paramref name="d"/> and is not -0, so
    /// an int local holds <paramref name="d"/> without loss. Compiled code
    /// passes the truncation in rather than out, so the JIT can keep the int
    /// local in a register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsExactInt32(double d, int truncated)
        => truncated == d && (truncated != 0 || !double.IsNegative(d));

    /// <summary>Whether <paramref name="d"/> is an int32 other than -0.</summary>
    public static bool IsInt32(double d) => IsExactInt32(d, Truncate(d));

    /// <summary>§7.1.6 ToInt32. A finite double below 2^63 in magnitude
    /// truncates to 64 bits, whose low 32 bits are the result; NaN,
    /// infinities and the rest take the full modulo path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32(double d)
    {
        if (Sse2.X64.IsSupported)
        {
            // The conversion yields long.MinValue for NaN and out-of-range values.
            var wide = Sse2.X64.ConvertToInt64WithTruncation(Vector128.CreateScalarUnsafe(d));
            return wide != long.MinValue ? unchecked((int)wide) : JsVm.JitToInt32(d);
        }

        var truncated = Truncate(d);
        return truncated != int.MinValue ? truncated : JsVm.JitToInt32(d);
    }

    /// <summary>§6.1.6.1.6 Number::remainder. Positive integral operands in
    /// int32 range use an integer remainder, which equals fmod for them; zero,
    /// -0, NaN, infinities, negatives and fractions use the double remainder.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Mod(double a, double b)
    {
        var ia = Truncate(a);
        var ib = Truncate(b);
        if (ia > 0 && ib > 0 && ia == a && ib == b)
        {
            return ia % ib;
        }

        return a % b;
    }

    /// <summary><see cref="Mod"/> by a constant positive int32 divisor, which
    /// the JIT turns into a multiply.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ModByPositiveInt(double a, int divisor)
    {
        var ia = Truncate(a);
        if (ia > 0 && ia == a)
        {
            return (int)((uint)ia % (uint)divisor);
        }

        return a % divisor;
    }

    /// <summary>Does nothing. Compiled code passes its parameters here by
    /// reference once, which makes the JIT keep them in the stack frame: only
    /// helper calls off the hot path read them, and the callee-saved
    /// registers they would hold are then free for loop values.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void KeepInFrame(ref JitLoopClosure closure, ref JsVm vm, ref CallFrame frame)
    {
    }

    /// <summary>§7.1.2 ToBoolean of a Number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Truthy(double d) => d != 0 && !double.IsNaN(d);
}
