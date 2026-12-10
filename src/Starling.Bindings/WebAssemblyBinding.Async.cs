// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Bindings.Streams;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// The asynchronous compile and instantiate steps of the WebAssembly JavaScript Interface.
/// Wasmtime compiles a module off the script thread. Every JavaScript object, the store and
/// every instance stay on the script thread.
/// </summary>
public static partial class WebAssemblyBinding
{
    private const string RefusedCompileMessage =
        "Refused to compile WebAssembly because neither 'unsafe-eval' nor 'wasm-unsafe-eval' is an allowed source of script.";

    private static readonly ConditionalWeakTable<JsRealm, Task> CompileHolds = new();

    /// <summary>Holds the compiles that <paramref name="realm"/> starts from now on until
    /// <paramref name="release"/> completes. Tests use it to keep a compile in flight.</summary>
    internal static void HoldCompiles(JsRealm realm, Task release) => CompileHolds.AddOrUpdate(realm, release);

    /// <summary>[WASM-JS-API] "asynchronously compile a WebAssembly module". A compile in flight
    /// counts as pending fetch work of <paramref name="runtime"/>. When the runtime's page or
    /// worker shuts down first, the result is dropped and the module is released.
    /// <paramref name="stableBytes"/> must be a copy of the bytes that no script can reach.</summary>
    private static JsPromise CompileAsync(
        JsRuntime runtime,
        JsObject moduleProto,
        JsObject compileErrorProto,
        byte[] stableBytes)
    {
        var realm = runtime.Realm;
        var promise = StreamPromises.New(realm);
        var refused = !StringCompilation.AllowsWasm(realm);
        var lifetime = WebSocketBinding.Lifetime(runtime);
        CompileHolds.TryGetValue(realm, out var hold);
        var pending = FetchBinding.TrackFetch(runtime);
        _ = Task.Run(async () =>
        {
            try
            {
                if (hold is not null)
                {
                    await hold.ConfigureAwait(false);
                }

                var outcome = refused ? new WasmCompileOutcome.Failed(RefusedCompileMessage) : CompileNative(stableBytes);

                // Shutdown runs on the script thread, as the posted task does, so the two never race.
                var registration = lifetime.Register(outcome.Release);
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
                {
                    registration.Dispose();
                    if (lifetime.IsCancellationRequested)
                    {
                        outcome.Release();
                        return;
                    }

                    switch (outcome)
                    {
                        case WasmCompileOutcome.Compiled compiled:
                            StreamPromises.Resolve(realm, promise, JsValue.Object(new WasmModuleObject(moduleProto, compiled.Module)));
                            break;
                        case WasmCompileOutcome.Failed failed:
                            StreamPromises.Reject(realm, promise, NewWasmError(compileErrorProto, failed.Message));
                            break;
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
    private static unsafe WasmCompileOutcome CompileNative(byte[] bytes)
    {
        IntPtr module;
        IntPtr error;
        fixed (byte* pointer = &MemoryMarshal.GetArrayDataReference(bytes))
        {
            error = WasmtimeNative.wasmtime_module_new(
                WasmtimeNative.EngineHandle(SharedEngine.Value), pointer, (nuint)bytes.Length, &module);
        }

        return error != IntPtr.Zero
            ? new WasmCompileOutcome.Failed(WasmtimeNative.TakeErrorMessage(error))
            : new WasmCompileOutcome.Compiled(new WasmtimeModuleHandle(module));
    }

    /// <summary>[WASM-JS-API] "asynchronously instantiate a WebAssembly module".
    /// <paramref name="readImports"/> runs now. <paramref name="instantiate"/> runs in a queued
    /// task and gets the linker that <paramref name="readImports"/> returned.</summary>
    private static JsPromise InstantiateAsync(
        JsRuntime runtime,
        Func<WasmtimeLinkerHandle> readImports,
        Func<WasmtimeLinkerHandle, WasmInstanceObject> instantiate)
    {
        var realm = runtime.Realm;
        var promise = StreamPromises.New(realm);
        WasmtimeLinkerHandle linker;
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
        var registration = lifetime.Register(linker.Dispose);
        WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
        {
            registration.Dispose();
            using (linker)
            {
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    StreamPromises.Resolve(realm, promise, JsValue.Object(instantiate(linker)));
                }
                catch (Exception ex)
                {
                    StreamPromises.Reject(realm, promise, RejectionReason(realm, ex));
                }
            }
        }));
        return promise;
    }

    /// <summary>[WASM-JS-API] "instantiate a promise of a module".</summary>
    private static JsPromise InstantiatePromiseOfModule(
        JsRealm realm,
        JsPromise promiseOfModule,
        Func<WasmModuleObject, JsPromise> instantiate)
    {
        var promise = StreamPromises.New(realm);
        StreamPromises.Upon(realm, promiseOfModule, value =>
        {
            var module = (WasmModuleObject)value.AsObject;
            StreamPromises.Upon(realm, instantiate(module),
                instance => StreamPromises.Resolve(realm, promise,
                    JsValue.Object(BuildInstantiateResult(realm, module, (WasmInstanceObject)instance.AsObject))),
                reason => StreamPromises.Reject(realm, promise, reason));
        }, reason => StreamPromises.Reject(realm, promise, reason));
        return promise;
    }

    private static JsValue RejectionReason(JsRealm realm, Exception ex) =>
        ex is JsThrow thrown ? thrown.Value : realm.NewTypeError(ex.Message);

    /// <summary>The result of compiling bytes off the script thread.</summary>
    private abstract record WasmCompileOutcome
    {
        private WasmCompileOutcome()
        {
        }

        /// <summary>Releases a compiled module that no script object took.</summary>
        public abstract void Release();

        public sealed record Compiled(WasmtimeModuleHandle Module) : WasmCompileOutcome
        {
            public override void Release() => Module.Dispose();
        }

        public sealed record Failed(string Message) : WasmCompileOutcome
        {
            public override void Release()
            {
            }
        }
    }
}
