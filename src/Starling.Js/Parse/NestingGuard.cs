// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Ensure(JsPosition position)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            Throw(position);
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

    [DoesNotReturn]
    private static void Throw(JsPosition position) =>
        throw new JsParseException("source is nested too deeply", position);
}
