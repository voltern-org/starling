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
                // One agent has one job queue: the inner realm's jobs run in
                // the caller realm's queue, each with the inner realm active.
                child.Realm.Microtasks.SetHostScheduler(job => realm.Microtasks.Enqueue(() => child.WithActiveVm(_ =>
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
        try
        {
            result = evalRuntime.WithActiveVm(vm => vm.RunEval(chunk));
        }
        catch (JsThrow ex)
        {
            throw new JsThrow(callerRealm.NewTypeError("ShadowRealm evaluation threw: " + Describe(ex.Value)));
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

        var onFulfilled = new JsNativeFunction(evalRealm, "", 1, (_, args) =>
        {
            var ns = args.Length > 0 && args[0].IsObject ? args[0].AsObject : null;
            if (ns is null || !ns.Has(exportName))
            {
                PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError($"ShadowRealm.prototype.importValue: module has no export '{exportName}'"));
                return JsValue.Undefined;
            }

            try
            {
                var value = AbstractOperations.Get(evalRealm.ActiveVm, ns, exportName);
                PromiseCtor.Resolve(callerRealm, result, GetWrappedValue(callerRealm, evalRealm, callerRealm, value));
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(callerRealm, result, ex.Value);
            }

            return JsValue.Undefined;
        }, isConstructor: false);
        var onRejected = new JsNativeFunction(evalRealm, "", 1, (_, args) =>
        {
            var reason = args.Length > 0 ? args[0] : JsValue.Undefined;
            PromiseCtor.Reject(callerRealm, result, callerRealm.NewTypeError("ShadowRealm.prototype.importValue: import failed: " + Describe(reason)));
            return JsValue.Undefined;
        }, isConstructor: false);

        InRealm(evalRealm, vm =>
        {
            var inner = loader.ImportDynamic(JsValue.String(specifier), JsValue.Undefined, Ast.ImportPhase.Evaluation, referrer);
            var then = AbstractOperations.Get(vm, inner, "then");
            return AbstractOperations.Call(vm, then, JsValue.Object(inner), [JsValue.Object(onFulfilled), JsValue.Object(onRejected)]);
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

        return JsValue.Object(CreateWrappedFunction(intoRealm, fromRealm, value.AsObject));
    }

    /// <summary>WrappedFunctionCreate. A TypeError from the wrapper is always
    /// one of <paramref name="callerRealm"/>, the realm the wrapper lives in.</summary>
    private static JsNativeFunction CreateWrappedFunction(JsRealm callerRealm, JsRealm targetRealm, JsObject target)
    {
        var wrapper = new JsNativeFunction(callerRealm, "", 0, (thisV, args) =>
        {
            var wrappedArgs = new JsValue[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                wrappedArgs[i] = GetWrappedValue(targetRealm, callerRealm, callerRealm, args[i]);
            }

            var wrappedThis = GetWrappedValue(targetRealm, callerRealm, callerRealm, thisV);
            JsValue result;
            try
            {
                result = InRealm(targetRealm, vm => AbstractOperations.Call(vm, JsValue.Object(target), wrappedThis, wrappedArgs));
            }
            catch (JsThrow ex)
            {
                throw new JsThrow(callerRealm.NewTypeError("wrapped function threw: " + Describe(ex.Value)));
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
            throw new JsThrow(callerRealm.NewTypeError("ShadowRealm: cannot read the name or length of the wrapped function"));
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
            ? owner.WithActiveVm(body)
            : body(realm.ActiveVm!);

    private static string Describe(JsValue thrown)
        => thrown.IsObject && thrown.AsObject.Get("message") is { IsString: true } message
            ? message.AsString
            : "a non-error value";
}
