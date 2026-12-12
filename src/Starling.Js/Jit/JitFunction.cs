// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

// Compiled function bodies, one delegate type per argument count. The bound
// first parameter of each method is its JitFunctionClosure. thisV is the
// caller's receiver before the sloppy-mode coercion, which the body applies.
internal delegate JsValue JitFunction0(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV);

internal delegate JsValue JitFunction1(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue a0);

internal delegate JsValue JitFunction2(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue a0, JsValue a1);

internal delegate JsValue JitFunction3(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue a0, JsValue a1, JsValue a2);

internal delegate JsValue JitFunction4(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue a0, JsValue a1, JsValue a2, JsValue a3);

/// <summary>A compiled function body for any argument count. The callee does
/// not keep <paramref name="args"/>; the caller may reuse it on return.</summary>
internal delegate JsValue JitFunctionN(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue[] args);

/// <summary>A compiled [[Construct]] body for calls with one argument count.
/// <paramref name="thisV"/> is the object the construct allocated, or the
/// uninitialized-this sentinel of a derived constructor. The body applies the
/// construct return coercion. The callee does not keep <paramref name="args"/>.</summary>
internal delegate JsValue JitConstructBody(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue[] args, JsObject newTarget);

/// <summary>The compiled entries of one function chunk, by argument count. A
/// null entry runs the call through the slow call helper. Instances of the
/// chunk that may run compiled code point here through
/// <see cref="JsFunction.JitEntry"/>; the entry holds no realm object, so
/// call sites also check the callee's realm.</summary>
internal sealed class JitFunctionEntry
{
    /// <summary>Argument counts with a delegate type of their own.</summary>
    public const int MaxFixedArity = 4;

    public JitFunction0? Arity0;
    public JitFunction1? Arity1;
    public JitFunction2? Arity2;
    public JitFunction3? Arity3;
    public JitFunction4? Arity4;

    /// <summary>The body for calls with more than <see cref="MaxFixedArity"/> arguments.</summary>
    public JitFunctionN? ArrayForm;

    public bool Has(int argc) => argc switch
    {
        0 => Arity0 is not null,
        1 => Arity1 is not null,
        2 => Arity2 is not null,
        3 => Arity3 is not null,
        4 => Arity4 is not null,
        _ => ArrayForm is not null,
    };

    public void Set(int argc, Delegate body)
    {
        switch (argc)
        {
            case 0:
                Volatile.Write(ref Arity0, (JitFunction0)body);
                break;
            case 1:
                Volatile.Write(ref Arity1, (JitFunction1)body);
                break;
            case 2:
                Volatile.Write(ref Arity2, (JitFunction2)body);
                break;
            case 3:
                Volatile.Write(ref Arity3, (JitFunction3)body);
                break;
            case 4:
                Volatile.Write(ref Arity4, (JitFunction4)body);
                break;
            default:
                Volatile.Write(ref ArrayForm, (JitFunctionN)body);
                break;
        }
    }

    public void Clear()
    {
        Volatile.Write(ref Arity0, null);
        Volatile.Write(ref Arity1, null);
        Volatile.Write(ref Arity2, null);
        Volatile.Write(ref Arity3, null);
        Volatile.Write(ref Arity4, null);
        Volatile.Write(ref ArrayForm, null);
    }

    /// <summary>Runs the body compiled for <paramref name="args"/>'s length,
    /// which must exist.</summary>
    public JsValue Invoke(JsVm vm, JitFrameStack frames, JsFunction fn, JsValue thisV, JsValue[] args) => args.Length switch
    {
        0 => Arity0!(vm, frames, fn, thisV),
        1 => Arity1!(vm, frames, fn, thisV, args[0]),
        2 => Arity2!(vm, frames, fn, thisV, args[0], args[1]),
        3 => Arity3!(vm, frames, fn, thisV, args[0], args[1], args[2]),
        4 => Arity4!(vm, frames, fn, thisV, args[0], args[1], args[2], args[3]),
        _ => ArrayForm!(vm, frames, fn, thisV, args),
    };
}

/// <summary>What a compiled function body reads besides its arguments: the
/// string constants it loads, and a <see cref="CallFrame"/> that stands for
/// the chunk in helper calls. That frame is never on a frame chain; helpers
/// read only its chunk, constants and strict flag from it.</summary>
internal sealed class JitFunctionClosure(JsValue[] strings, CallFrame context, JitFunctionState state)
{
    public readonly JsValue[] Strings = strings;
    public readonly CallFrame Context = context;
    public readonly JitFunctionState State = state;
}

/// <summary>Function-level JIT state of a chunk.</summary>
internal sealed class JitFunctionState
{
    /// <summary>Deoptimizations before the chunk stays interpreted.</summary>
    public const int MaxDeopts = 8;

    /// <summary>Compilations, over all argument counts and typings, before
    /// the chunk stays interpreted.</summary>
    public const int MaxCompilations = 16;

    /// <summary>Plain local slots a compiled function may have. Each becomes
    /// an IL local, so this bounds the native frame.</summary>
    public const int MaxSlots = 64;

    /// <summary>Bytecode length a compiled function may have.</summary>
    public const int MaxCodeLength = 4096;

    /// <summary>Argument counts a compiled construct body may take.</summary>
    public const int MaxConstructArity = 8;

    public JitFunctionEntry Entry { get; } = new();

    /// <summary>Compiled [[Construct]] bodies, by argument count.</summary>
    public JitConstructBody?[] Constructs { get; } = new JitConstructBody?[MaxConstructArity + 1];

    /// <summary>Store sites for a constructor that only copies arguments to fields in order.</summary>
    public int[]? FieldStores { get; set; }

    /// <summary>The frame helpers receive for this chunk. Set at the first compilation.</summary>
    public CallFrame? Context { get; set; }

    /// <summary>Calls counted while the chunk has no entry for the argument count.</summary>
    public int Calls;

    public int Compilations;

    public int Deopts;

    public LocalTyping Typing = LocalTyping.Int32;

    /// <summary>True when the chunk cannot compile or deoptimized too often.</summary>
    public bool Disabled;

    /// <summary>Drops every compiled body, for calls and constructs.</summary>
    public void ClearBodies()
    {
        Entry.Clear();
        for (var i = 0; i < Constructs.Length; i++)
        {
            Volatile.Write(ref Constructs[i], null);
        }
    }

    /// <summary>A frame that stands for <paramref name="chunk"/> in helper calls.</summary>
    public static CallFrame NewContext(Chunk chunk) => new()
    {
        Chunk = chunk,
        Code = chunk.Code,
        Constants = chunk.Constants,
        Stack = [],
        Locals = [],
        Upvalues = [],
        Args = [],
        TryStack = null,
        FrameStrict = chunk.IsStrict,
    };
}
