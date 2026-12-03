// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

internal enum DisposeHint : byte
{
    Unknown = 0,
    Sync,
    Async,
}

/// <summary>
/// Explicit resource management DisposeCapability: the resource stack of one
/// scope. <c>DisposableStack</c>, <c>AsyncDisposableStack</c> and the
/// <c>using</c> desugar share it.
/// </summary>
internal sealed class DisposeCapability
{
    internal readonly record struct Resource(JsValue Value, DisposeHint Hint, JsValue Method);

    private List<Resource> _stack = [];

    /// <summary>AddDisposableResource(cap, V, hint). Null and undefined are
    /// skipped for <see cref="DisposeHint.Sync"/> and recorded with no method
    /// for <see cref="DisposeHint.Async"/>.</summary>
    internal void AddResource(JsRealm realm, JsValue value, DisposeHint hint)
    {
        if (value.IsNullish)
        {
            if (hint == DisposeHint.Async)
            {
                _stack.Add(new Resource(JsValue.Undefined, hint, JsValue.Undefined));
            }

            return;
        }

        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("A disposable resource must be an object"));
        }

        var method = GetDisposeMethod(realm, value, hint);
        if (method.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError(hint == DisposeHint.Async
                ? "The resource has no [Symbol.asyncDispose] or [Symbol.dispose] method"
                : "The resource has no [Symbol.dispose] method"));
        }

        _stack.Add(new Resource(value, hint, method));
    }

    /// <summary>AddDisposableResource(cap, undefined, hint, method).</summary>
    internal void AddCallback(JsValue method, DisposeHint hint)
        => _stack.Add(new Resource(JsValue.Undefined, hint, method));

    /// <summary>Moves the resources to a new capability and leaves this one empty.</summary>
    internal DisposeCapability Move()
    {
        var moved = new DisposeCapability { _stack = _stack };
        _stack = [];
        return moved;
    }

    /// <summary>Synchronous DisposeResources. <paramref name="error"/> is the
    /// scope's thrown value, or null for a normal completion. Throws the final
    /// error, if any.</summary>
    internal void DisposeSync(JsRealm realm, JsValue? error)
    {
        var stack = _stack;
        _stack = [];
        for (var i = stack.Count - 1; i >= 0; i--)
        {
            var r = stack[i];
            if (r.Method.IsUndefined)
            {
                continue;
            }

            try
            {
                AbstractOperations.Call(realm.ActiveVm, r.Method, r.Value, []);
            }
            catch (JsThrow ex)
            {
                error = Suppress(realm, error, ex.Value);
            }
        }

        if (error is { } final)
        {
            throw new JsThrow(final);
        }
    }

    /// <summary>Starts DisposeResources with Await and leaves this capability
    /// empty. <paramref name="error"/> is as in <see cref="DisposeSync"/>.</summary>
    internal AsyncDisposal BeginAsync(JsRealm realm, JsValue? error)
    {
        var stack = _stack;
        _stack = [];
        return new AsyncDisposal(realm, stack, error);
    }

    /// <summary>DisposeResources with Await and a normal completion, driven by
    /// <see cref="NativeAwait"/>. The promise fulfils with undefined or rejects
    /// with the final error.</summary>
    internal JsPromise DisposeAsync(JsRealm realm)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        Drive(realm, BeginAsync(realm, error: null), promise);
        return promise;
    }

    private static void Drive(JsRealm realm, AsyncDisposal disposal, JsPromise promise)
    {
        // A loop, not recursion: an abrupt Await throws on this stack, and any
        // number of resources may do so in a row.
        while (disposal.Next() is { } awaited)
        {
            try
            {
                NativeAwait.Await(realm, awaited, _ => Drive(realm, disposal, promise), reason =>
                {
                    disposal.Reject(reason);
                    Drive(realm, disposal, promise);
                });
                return;
            }
            catch (JsThrow ex)
            {
                disposal.Reject(ex.Value);
            }
        }

        if (disposal.Error is { } final)
        {
            PromiseCtor.Reject(realm, promise, final);
        }
        else
        {
            PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
        }
    }

    private static JsValue Suppress(JsRealm realm, JsValue? error, JsValue thrown)
        => error is { } pending ? SuppressedErrorCtor.Create(realm, thrown, pending) : thrown;

    private static JsValue GetDisposeMethod(JsRealm realm, JsValue value, DisposeHint hint)
    {
        var vm = realm.ActiveVm;
        if (hint == DisposeHint.Sync)
        {
            return AbstractOperations.GetMethod(vm, value, SymbolCtor.Dispose);
        }

        var method = AbstractOperations.GetMethod(vm, value, SymbolCtor.AsyncDispose);
        if (!method.IsUndefined)
        {
            return method;
        }

        var syncMethod = AbstractOperations.GetMethod(vm, value, SymbolCtor.Dispose);
        if (syncMethod.IsUndefined)
        {
            return syncMethod;
        }

        // The wrapper calls the sync method and returns a promise for undefined,
        // so a throw becomes a rejection that DisposeResources awaits.
        return JsValue.Object(new JsNativeFunction(realm, "", 0, (thisV, _) =>
        {
            var p = new JsPromise(realm.PromisePrototype);
            try
            {
                AbstractOperations.Call(realm.ActiveVm, syncMethod, thisV, []);
                PromiseCtor.Resolve(realm, p, JsValue.Undefined);
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(realm, p, ex.Value);
            }

            return JsValue.Object(p);
        }, isConstructor: false));
    }

    /// <summary>The DisposeResources loop with Await, run one Await at a time.
    /// The caller awaits each value <see cref="Next"/> returns and reports a
    /// rejection to <see cref="Reject"/>.</summary>
    internal sealed class AsyncDisposal(JsRealm realm, List<Resource> stack, JsValue? error)
    {
        private int _index = stack.Count - 1;
        private bool _needsAwait;
        private bool _hasAwaited;

        /// <summary>The completion so far: the pending error, or null.</summary>
        internal JsValue? Error => error;

        /// <summary>Runs the loop to the next Await and returns the value to
        /// await, or null when the loop has ended.</summary>
        internal JsValue? Next()
        {
            while (_index >= 0)
            {
                var r = stack[_index];
                if (r.Hint == DisposeHint.Sync && _needsAwait && !_hasAwaited)
                {
                    _needsAwait = false;
                    return JsValue.Undefined;
                }

                _index--;
                if (r.Method.IsUndefined)
                {
                    _needsAwait = true;
                    continue;
                }

                try
                {
                    var result = AbstractOperations.Call(realm.ActiveVm, r.Method, r.Value, []);
                    if (r.Hint == DisposeHint.Async)
                    {
                        _hasAwaited = true;
                        return result;
                    }
                }
                catch (JsThrow ex)
                {
                    error = Suppress(realm, error, ex.Value);
                }
            }

            if (_needsAwait && !_hasAwaited)
            {
                _needsAwait = false;
                return JsValue.Undefined;
            }

            return null;
        }

        /// <summary>The awaited value rejected with <paramref name="reason"/>.</summary>
        internal void Reject(JsValue reason) => error = Suppress(realm, error, reason);
    }
}

internal enum DisposeOp : byte
{
    Unknown = 0,

    /// <summary>() → opaque scope object.</summary>
    NewScope,

    /// <summary>(scope, value, isAsync) → undefined. Throws TypeError.</summary>
    Add,

    /// <summary>(scope, hasError, error) → undefined. Throws the final error.</summary>
    Dispose,

    /// <summary>(scope, hasError, error) → the next value to await, or the
    /// scope itself when disposal has ended; throws the final error then. The
    /// first call takes the scope body's completion; later calls ignore it.</summary>
    DisposeAsyncNext,

    /// <summary>(scope, reason) → undefined. The awaited value rejected.</summary>
    DisposeAsyncReject,
}

/// <summary>JS-callable bridge for the <c>using</c> desugar. One cached
/// function per realm and op. This class installs them nowhere.</summary>
internal static class DisposeOps
{
    private sealed class Scope() : JsObject(null)
    {
        internal DisposeCapability Capability { get; } = new();

        internal DisposeCapability.AsyncDisposal? Disposal { get; set; }
    }

    internal static JsNativeFunction Get(JsRealm realm, DisposeOp op)
    {
        ArgumentNullException.ThrowIfNull(realm);
        return realm.DisposeOpFunctions[(int)op] ??= Create(realm, op);
    }

    private static JsNativeFunction Create(JsRealm realm, DisposeOp op) => op switch
    {
        DisposeOp.NewScope => new JsNativeFunction(realm, "", 0,
            (_, _) => JsValue.Object(new Scope()), isConstructor: false),
        DisposeOp.Add => new JsNativeFunction(realm, "", 3, (_, args) =>
        {
            ScopeOf(realm, args).Capability.AddResource(realm, Arg(args, 1),
                JsValue.ToBoolean(Arg(args, 2)) ? DisposeHint.Async : DisposeHint.Sync);
            return JsValue.Undefined;
        }, isConstructor: false),
        DisposeOp.Dispose => new JsNativeFunction(realm, "", 3, (_, args) =>
        {
            ScopeOf(realm, args).Capability.DisposeSync(realm, ErrorOf(args));
            return JsValue.Undefined;
        }, isConstructor: false),
        DisposeOp.DisposeAsyncNext => new JsNativeFunction(realm, "", 3, (_, args) =>
        {
            var scope = ScopeOf(realm, args);
            scope.Disposal ??= scope.Capability.BeginAsync(realm, ErrorOf(args));
            if (scope.Disposal.Next() is { } awaited)
            {
                return awaited;
            }

            return scope.Disposal.Error is { } final ? throw new JsThrow(final) : JsValue.Object(scope);
        }, isConstructor: false),
        DisposeOp.DisposeAsyncReject => new JsNativeFunction(realm, "", 2, (_, args) =>
        {
            var scope = ScopeOf(realm, args);
            if (scope.Disposal is null)
            {
                throw new JsThrow(realm.NewTypeError("Invalid dispose scope"));
            }

            scope.Disposal.Reject(Arg(args, 1));
            return JsValue.Undefined;
        }, isConstructor: false),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static JsValue Arg(JsValue[] args, int i) => args.Length > i ? args[i] : JsValue.Undefined;

    /// <summary>Converts the (hasError, error) pair from the desugar.</summary>
    private static JsValue? ErrorOf(JsValue[] args) => JsValue.ToBoolean(Arg(args, 1)) ? Arg(args, 2) : null;

    private static Scope ScopeOf(JsRealm realm, JsValue[] args)
        => args.Length > 0 && args[0].IsObject && args[0].AsObject is Scope s
            ? s
            : throw new JsThrow(realm.NewTypeError("Invalid dispose scope"));
}
