// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// High Resolution Time 3, Performance Timeline 2, User Timing 3 and
/// Navigation and Resource Timing: the window's <c>performance</c> object.
/// </summary>
/// <remarks>
/// <c>now()</c> reads the page clock that requestAnimationFrame timestamps and
/// timers also use. The time origin is the navigation start, so the fetch
/// milestones of the navigation entry come before the first script runs.
/// </remarks>
public static partial class PerformanceBinding
{
    private static readonly ConditionalWeakTable<JsRealm, StrongBox<Action<Action>>> TaskQueues = new();
    private static readonly ConditionalWeakTable<JsRealm, WindowPerformance> Performances = new();

    /// <summary>Routes performance observer tasks (Performance Timeline 2 §5.3)
    /// to <paramref name="queueTask"/>, such as the realm's event loop.</summary>
    internal static void UseTaskQueue(JsRealm realm, Action<Action> queueTask) =>
        TaskQueues.AddOrUpdate(realm, new StrongBox<Action<Action>>(queueTask));

    /// <summary>The realm's performance object, or null before <see cref="Install"/>.</summary>
    internal static WindowPerformance? For(JsRealm realm) => Performances.TryGetValue(realm, out var performance) ? performance : null;

    /// <summary>Installs <c>performance</c> unless the global already has one.</summary>
    /// <param name="runtime">The window's runtime.</param>
    /// <param name="wallClockMs">The wall clock, in milliseconds since the Unix epoch.</param>
    /// <param name="monotonicNowMs">The page clock in milliseconds after the
    /// navigation start. Null uses a stopwatch.</param>
    /// <param name="navigation">The navigation that created the document.</param>
    /// <param name="documentUrl">The document's address.</param>
    public static void Install(JsRuntime runtime, Func<double> wallClockMs, Func<double>? monotonicNowMs,
        NavigationTiming navigation, string documentUrl)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(wallClockMs);

        var realm = runtime.Realm;
        if (realm.GlobalObject.HasOwn("performance"))
        {
            return;
        }

        // Observer tasks go to the event loop that TimersBinding registers;
        // before that, to the microtask queue.
        var performance = new WindowPerformance(wallClockMs(), monotonicNowMs, navigation, documentUrl, task =>
        {
            if (TaskQueues.TryGetValue(realm, out var queue))
            {
                queue.Value!(task);
            }
            else
            {
                realm.Microtasks.Enqueue(task);
            }
        });
        Performances.AddOrUpdate(realm, performance);

        EventTargetBinding.Install(realm);
        PerformanceTimelineBindings.Install(realm, performance.Timeline);
        IdlInterfaces.RegisterWrapper<WindowPerformance>(realm, (prototype, implementation) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            var events = new InMemoryEventTarget();
            EventTargetBinding.BindWrapper(wrapper, events);
            performance.Timeline.ResourceTimingBufferFull = () =>
                events.DispatchEvent(new Event("resourcetimingbufferfull") { IsTrusted = true });
            return wrapper;
        });
        Generated.DeclarativeMembersGenerated.Install(realm, "PerformanceNavigation");

        realm.GlobalObject.DefineOwnProperty("performance",
            PropertyDescriptor.Data(IdlInterfaces.Wrap(realm, performance), writable: true, enumerable: true, configurable: true));
    }

    /// <summary>Installs <c>performance</c> in a worker. The time origin is the
    /// worker's start, and the window-only <c>timing</c> and <c>navigation</c>
    /// attributes are absent.</summary>
    /// <param name="runtime">The worker's runtime.</param>
    /// <param name="wallClockMs">The wall clock, in milliseconds since the Unix epoch.</param>
    /// <param name="monotonicNowMs">The worker clock in milliseconds after its start.</param>
    /// <param name="workerUrl">The worker's script address.</param>
    public static void InstallWorker(JsRuntime runtime, Func<double> wallClockMs, Func<double> monotonicNowMs, string workerUrl)
    {
        Install(runtime, wallClockMs, monotonicNowMs, NavigationTiming.StartNow(NavigationTimingType.Navigate), workerUrl);
        var prototype = IdlInterfaces.ExistingPrototype(runtime.Realm, "Performance");
        prototype.Delete("timing");
        prototype.Delete("navigation");
        WorkerRealms.AddOrUpdate(runtime.Realm, new object());
        AttachResourceTimings(runtime.Realm, document: null);
    }

    private static readonly ConditionalWeakTable<JsRealm, object> WorkerRealms = new();

    internal static bool IsWorker(JsRealm realm) => WorkerRealms.TryGetValue(realm, out _);
}
