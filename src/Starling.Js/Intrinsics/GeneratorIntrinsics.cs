using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// B1b-2c — install <c>next</c>/<c>return</c>/<c>throw</c> on
/// %GeneratorPrototype% and %AsyncGeneratorPrototype%. The actual frame
/// driving lives on <see cref="JsGenerator"/> + <see cref="SuspendedFrame"/>.
/// </summary>
public static class GeneratorIntrinsics
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.GeneratorPrototype;

        var next = new JsNativeFunction(realm, "next", 1,
            (thisV, args) => GeneratorNext(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        proto.DefineOwnProperty("next", PropertyDescriptor.BuiltinMethod(JsValue.Object(next)));
        realm.GeneratorNext = next;

        var ret = new JsNativeFunction(realm, "return", 1,
            (thisV, args) => GeneratorReturn(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        proto.DefineOwnProperty("return", PropertyDescriptor.BuiltinMethod(JsValue.Object(ret)));

        var thr = new JsNativeFunction(realm, "throw", 1,
            (thisV, args) => GeneratorThrow(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        proto.DefineOwnProperty("throw", PropertyDescriptor.BuiltinMethod(JsValue.Object(thr)));

        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Generator"), writable: false, enumerable: false, configurable: true));

        // §27.3/§27.4/§27.7 — the (non-global) GeneratorFunction /
        // AsyncGeneratorFunction / AsyncFunction constructors.
        InstallFunctionKindConstructor(realm, "GeneratorFunction", realm.GeneratorFunctionPrototype, r => r.GeneratorFunctionPrototype);
        InstallFunctionKindConstructor(realm, "AsyncGeneratorFunction", realm.AsyncGeneratorFunctionPrototype, r => r.AsyncGeneratorFunctionPrototype);
        InstallFunctionKindConstructor(realm, "AsyncFunction", realm.AsyncFunctionPrototype, r => r.AsyncFunctionPrototype);
        realm.GeneratorFunctionPrototype.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(realm.GeneratorPrototype), writable: false, enumerable: false, configurable: true));
        realm.AsyncGeneratorFunctionPrototype.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(realm.AsyncGeneratorPrototype), writable: false, enumerable: false, configurable: true));
        // §27.5.1.1 and §27.6.1.1: %GeneratorPrototype%.constructor is
        // %GeneratorFunction.prototype%; the async form likewise.
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(realm.GeneratorFunctionPrototype), writable: false, enumerable: false, configurable: true));
        realm.AsyncGeneratorPrototype.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(realm.AsyncGeneratorFunctionPrototype), writable: false, enumerable: false, configurable: true));

        // §27.1.3.1 %AsyncIteratorPrototype%[@@asyncIterator]() { return this }.
        var asyncIter = new JsNativeFunction(realm, "[Symbol.asyncIterator]", 0,
            (thisV, _) => thisV, isConstructor: false);
        realm.AsyncIteratorPrototype.DefineOwnProperty(SymbolCtor.AsyncIterator,
            PropertyDescriptor.BuiltinMethod(JsValue.Object(asyncIter)));

        // ----- AsyncGeneratorPrototype (wp:M3-04g): next/return/throw each
        // return a Promise of {value, done}. The body interleaves yield and
        // await; requests are serialized through a per-generator queue
        // (§27.6.1 %AsyncGeneratorPrototype%).
        var asyncProto = realm.AsyncGeneratorPrototype;
        var asyncNext = new JsNativeFunction(realm, "next", 1,
            (thisV, args) => AsyncGeneratorNext(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        asyncProto.DefineOwnProperty("next", PropertyDescriptor.BuiltinMethod(JsValue.Object(asyncNext)));
        var asyncReturn = new JsNativeFunction(realm, "return", 1,
            (thisV, args) => AsyncGeneratorReturn(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        asyncProto.DefineOwnProperty("return", PropertyDescriptor.BuiltinMethod(JsValue.Object(asyncReturn)));
        var asyncThrow = new JsNativeFunction(realm, "throw", 1,
            (thisV, args) => AsyncGeneratorThrow(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined),
            isConstructor: false);
        asyncProto.DefineOwnProperty("throw", PropertyDescriptor.BuiltinMethod(JsValue.Object(asyncThrow)));
        asyncProto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("AsyncGenerator"), writable: false, enumerable: false, configurable: true));
    }

    private static JsValue GeneratorNext(JsRealm realm, JsValue thisV, JsValue sent)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsGenerator gen)
        {
            throw new JsThrow(realm.NewTypeError("Generator.prototype.next called on non-Generator"));
        }

        return ResumeNext(realm, gen, sent, out var value) switch
        {
            GeneratorStep.Yield => IteratorIntrinsics.MakeResult(realm, value, done: false),
            GeneratorStep.Done => IteratorIntrinsics.MakeResult(realm, value, done: true),
            _ => value,
        };
    }

    /// <summary>§27.5.3.3 GeneratorResume without the result object. For
    /// <see cref="GeneratorStep.Yield"/> <paramref name="value"/> is the
    /// yielded value, for <see cref="GeneratorStep.Done"/> the return value,
    /// and for <see cref="GeneratorStep.Delegated"/> the inner iterator's
    /// result object that <c>yield*</c> passes on unchanged.</summary>
    internal static GeneratorStep ResumeNext(JsRealm realm, JsGenerator gen, JsValue sent, out JsValue value)
    {
        if (gen.Done)
        {
            value = JsValue.Undefined;
            return GeneratorStep.Done;
        }

        if (!gen.TryEnterResume())
        {
            throw new JsThrow(realm.NewTypeError("Generator is already running"));
        }

        try
        {
            var frame = gen.Frame;
            if (!gen.Started)
            {
                gen.Started = true;
                frame.Resume(JsValue.Undefined); // sent value on first call is ignored
            }
            else
            {
                frame.Resume(sent);
            }
            if (frame.Completed)
            {
                gen.Done = true;
                if (frame.ThrewUncaught)
                {
                    throw frame.Thrown ?? new JsThrow(frame.ReturnValue);
                }

                value = frame.ReturnValue;
                return GeneratorStep.Done;
            }

            value = frame.YieldedValue;
            return frame.SuspendKind == SuspendedFrame.DelegatedResultKind
                ? GeneratorStep.Delegated
                : GeneratorStep.Yield;
        }
        finally
        {
            gen.ExitResume();
        }
    }

    private static JsValue GeneratorReturn(JsRealm realm, JsValue thisV, JsValue sent)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsGenerator gen)
        {
            throw new JsThrow(realm.NewTypeError("Generator.prototype.return called on non-Generator"));
        }

        if (gen.Done || !gen.Started)
        {
            gen.Done = true;
            return IteratorIntrinsics.MakeResult(realm, sent, done: true);
        }
        if (!gen.TryEnterResume())
        {
            throw new JsThrow(realm.NewTypeError("Generator is already running"));
        }
        // Signal the suspended frame to perform an early Return at the current
        // suspension point. The resume prelude diverts it through any
        // enclosing try/finally frames before the body returns sent (or, if a
        // finally overrides the completion via throw, the frame reports
        // ThrewUncaught).
        try
        {
            gen.Frame.Resume(sent, withReturn: true);
            if (gen.Frame.ThrewUncaught)
            {
                throw new JsThrow(gen.Frame.ReturnValue);
            }

            if (gen.Frame.Completed)
            {
                gen.Done = true;
                return IteratorIntrinsics.MakeResult(realm, gen.Frame.ReturnValue, done: true);
            }
            return gen.Frame.YieldResult(realm);
        }
        finally
        {
            gen.ExitResume();
        }
    }

    private static JsValue GeneratorThrow(JsRealm realm, JsValue thisV, JsValue err)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsGenerator gen)
        {
            throw new JsThrow(realm.NewTypeError("Generator.prototype.throw called on non-Generator"));
        }

        if (gen.Done || !gen.Started)
        {
            gen.Done = true;
            throw new JsThrow(err);
        }
        if (!gen.TryEnterResume())
        {
            throw new JsThrow(realm.NewTypeError("Generator is already running"));
        }

        try
        {
            gen.Frame.Resume(err, withThrow: true);
            if (gen.Frame.Completed)
            {
                gen.Done = true;
                if (gen.Frame.ThrewUncaught)
                {
                    throw new JsThrow(gen.Frame.ReturnValue);
                }

                return IteratorIntrinsics.MakeResult(realm, gen.Frame.ReturnValue, done: true);
            }
            return gen.Frame.YieldResult(realm);
        }
        finally
        {
            gen.ExitResume();
        }
    }

    // ---- wp:M3-04g — async-generator next/return/throw -----------------------
    // Each call enqueues an AsyncGeneratorRequest and returns its promise. The
    // VM driver (JsVm.AsyncGeneratorEnqueue / DrainQueue) serializes them so
    // the body never runs two requests at once, and rides yield+await
    // suspensions to settle each request with a Promise of {value, done}.

    private static JsValue AsyncGeneratorEnqueue(
        JsRealm realm, JsValue thisV, AsyncGeneratorRequestKind kind, JsValue value, string method)
    {
        // §27.6.3.1 step 1–3: a brand check failure must REJECT the returned
        // promise rather than throw synchronously.
        if (!thisV.IsObject || thisV.AsObject is not JsAsyncGenerator gen)
        {
            var p = new JsPromise(realm.PromisePrototype);
            PromiseCtor.Reject(realm, p, realm.NewTypeError(
                $"AsyncGenerator.prototype.{method} called on non-AsyncGenerator"));
            return JsValue.Object(p);
        }
        if (realm.ActiveVm is { } vm && ReferenceEquals(JsVm.ActiveOnThread, vm))
        {
            return vm.AsyncGeneratorEnqueue(gen, kind, value);
        }

        // Called from another realm's script: this realm's own VM drives the
        // generator and is the running context while it settles the promise.
        return realm.ActiveVm is { } active
            ? JsVm.RunAsActiveOnThread(active, v => v.AsyncGeneratorEnqueue(gen, kind, value))
            : realm.OwnerRuntime?.WithActiveVm(owned => JsVm.RunAsActiveOnThread(owned, v => v.AsyncGeneratorEnqueue(gen, kind, value)))
                ?? throw new JsThrow(realm.NewTypeError("no active VM to drive async generator"));
    }

    private static JsValue AsyncGeneratorNext(JsRealm realm, JsValue thisV, JsValue sent)
        => AsyncGeneratorEnqueue(realm, thisV, AsyncGeneratorRequestKind.Next, sent, "next");

    private static JsValue AsyncGeneratorReturn(JsRealm realm, JsValue thisV, JsValue value)
        => AsyncGeneratorEnqueue(realm, thisV, AsyncGeneratorRequestKind.Return, value, "return");

    private static JsValue AsyncGeneratorThrow(JsRealm realm, JsValue thisV, JsValue err)
        => AsyncGeneratorEnqueue(realm, thisV, AsyncGeneratorRequestKind.Throw, err, "throw");
    /// <summary>Wire a function-kind constructor (%GeneratorFunction% etc.):
    /// ctor.prototype ↔ proto.constructor per §27 attribute tables, with
    /// §20.2.1.1 CreateDynamicFunction source assembly for the matching kind.</summary>
    private static void InstallFunctionKindConstructor(JsRealm realm, string name, JsObject proto,
        Func<JsRealm, JsObject> protoSelector)
    {
        var keyword = name switch
        {
            "GeneratorFunction" => "function*",
            "AsyncGeneratorFunction" => "async function*",
            _ => "async function",
        };
        var ctor = new JsNativeFunction(realm, name, 1, (newTarget, args) =>
        {
            // CreateDynamicFunction converts every parameter in order, then the body.
            var vm = realm.ActiveVm;
            var parts = new string[args.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                parts[i] = AbstractOperations.ToStringJs(vm, args[i]);
            }

            var paramList = parts.Length > 1 ? string.Join(",", parts, 0, parts.Length - 1) : "";
            var body = parts.Length > 0 ? parts[^1] : "";
            realm.EnsureCanCompileFunction(keyword + " anonymous(" + paramList + "\n) {\n" + body + "\n}", args, parts);
            FunctionCtor.CheckDynamicFunctionParts(realm, keyword, paramList, body);
            var source = "(" + keyword + " anonymous(" + paramList + "\n) {\n" + body + "\n})";
            var fn = Globals.RunGlobalSource(realm, source, "<anonymous>");
            // §20.2.1.1.1 CreateDynamicFunction takes the [[Prototype]] from
            // GetPrototypeFromConstructor(newTarget, fallbackProto).
            if (fn.IsObject)
            {
                var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, protoSelector);
                if (!ReferenceEquals(instProto, proto))
                {
                    fn.AsObject.SetPrototypeOf(instProto);
                }
            }

            return fn;
        }, isConstructor: true);
        // §27.3.2, §27.4.2, §27.7.2: these constructors inherit from %Function%.
        ctor.SetPrototypeOf(realm.FunctionConstructor!);

        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: false, enumerable: false, configurable: true));
    }

}

/// <summary>How a generator resume ended; see <see cref="GeneratorIntrinsics.ResumeNext"/>.</summary>
internal enum GeneratorStep
{
    Yield,
    Done,
    Delegated,
}
