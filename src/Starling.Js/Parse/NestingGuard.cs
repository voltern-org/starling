// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Js.Ast;
using Starling.Js.Lex;

namespace Starling.Js.Parse;

/// <summary>
/// Stops recursion over source text before the native stack runs out. The
/// parser and every pass that walks the syntax tree recurse once per nesting
/// level, and a stack overflow cannot be caught: it ends the host process.
/// Each recursive entry point probes the remaining stack and reports deep
/// nesting as a <see cref="JsParseException"/>, which script sees as a
/// SyntaxError. The limit follows the stack that is left, as the VM's call
/// depth check does, so it is not a fixed nesting count.
/// </summary>
internal static class NestingGuard
{
    // A thread's stack limit does not change, so a probe that passed at one
    // stack position passes at every shallower one. The runtime is asked again
    // only below the deepest position where a probe passed. Positions are
    // measured from a pinned array, which never moves; the stack grows toward
    // lower addresses, and no frame sits at the array's address.
    private static readonly byte[] s_anchor = GC.AllocateArray<byte>(1, pinned: true);

    /// <summary>The deepest position where a probe passed on this thread, or 0.</summary>
    [ThreadStatic]
    private static nint t_deepestPassed;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Ensure(JsPosition position) => Ensure(ref t_deepestPassed, position);

    /// <summary>Probe for a caller that keeps its own deepest passed position,
    /// 0 at first. The caller must stay on one thread, as a ref struct does,
    /// since the position means nothing on another thread's stack.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Ensure(ref nint deepestPassed, JsPosition position)
    {
        byte marker = 0;
        var here = Unsafe.ByteOffset(ref MemoryMarshal.GetArrayDataReference(s_anchor), ref marker);
        if (deepestPassed == 0 || here < deepestPassed)
        {
            deepestPassed = Probe(here, position);
        }
    }

    /// <summary>Probe for a pass that has the node but not the token. A
    /// missing optional child still probes, with no position to report.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Ensure(AstNode? node) => Ensure(node?.Start ?? default);

    /// <summary>Probe for a walk up the enclosing-function chain, which has
    /// no node of its own.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Ensure() => Ensure(default(JsPosition));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Probe(nint here, JsPosition position)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            Throw(position);
        }

        return here;
    }

    [DoesNotReturn]
    private static void Throw(JsPosition position) =>
        throw new JsParseException("source is nested too deeply", position) { IsNestingLimit = true };
}
