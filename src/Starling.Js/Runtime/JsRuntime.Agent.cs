// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    /// <summary>The agent's [[CanBlock]] (§9.7): whether <c>Atomics.wait</c> may
    /// suspend the thread that runs this runtime. False by default, as on a
    /// browser's main thread; a host sets it for a worker agent.</summary>
    public bool CanBlock { get; set; }

    /// <summary>HostEnqueueTimeoutJob: the host runs the job on this runtime's
    /// thread once the delay has passed. The engine may call it from any thread
    /// that shares memory with this runtime. When null, a timed
    /// <c>Atomics.waitAsync</c> never times out.</summary>
    public Action<Action, TimeSpan>? EnqueueTimeoutJob { get; set; }
}
