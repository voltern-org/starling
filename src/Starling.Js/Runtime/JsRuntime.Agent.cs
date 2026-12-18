// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    /// <summary>The agent's [[CanBlock]] (§9.7): whether <c>Atomics.wait</c> may
    /// suspend the thread that runs this runtime. False by default, as on a
    /// browser's main thread; a host sets it for a worker agent.</summary>
    public bool CanBlock { get; set; }

    /// <summary>HostEnqueueTimeoutJob for hosts without cancellation. The host
    /// runs the job on this runtime's thread once the delay has passed.</summary>
    public Action<Action, TimeSpan>? EnqueueTimeoutJob { get; set; }

    /// <summary>Schedule a job after the given milliseconds and return its cancellation
    /// action. Both run on this agent. Takes precedence over <see cref="EnqueueTimeoutJob"/>.</summary>
    public Func<Action, int, Action>? ScheduleTimeoutJob { get; set; }
}
