// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Bindings.Streams;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// The asynchronous compile and instantiate steps of the WebAssembly JavaScript Interface.
/// The selected backend compiles a module off the script thread. Every JavaScript object, the store and
/// every instance stay on the script thread.
/// </summary>
public static partial class WebAssemblyBinding
{
    private const string RefusedCompileMessage =
        "Refused to compile WebAssembly because neither 'unsafe-eval' nor 'wasm-unsafe-eval' is an allowed source of script.";

    private static readonly ConditionalWeakTable<JsRealm, Func<IDisposable>> OwnerHolds = new();

    /// <summary>Keeps another loop busy, through a hold from <paramref name="hold"/>, until each
    /// compile or instantiation that <paramref name="realm"/> starts has run its task or was dropped.
    /// A worker's page counts its tasks only while they are queued from the page.</summary>
    internal static void HoldOwnerWhileBusy(JsRealm realm, Func<IDisposable> hold) => OwnerHolds.AddOrUpdate(realm, hold);

    /// <summary>[WASM-JS-API] "asynchronously compile a WebAssembly module". A compile in flight
    /// counts as pending fetch work of <paramref name="runtime"/>. When the runtime's page or
    /// worker shuts down first, the result is dropped and the module is released.
    /// <paramref name="stableBytes"/> must be a copy of the bytes that no script can reach.</summary>
    private static JsPromise CompileAsync<TModule>(
        JsRuntime runtime,
        JsObject moduleProto,
        JsObject compileErrorProto,
        byte[] stableBytes,
        Func<byte[], WasmCompileOutcome<TModule>> compile) where TModule : class
    {
        var realm = runtime.Realm;
        var promise = StreamPromises.New(realm);
        var refused = !StringCompilation.AllowsWasm(realm);
        var lifetime = WebSocketBinding.Lifetime(runtime);
        var owner = OwnerHold.Take(realm, lifetime);
        var pending = FetchBinding.TrackFetch(runtime);
        _ = Task.Run(() =>
        {
            try
            {
                var outcome = refused ? new WasmCompileOutcome<TModule>.Failed(RefusedCompileMessage) : compile(stableBytes);

                // Shutdown runs on the script thread, as the posted task does, so the two never race.
                var registration = lifetime.Register(outcome.Release);
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
                {
                    registration.Dispose();
                    try
                    {
                        if (lifetime.IsCancellationRequested)
                        {
                            outcome.Release();
                            return;
                        }

                        switch (outcome)
                        {
                            case WasmCompileOutcome<TModule>.Compiled compiled:
                                StreamPromises.Resolve(realm, promise, JsValue.Object(new WasmModuleObject<TModule>(moduleProto, compiled.Module)));
                                break;
                            case WasmCompileOutcome<TModule>.Failed failed:
                                StreamPromises.Reject(realm, promise, NewWasmError(compileErrorProto, failed.Message));
                                break;
                        }
                    }
                    finally
                    {
                        owner.ReleaseAfterTask(realm);
                    }
                }));
            }
            finally
            {
                pending.Dispose();
            }
        }, CancellationToken.None);
        return promise;
    }

    // Any thread. The engine is shared between threads and lives for the process.
    private static unsafe WasmCompileOutcome<WasmtimeModuleHandle> CompileNative(byte[] bytes)
    {
        IntPtr module;
        IntPtr error;
        fixed (byte* pointer = &MemoryMarshal.GetArrayDataReference(bytes))
        {
            error = WasmtimeNative.wasmtime_module_new(
                WasmtimeNative.EngineHandle(SharedEngine.Value), pointer, (nuint)bytes.Length, &module);
        }

        return error != IntPtr.Zero
            ? new WasmCompileOutcome<WasmtimeModuleHandle>.Failed(WasmtimeNative.TakeErrorMessage(error))
            : new WasmCompileOutcome<WasmtimeModuleHandle>.Compiled(new WasmtimeModuleHandle(module, bytes));
    }

    /// <summary>[WASM-JS-API] "asynchronously instantiate a WebAssembly module".
    /// <paramref name="readImports"/> runs now. <paramref name="instantiate"/> runs in a queued
    /// task and gets the linker that <paramref name="readImports"/> returned.</summary>
    private static JsPromise InstantiateAsync<TImports>(
        JsRuntime runtime,
        Func<TImports> readImports,
        Func<TImports, WasmInstanceObject> instantiate) where TImports : class
    {
        var realm = runtime.Realm;
        var promise = StreamPromises.New(realm);
        TImports linker;
        try
        {
            linker = readImports();
        }
        catch (Exception ex)
        {
            StreamPromises.Reject(realm, promise, RejectionReason(realm, ex));
            return promise;
        }

        var lifetime = WebSocketBinding.Lifetime(runtime);
        var owner = OwnerHold.Take(realm, lifetime);
        var resource = linker as IDisposable;
        var registration = resource is null ? default : lifetime.Register(resource.Dispose);
        WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
        {
            registration.Dispose();
            using (resource)
            {
                try
                {
                    if (!lifetime.IsCancellationRequested)
                    {
                        StreamPromises.Resolve(realm, promise, JsValue.Object(instantiate(linker)));
                    }
                }
                catch (Exception ex)
                {
                    StreamPromises.Reject(realm, promise, RejectionReason(realm, ex));
                }
                finally
                {
                    owner.ReleaseAfterTask(realm);
                }
            }
        }));
        return promise;
    }

    /// <summary>[WASM-JS-API] "instantiate a promise of a module".</summary>
    private static JsPromise InstantiatePromiseOfModule<TModule>(
        JsRealm realm,
        JsPromise promiseOfModule,
        Func<WasmModuleObject<TModule>, JsPromise> instantiate) where TModule : class
    {
        var promise = StreamPromises.New(realm);
        StreamPromises.Upon(realm, promiseOfModule, value =>
        {
            var module = (WasmModuleObject<TModule>)value.AsObject;
            StreamPromises.Upon(realm, instantiate(module),
                instance => StreamPromises.Resolve(realm, promise,
                    JsValue.Object(BuildInstantiateResult(realm, module, (WasmInstanceObject)instance.AsObject))),
                reason => StreamPromises.Reject(realm, promise, reason));
        }, reason => StreamPromises.Reject(realm, promise, reason));
        return promise;
    }

    private static JsValue RejectionReason(JsRealm realm, Exception ex) =>
        ex is JsThrow thrown ? thrown.Value : realm.NewTypeError(ex.Message);

    /// <summary>A hold from <see cref="HoldOwnerWhileBusy"/>. It ends once: after the task that
    /// settles the promise and that task's microtasks, or when the realm's lifetime ends.</summary>
    private sealed class OwnerHold
    {
        private static readonly OwnerHold None = new(null, CancellationToken.None);

        private IDisposable? _hold;
        private readonly CancellationTokenRegistration _shutdown;

        private OwnerHold(IDisposable? hold, CancellationToken lifetime)
        {
            _hold = hold;
            _shutdown = hold is null ? default : lifetime.Register(Release);
        }

        public static OwnerHold Take(JsRealm realm, CancellationToken lifetime) =>
            OwnerHolds.TryGetValue(realm, out var hold) ? new OwnerHold(hold(), lifetime) : None;

        public void ReleaseAfterTask(JsRealm realm)
        {
            if (Volatile.Read(ref _hold) is not null)
            {
                WindowEventLoop.Post(realm, Release);
            }
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref _hold, null) is { } hold)
            {
                _shutdown.Unregister();
                hold.Dispose();
            }
        }
    }
}
