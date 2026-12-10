// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;
using Starling.Js.Jit;

namespace Starling.Js.Runtime;

/// <summary>Calls of the original %GeneratorPrototype%.next from compiled
/// call sites, which step the generator's compiled body
/// (<see cref="TryResumeCompiledGenerator"/>) without a native barrier.</summary>
public sealed partial class JsVm
{
    /// <summary>A compiled call site's call of <paramref name="callee"/>
    /// when it is the realm's original %GeneratorPrototype%.next and
    /// <paramref name="thisV"/> a generator. False, with
    /// <paramref name="args"/> still owned by the caller, for any other call.</summary>
    private bool TryJitGeneratorNext(JitFrameStack frames, JsValue callee, JsValue thisV, JsValue[] args, out JsValue result)
    {
        result = default;
        if (!callee.IsObject || !ReferenceEquals(callee.AsObject, _runtime.Realm.GeneratorNext))
        {
            return false;
        }

        var parts = JitGeneratorNextParts(frames, thisV, args.Length > 0 ? args[0] : JsValue.Undefined, out var value, out var done);
        if (parts == GeneratorParts.Declined)
        {
            return false;
        }

        ReturnArgs(args);
        result = parts == GeneratorParts.Result ? IteratorIntrinsics.MakeResult(_runtime.Realm, value, done) : value;
        return true;
    }

    /// <summary>§7.4.14 CreateIteratorResultObject for a result that compiled
    /// code kept as its two values.</summary>
    internal JsValue JitIterResult(JsValue value, bool done) => IteratorIntrinsics.MakeResult(_runtime.Realm, value, done);

    /// <summary>§27.5.1.2 %GeneratorPrototype%.next on
    /// <paramref name="thisV"/> with <paramref name="sent"/>, without the
    /// result object when the step gives a plain one:
    /// <see cref="GeneratorParts.Result"/> with its <paramref name="value"/>
    /// and <paramref name="done"/>, or <see cref="GeneratorParts.Object"/>
    /// with the result object that <c>yield*</c> passed on in
    /// <paramref name="value"/>. <see cref="GeneratorParts.Declined"/>, with
    /// nothing run, when <paramref name="thisV"/> is not a generator. The
    /// compiled body runs the step when it can; the interpreter finishes it
    /// otherwise.</summary>
    internal int JitGeneratorNextParts(JitFrameStack frames, JsValue thisV, JsValue sent, out JsValue value, out bool done)
    {
        done = false;
        if (!thisV.IsObject || thisV.AsObject is not JsGenerator gen)
        {
            value = default;
            return GeneratorParts.Declined;
        }

        if (TryResumeCompiledGenerator(gen, sent, caller: null, loop: null, out value))
        {
            return GeneratorParts.Result;
        }

        var (savedDepth, savedCounted) = FoldJitRecords(frames);
        try
        {
            switch (GeneratorIntrinsics.ResumeNext(_runtime.Realm, gen, sent, out value))
            {
                case GeneratorStep.Yield:
                    return GeneratorParts.Result;
                case GeneratorStep.Done:
                    done = true;
                    return GeneratorParts.Result;
                default:
                    return GeneratorParts.Object;
            }
        }
        finally
        {
            t_frameDepth = savedDepth;
            frames.Counted = savedCounted;
        }
    }
}

/// <summary>What <see cref="JsVm.JitGeneratorNextParts"/> gives.</summary>
internal static class GeneratorParts
{
    public const int Declined = 0;
    public const int Result = 1;
    public const int Object = 2;
}
