// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>The ShadowRealm constructor and prototype (TC39 ShadowRealm
/// proposal). Only primitives and callables cross the realm boundary; a callable
/// crosses as a wrapped function.</summary>
public static class ShadowRealmCtor
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = new JsObject(realm.ObjectPrototype);

        var ctor = new JsNativeFunction(realm, "ShadowRealm", length: 0,
            (newTarget, args) =>
            {
                if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
                {
                    throw new JsThrow(realm.NewTypeError("Constructor ShadowRealm requires 'new'"));
                }

                var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, proto);
                // §3.1.1 step 3 — the new realm is in the caller's agent, so
                // it shares the Symbol.for registry.
                var child = realm.OwnerRuntime!.CreateRuntimeInSameAgent();
                child.Realm.ConsoleSink = realm.ConsoleSink;
                child.AbortToken = realm.OwnerRuntime.AbortToken;
                // One agent has one job queue: the inner realm's jobs run in
                // the caller realm's queue, each with the inner realm active.
                child.Realm.Microtasks.SetHostScheduler(job => realm.Microtasks.Enqueue(() => InRealm(child.Realm, _ =>
                {
                    job();
                    return JsValue.Undefined;
                })));
                if (realm.ModuleLoader is { } loader)
                {
                    // The constructor publishes the loader on the child realm.
                    _ = new ModuleLoader(child, loader.Host);
                }

                return JsValue.Object(new JsShadowRealm(instProto, child));
            },
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("ShadowRealm"), writable: false, enumerable: false, configurable: true));

        IntrinsicHelpers.DefineMethod(realm, proto, "evaluate", 1, (thisV, args) =>
        {
            var shadow = ThisShadowRealm(realm, thisV);
            var source = args.Length > 0 ? args[0] : JsValue.Undefined;
            if (!source.IsString)
            {
                throw new JsThrow(realm.NewTypeError("ShadowRealm.prototype.evaluate: source text must be a string"));
            }

            return Evaluate(realm, shadow.Runtime, source.AsString);
        });

        IntrinsicHelpers.DefineMethod(realm, proto, "importValue", 2, (thisV, args) =>
        {
            var shadow = ThisShadowRealm(realm, thisV);
            var specifier = AbstractOperations.ToStringJs(realm.ActiveVm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var exportName = args.Length > 1 ? args[1] : JsValue.Undefined;
            if (!exportName.IsString)
            {
                throw new JsThrow(realm.NewTypeError("ShadowRealm.prototype.importValue: export name must be a string"));
            }

            return JsValue.Object(ImportValue(realm, shadow.Runtime, specifier, exportName.AsString, JsVm.CurrentScriptPath));
        });

        realm.GlobalObject.DefineOwnProperty("ShadowRealm",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static JsShadowRealm ThisShadowRealm(JsRealm realm, JsValue thisV)
        => thisV.IsObject && thisV.AsObject is JsShadowRealm shadow
            ? shadow
            : throw new JsThrow(realm.NewTypeError("ShadowRealm method called on incompatible receiver"));

    /// <summary>PerformShadowRealmEval: errors from parsing are SyntaxErrors of
    /// <paramref name="callerRealm"/>; every other abrupt completion becomes a
    /// TypeError of <paramref name="callerRealm"/>, so no object of the inner
    /// realm escapes.</summary>
    private static JsValue Evaluate(JsRealm callerRealm, JsRuntime evalRuntime, string source)
    {
        Chunk chunk;
        try
        {
            // Indirect-eval semantics: `var` lands on the global object, `let` and
            // `const` live only for this call.
            chunk = JsCompiler.CompileForEval(new JsParser(source).ParseProgram(), "<ShadowRealm>");
        }
        catch (JsParseException ex)
        {
            throw new JsThrow(callerRealm.NewSyntaxError(ex.Message));
        }

        JsValue result;
        JsValue? thrown = null;
        try
        {
            result = InRealm(evalRuntime.Realm, vm => vm.RunEval(chunk));
        }
        catch (JsThrow ex)
        {
            result = JsValue.Undefined;
            thrown = ex.Value;
        }

        if (thrown is { } value)
        {
            throw new JsThrow(callerRealm.NewTypeError("ShadowRealm evaluation threw: " + Describe(value)));
        }

        return GetWrappedValue(callerRealm, evalRuntime.Realm, callerRealm, result);
    }

    /// <summary>ShadowRealmImportValue: the returned promise belongs to
    /// <paramref name="callerRealm"/>. It fulfills with the wrapped export and
    /// rejects with a TypeError of <paramref name="callerRealm"/> when loading,
    /// linking or evaluation fails or the export does not exist.</summary>
    private static JsPromise ImportValue(JsRealm callerRealm, JsRuntime evalRuntime, string specifier, string exportName, string? referrer)
    {
        var result = new JsPromise(callerRealm.PromisePrototype);
        var evalRealm = evalRuntime.Realm;
        if (evalRealm.ModuleLoader is not { } loader)
        {
            PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError("ShadowRealm.prototype.importValue: modules are not available"));
            return result;
        }

        // The handler is a function of the caller realm, so it runs with the
        // caller realm as the running execution context, and every abrupt
        // completion, including the existence probe, rejects the result.
        var onFulfilled = new JsNativeFunction(callerRealm, "", 1, (_, args) => InRealm(callerRealm, vm =>
        {
            var ns = args.Length > 0 && args[0].IsObject ? args[0].AsObject : null;
            JsValue? thrown = null;
            try
            {
                if (ns is null || !ns.Has(exportName))
                {
                    PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError($"ShadowRealm.prototype.importValue: module has no export '{exportName}'"));
                    return JsValue.Undefined;
                }

                var value = AbstractOperations.Get(vm, ns, exportName);
                PromiseCtor.Resolve(callerRealm, result, GetWrappedValue(callerRealm, evalRealm, callerRealm, value));
            }
            catch (JsThrow ex)
            {
                thrown = ex.Value;
            }

            if (thrown is { } reason)
            {
                PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError("ShadowRealm.prototype.importValue: cannot read the export: " + Describe(reason)));
            }

            return JsValue.Undefined;
        }), isConstructor: false);
        var onRejected = new JsNativeFunction(callerRealm, "", 1, (_, args) =>
        {
            var reason = args.Length > 0 ? args[0] : JsValue.Undefined;
            PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError("ShadowRealm.prototype.importValue: import failed: " + Describe(reason)));
            return JsValue.Undefined;
        }, isConstructor: false);

        // PerformPromiseThen, not a lookup of `then`: script in the inner
        // realm can replace Promise.prototype.then.
        InRealm(evalRealm, _ =>
        {
            var inner = loader.ImportDynamic(JsValue.String(specifier), JsValue.Undefined, Ast.ImportPhase.Evaluation, referrer);
            return PromiseCtor.PerformPromiseThen(evalRealm, inner, JsValue.Object(onFulfilled), JsValue.Object(onRejected),
                PromiseCtor.NewPromiseCapability(evalRealm));
        });
        return result;
    }

    /// <summary>GetWrappedValue: returns <paramref name="value"/> for a
    /// primitive, and for a callable from <paramref name="fromRealm"/> a new
    /// wrapped function in <paramref name="intoRealm"/>. Any other object
    /// throws a TypeError of <paramref name="errorRealm"/>, the realm of the
    /// running execution context.</summary>
    private static JsValue GetWrappedValue(JsRealm intoRealm, JsRealm fromRealm, JsRealm errorRealm, JsValue value)
    {
        if (!value.IsObject)
        {
            return value;
        }

        if (!AbstractOperations.IsCallable(value))
        {
            throw new JsThrow(errorRealm.NewTypeError("ShadowRealm: only primitives and callables cross the realm boundary"));
        }

        return JsValue.Object(CreateWrappedFunction(intoRealm, fromRealm, errorRealm, value.AsObject));
    }

    /// <summary>WrappedFunctionCreate. A call of the wrapper runs in
    /// <paramref name="callerRealm"/>, the realm the wrapper lives in, so its
    /// errors are that realm's. A failure to create the wrapper is a TypeError
    /// of <paramref name="errorRealm"/>, the realm of the running execution
    /// context.</summary>
    private static JsNativeFunction CreateWrappedFunction(JsRealm callerRealm, JsRealm targetRealm, JsRealm errorRealm, JsObject target)
    {
        var wrapper = new JsNativeFunction(callerRealm, "", 0, (thisV, args) =>
        {
            // A chain of wrappers recurses through native frames only.
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new JsThrow(callerRealm.NewRangeError("Maximum call stack size exceeded"));
            }

            var wrappedArgs = new JsValue[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                wrappedArgs[i] = GetWrappedValue(targetRealm, callerRealm, callerRealm, args[i]);
            }

            var wrappedThis = GetWrappedValue(targetRealm, callerRealm, callerRealm, thisV);
            JsValue result;
            JsValue? thrown = null;
            try
            {
                result = InRealm(targetRealm, vm => AbstractOperations.Call(vm, JsValue.Object(target), wrappedThis, wrappedArgs));
            }
            catch (JsThrow ex)
            {
                // Throw after the catch block: a catch block runs on top of the
                // frames it unwinds, so a chain of wrappers that throws from
                // inside catch blocks overflows the stack.
                result = JsValue.Undefined;
                thrown = ex.Value;
            }

            if (thrown is { } value)
            {
                throw new JsThrow(callerRealm.NewTypeError("wrapped function threw: " + Describe(value)));
            }

            return GetWrappedValue(callerRealm, targetRealm, callerRealm, result);
        }, isConstructor: false);

        try
        {
            InRealm(targetRealm, vm =>
            {
                CopyNameAndLength(vm, wrapper, target);
                return JsValue.Undefined;
            });
        }
        catch (JsThrow)
        {
            throw new JsThrow(errorRealm.NewTypeError("ShadowRealm: cannot read the name or length of the wrapped function"));
        }

        return wrapper;
    }

    /// <summary>CopyNameAndLength with an argument count of 0.</summary>
    private static void CopyNameAndLength(JsVm vm, JsObject wrapper, JsObject target)
    {
        double length = 0;
        if (HasOwn(target, "length"))
        {
            var targetLength = AbstractOperations.Get(vm, target, "length");
            if (targetLength.IsNumber)
            {
                var n = targetLength.AsNumber;
                length = double.IsPositiveInfinity(n)
                    ? n
                    : Math.Max(AbstractOperations.ToIntegerOrInfinity(vm.Realm, targetLength), 0);
            }
        }

        wrapper.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(length), writable: false, enumerable: false, configurable: true));
        var targetName = AbstractOperations.Get(vm, target, "name");
        wrapper.DefineOwnProperty("name",
            PropertyDescriptor.Data(targetName.IsString ? targetName : JsValue.String(""), writable: false, enumerable: false, configurable: true));
    }

    private static bool HasOwn(JsObject obj, string name) => obj.GetOwnPropertyDescriptor(name) is not null;

    /// <summary>Runs <paramref name="body"/> with <paramref name="realm"/> as
    /// the running execution context, so its natives and Proxy traps find a VM.</summary>
    private static JsValue InRealm(JsRealm realm, Func<JsVm, JsValue> body)
        => realm.OwnerRuntime is { } owner
            ? owner.WithActiveVm(vm => JsVm.RunAsActiveOnThread(vm, body))
            : JsVm.RunAsActiveOnThread(realm.ActiveVm!, body);

    /// <summary>The message for the TypeError copy of a value thrown across the
    /// boundary. It reads only an own data property of an ordinary object, so
    /// it runs no script: no getter, no Proxy trap.</summary>
    private static string Describe(JsValue thrown)
    {
        const string fallback = "a non-error value";
        if (!thrown.IsObject || thrown.AsObject is JsProxy)
        {
            return fallback;
        }

        try
        {
            return thrown.AsObject.GetOwnPropertyDescriptor("message") is { IsData: true } desc && desc.Value.IsString
                ? desc.Value.AsString
                : fallback;
        }
        catch (JsThrow)
        {
            return fallback;
        }
    }
}
