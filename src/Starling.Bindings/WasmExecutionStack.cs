// SPDX-License-Identifier: Apache-2.0

using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// The native stack that WebAssembly runs on. When a call enters a store that has no call
/// active, Wasmtime sets the store's stack limit to the thread's stack pointer minus
/// <see cref="MaximumWasmStackSize"/>. A nested call keeps that limit. The limit is valid
/// only on the thread that set it, and only while that thread has that much stack below
/// the entry, plus room for the host frames of an import that wasm calls at the limit.
/// So every call runs on a thread whose stack bounds Starling knows, and a store is
/// entered on one thread until its outermost call returns.
/// </summary>
internal static unsafe class WasmExecutionStack
{
    /// <summary>Wasmtime's <c>max_wasm_stack</c>. Host frames between a store's outermost
    /// entry and a nested entry count against it too.</summary>
    public const int MaximumWasmStackSize = 2 * 1024 * 1024;

    private const int ThreadStackSize = 16 * 1024 * 1024;

    // Below Wasmtime's limit: an import's host frames down to the point where script's own
    // stack check throws, and Wasmtime's trap handling. It also covers the frames above the
    // address that marks the thread's top and a guard page inside the thread's stack size.
    private const int HostStackReserve = 1024 * 1024;

    // The lowest address this thread's stack may reach, on a thread that Run started.
    // Zero on any other thread.
    [ThreadStatic]
    private static nuint t_floor;

    /// <summary>Runs <paramref name="action"/> on this thread when Run started it, and
    /// otherwise on a new thread while this one waits. A thread change while a store has a
    /// call active would leave Wasmtime checking against another thread's stack.</summary>
    public static T Run<T>(JsRealm realm, Func<T> action)
    {
        if (t_floor != 0)
        {
            return action();
        }

        var runtime = realm.OwnerRuntime
            ?? throw new InvalidOperationException("A WebAssembly call ran in a realm without a runtime.");
        return runtime.RunOnDedicatedThread(() => RunOnNewThread(action), ThreadStackSize, "Starling Wasmtime invocation");
    }

    private static T RunOnNewThread<T>(Func<T> action)
    {
        byte top;
        t_floor = (nuint)(&top) - ThreadStackSize;
        try
        {
            return action();
        }
        finally
        {
            t_floor = 0;
        }
    }

    /// <summary>Whether this thread has room for a native call into a store. An outermost
    /// call needs room for Wasmtime's whole limit below this frame. A nested call needs room
    /// only for host frames, because the limit set by the outermost call stays in force.</summary>
    /// <exception cref="InvalidOperationException">Run did not start this thread.</exception>
    public static bool HasRoomForCall(bool outermost)
    {
        if (t_floor == 0)
        {
            throw new InvalidOperationException("WebAssembly ran on a thread whose stack Starling does not know.");
        }

        byte here;
        var stackPointer = (nuint)(&here);
        var needed = (nuint)(outermost ? MaximumWasmStackSize + HostStackReserve : HostStackReserve);
        return stackPointer > t_floor && stackPointer - t_floor >= needed;
    }
}
