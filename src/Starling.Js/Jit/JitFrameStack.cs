// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>One activation of a compiled function.</summary>
internal struct JitFrameRecord
{
    public JsFunction Function;

    /// <summary>The bytecode offset stored before the last call or helper
    /// that can throw. A throw reports this position.</summary>
    public int Ip;

    /// <summary>The offset after the last call of a script function: what the
    /// interpreter would have stored in <see cref="CallFrame.Ip"/>, which
    /// frame-chain readers such as <c>Error.captureStackTrace</c> report.</summary>
    public int CallIp;
}

/// <summary>The activations of compiled functions on one thread. Compiled
/// functions push no <see cref="CallFrame"/>, so stack traces, the frame-depth
/// limit and frame-chain readers find them here. A <see cref="CallFrame"/>
/// records <see cref="Depth"/> when it starts a barrier, which places it
/// among the records.</summary>
/// <remarks>Compiled code receives this object as a parameter and updates its
/// fields directly; an entry stub (<see cref="Enter"/>, <see cref="Leave"/>)
/// sets the limits for the compiled code it runs and restores them afterwards.</remarks>
internal sealed class JitFrameStack
{
    /// <summary>Native stack bytes that compiled code entered by one stub may
    /// use before calls run in the interpreter.</summary>
    /// <remarks>The stub enters compiled code only when
    /// <see cref="RuntimeHelpers.TryEnsureSufficientExecutionStack"/> holds,
    /// which leaves 128 KB on 64-bit .NET. Half of it stays for the helpers
    /// the deepest compiled frame calls; those that run script check the
    /// stack again themselves.</remarks>
    public const int StackBudget = 64 * 1024;

    /// <summary>Nested entry stubs on one thread. Each nesting costs native
    /// stack and, through the interpreter between them, a barrier.</summary>
    public const int MaxNest = 16;

    private const int InitialCapacity = 64;

    [ThreadStatic] private static JitFrameStack? t_current;

    public JitFrameRecord[] Records = new JitFrameRecord[InitialCapacity];

    // One buffer per arity avoids a thread-local pool lookup on each compiled new.
    // A set bit sends nested calls of that arity to the pool until JitNew returns.
    public readonly JsValue[]?[] ConstructArgs = new JsValue[]?[JitFunctionState.MaxConstructArity + 1];
    public int BusyConstructArgs;

    /// <summary>Number of live records.</summary>
    public int Depth;

    /// <summary>Records already counted in the interpreter's frame depth. A
    /// barrier counts the records above this mark when it starts.</summary>
    public int Counted;

    /// <summary>Compiled code calls a compiled function only while
    /// <see cref="Depth"/> is below this: the frame-depth limit, or the record
    /// capacity, whichever is lower.</summary>
    public int Limit;

    /// <summary>Compiled code calls a compiled function only while its native
    /// stack address is at or above this.</summary>
    public nuint Floor = nuint.MaxValue;

    /// <summary>Entry stubs active on this thread.</summary>
    public int Nest;

    /// <summary>Compiled-function calls, for the abort poll.</summary>
    public int Calls;

    /// <summary>The frame-depth limit, in records, for the current stub.</summary>
    public int LogicalLimit;

    /// <summary>This thread's stack, or null when no compiled function ran on it.</summary>
    public static JitFrameStack? Current => t_current;

    public static JitFrameStack ForThread() => t_current ??= new JitFrameStack();

    /// <summary>Makes <paramref name="stack"/> this thread's stack, for a
    /// thread that continues another thread's script.</summary>
    public static void Restore(JitFrameStack? stack) => t_current = stack;

    /// <summary>Saved stub state, restored by <see cref="Leave"/>.</summary>
    public readonly record struct Segment(int Depth, int Limit, int LogicalLimit, nuint Floor);

    /// <summary>Starts a stub's segment. <paramref name="frameDepth"/> is the
    /// interpreter's frame depth and <paramref name="maxFrameDepth"/> its
    /// limit. With <paramref name="allowCalls"/> false, compiled code in the
    /// segment calls no compiled function.</summary>
    public Segment Enter(int frameDepth, int maxFrameDepth, bool allowCalls)
    {
        var saved = new Segment(Depth, Limit, LogicalLimit, Floor);
        Nest++;
        if (!allowCalls)
        {
            LogicalLimit = Depth;
            Limit = Depth;
            return saved;
        }

        var here = StackAddress();
        var logical = frameDepth + (Depth - Counted);
        LogicalLimit = Depth + Math.Max(0, maxFrameDepth - logical);
        Limit = Math.Min(LogicalLimit, Records.Length);
        Floor = here - StackBudget;
        return saved;
    }

    public void Leave(Segment saved)
    {
        Depth = saved.Depth;
        Limit = saved.Limit;
        LogicalLimit = saved.LogicalLimit;
        Floor = saved.Floor;
        if (--Nest == 0)
        {
            // Popped records would keep their functions, and so a page that
            // was navigated away from, alive. Records are pushed contiguously
            // and cleared here, so the first empty slot ends the used ones.
            var records = Records;
            for (var i = Depth; i < records.Length && records[i].Function is not null; i++)
            {
                records[i] = default;
            }
        }
    }

    /// <summary>Grows the record array when <see cref="Depth"/> reached its
    /// capacity below the logical limit. False when the logical limit stops
    /// the call.</summary>
    public bool TryGrow()
    {
        if (Depth >= LogicalLimit)
        {
            return false;
        }

        if (Depth >= Records.Length)
        {
            Array.Resize(ref Records, Math.Max(Records.Length * 2, Depth + 1));
        }

        Limit = Math.Min(LogicalLimit, Records.Length);
        return Depth < Limit;
    }

    /// <summary>Whether the native stack has room for another compiled frame
    /// within the current stub's budget.</summary>
    public bool HasStackRoom() => StackAddress() >= Floor;

    /// <summary>The address of a local of the caller's frame.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static nuint StackAddress()
    {
        byte probe = 0;
        return (nuint)Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref probe);
    }
}
