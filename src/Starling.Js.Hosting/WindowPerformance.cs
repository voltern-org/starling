// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;

namespace Starling.Js.Hosting;

/// <summary>High Resolution Time 3 §3: the <c>Performance</c> object of a window.</summary>
public sealed class WindowPerformance
{
    private readonly Func<double> _now;

    /// <summary>Creates the object and the navigation entry of a document.</summary>
    /// <param name="wallClockMilliseconds">The wall clock now, in milliseconds since the Unix epoch.</param>
    /// <param name="monotonicMilliseconds">The page clock, in milliseconds after the
    /// navigation start. Null uses a <see cref="Stopwatch"/> from the navigation start.</param>
    /// <param name="navigation">The measured navigation.</param>
    /// <param name="documentUrl">The document's address, the navigation entry's name.</param>
    /// <param name="queueTask">Queues a performance observer task.</param>
    public WindowPerformance(double wallClockMilliseconds, Func<double>? monotonicMilliseconds, NavigationTiming navigation,
        string documentUrl, Action<Action> queueTask)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(documentUrl);
        if (monotonicMilliseconds is null)
        {
            // A document without a fetch starts its clock here, as the script
            // session does with its event loop.
            var origin = navigation.Fetch is null ? Stopwatch.GetTimestamp() : navigation.Start;
            _now = () => Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
            TimeOrigin = wallClockMilliseconds - (navigation.Fetch is null ? 0 : _now());
        }
        else
        {
            _now = monotonicMilliseconds;
            TimeOrigin = wallClockMilliseconds - _now();
        }

        Timeline = new PerformanceTimeline(this, queueTask);
        NavigationEntry = new PerformanceNavigationTiming(documentUrl, navigation, Timeline.NavigationId);
        Timing = new PerformanceTiming(NavigationEntry, TimeOrigin);
        Navigation = new PerformanceNavigation(navigation);
    }

    /// <summary>Milliseconds since the Unix epoch at the navigation start.</summary>
    public double TimeOrigin { get; }

    public PerformanceTimeline Timeline { get; }

    public PerformanceNavigationTiming NavigationEntry { get; }

    public PerformanceTiming Timing { get; }

    public PerformanceNavigation Navigation { get; }

    public double Now() => _now();

    public void ClearMarks(string? markName) => Timeline.ClearMarks(markName);

    public void ClearMeasures(string? measureName) => Timeline.ClearMeasures(measureName);

    public void ClearResourceTimings() => Timeline.ClearResourceTimings();

    public void SetResourceTimingBufferSize(int maxSize) => Timeline.SetResourceTimingBufferSize(unchecked((uint)maxSize));
}
