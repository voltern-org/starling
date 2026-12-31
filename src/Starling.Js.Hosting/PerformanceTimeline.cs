// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Dom;
using Starling.Net.Http;

namespace Starling.Js.Hosting;

/// <summary>Performance Timeline 2 §3. <see cref="Detail"/> holds a script
/// value owned by the bindings; this module never reads it.</summary>
public class PerformanceEntry
{
    private readonly double _duration;

    internal PerformanceEntry(string name, string entryType, double startTime, double duration, object? detail, long navigationId)
    {
        Name = name;
        EntryType = entryType;
        StartTime = startTime;
        _duration = duration;
        Detail = detail;
        NavigationId = navigationId;
    }

    public string Name { get; }
    public string EntryType { get; }
    public double StartTime { get; }
    public virtual double Duration => _duration;
    public object? Detail { get; }

    /// <summary>The current navigation id of the global when the entry was created.</summary>
    public long NavigationId { get; }
}

public sealed class PerformanceMark : PerformanceEntry
{
    internal PerformanceMark(string name, double startTime, object? detail, long navigationId)
        : base(name, "mark", startTime, 0, detail, navigationId)
    {
    }
}

public sealed class PerformanceMeasure : PerformanceEntry
{
    internal PerformanceMeasure(string name, double startTime, double duration, object? detail, long navigationId)
        : base(name, "measure", startTime, duration, detail, navigationId)
    {
    }
}

public sealed class PerformanceObserverEntryList(IReadOnlyList<PerformanceEntry> entries)
{
    public IReadOnlyList<PerformanceEntry> GetEntries() => PerformanceTimeline.Filter(entries, null, null);
    public IReadOnlyList<PerformanceEntry> GetEntriesByType(string type) => PerformanceTimeline.Filter(entries, null, type);
    public IReadOnlyList<PerformanceEntry> GetEntriesByName(string name, string? type) => PerformanceTimeline.Filter(entries, name, type);
}

/// <summary>Performance Timeline 2 §4. The bindings attach the callback.</summary>
public sealed class PerformanceObserver
{
    private enum ObserverType { Undefined, Single, Multiple }

    private ObserverType _type;
    private readonly List<PerformanceEntry> _buffer = [];
    internal readonly HashSet<string> Types = new(StringComparer.Ordinal);
    internal bool RequiresDroppedEntries;

    internal void Append(PerformanceEntry entry) => _buffer.Add(entry);

    public IReadOnlyList<PerformanceEntry> TakeRecords()
    {
        var copy = _buffer.ToArray();
        _buffer.Clear();
        return copy;
    }

    /// <summary>§4.2 steps 4–7, after the caller checked the dictionary
    /// members. Returns false when this call registers no type.</summary>
    /// <exception cref="DomException">InvalidModificationError: the calls mix
    /// <c>entryTypes</c> and <c>type</c>.</exception>
    public bool Observe(PerformanceTimeline timeline, IReadOnlyList<string>? entryTypes, string? type, bool buffered)
    {
        // Completed requests precede this registration, even if the event
        // loop has not reached their notification task yet.
        timeline.CollectResourceTimings?.Invoke();
        if (_type == ObserverType.Undefined)
        {
            _type = entryTypes is not null ? ObserverType.Multiple : ObserverType.Single;
        }
        if ((_type == ObserverType.Single) != (entryTypes is null))
        {
            throw DomException.Create("InvalidModificationError", "PerformanceObserver.observe: an observer takes either entryTypes or type, not both.");
        }

        RequiresDroppedEntries = true;
        if (entryTypes is not null)
        {
            var supported = entryTypes.Where(PerformanceTimeline.SupportedEntryTypeSet.Contains).ToArray();
            if (supported.Length == 0)
            {
                return false;
            }

            Types.Clear();
            Types.UnionWith(supported);
            timeline.Register(this);
            return true;
        }

        if (!PerformanceTimeline.SupportedEntryTypeSet.Contains(type!))
        {
            return false;
        }

        Types.Add(type!);
        timeline.Register(this);
        if (buffered)
        {
            _buffer.AddRange(timeline.Entries.Where(e => e.EntryType == type));
            timeline.QueueObserverTask();
        }

        return true;
    }

    internal void Clear()
    {
        _buffer.Clear();
        Types.Clear();
    }
}

/// <summary>The performance entry buffer and registered observers of one
/// global object (Performance Timeline 2 §2), with User Timing 3 marks and
/// measures and the Navigation Timing 2 entry.</summary>
public sealed class PerformanceTimeline(WindowPerformance clock, Action<Action> queueTask)
{
    /// <summary>The entry types the engine produces, in alphabetical order.</summary>
    public static IReadOnlyList<string> SupportedEntryTypes { get; } = ["mark", "measure", "navigation", "resource"];

    internal static readonly FrozenSet<string> SupportedEntryTypeSet = SupportedEntryTypes.ToFrozenSet(StringComparer.Ordinal);

    // User Timing 3 §4.1 step 1.1: the PerformanceTiming attribute names.
    private static readonly FrozenSet<string> TimingAttributes = PerformanceTiming.AttributeNames.ToFrozenSet(StringComparer.Ordinal);

    private readonly List<PerformanceEntry> _entries = [];
    private readonly List<PerformanceObserver> _observers = [];
    private bool _taskQueued;
    private uint _resourceLimit = 250;
    private uint _resourceCount;
    private int _droppedResources;
    private Queue<PerformanceResourceTiming>? _pendingResources;

    internal IReadOnlyList<PerformanceEntry> Entries => _entries;

    /// <summary>Collects completed network requests on this global's thread.</summary>
    public Action? CollectResourceTimings { get; set; }

    /// <summary>True while an observer task is queued and not yet run.</summary>
    public bool HasPendingDelivery => _taskQueued || _pendingResources is not null;

    /// <summary>Dispatches a resourcetimingbufferfull event at the Performance object.</summary>
    public Action? ResourceTimingBufferFull { get; set; }

    /// <summary>Called once per observer with entries in the observer task:
    /// the observer, its records and the dropped-entries count (null after the
    /// first delivery).</summary>
    public Action<PerformanceObserver, PerformanceObserverEntryList, int?>? Deliver { get; set; }

    public double Now() => clock.Now();

    /// <summary>Performance Timeline 2 §3: the current navigation id, a random
    /// integer from 100 to 10000.</summary>
    public long NavigationId { get; } = Random.Shared.Next(100, 10001);

    /// <summary>User Timing 3 §4.1: a mark that is not stored.</summary>
    /// <exception cref="DomException">SyntaxError: the name is a
    /// PerformanceTiming attribute.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The start time is
    /// negative (TypeError).</exception>
    public PerformanceMark CreateMark(string name, double? startTime, object? detail)
    {
        if (TimingAttributes.Contains(name))
        {
            throw DomException.Create("SyntaxError", $"'{name}' is a PerformanceTiming attribute name.");
        }
        if (startTime < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startTime), "PerformanceMark: startTime must not be negative.");
        }

        return new PerformanceMark(name, startTime ?? clock.Now(), detail, NavigationId);
    }

    /// <summary>User Timing 3 §3.1.1: create and queue a mark.</summary>
    public PerformanceMark Mark(string name, double? startTime, object? detail)
    {
        var mark = CreateMark(name, startTime, detail);
        Queue(mark);
        return mark;
    }

    /// <summary>A measure start or end: a mark name or a time.</summary>
    public readonly record struct TimePoint(string? MarkName, double Time)
    {
        public static TimePoint Mark(string name) => new(name, 0);
        public static TimePoint At(double time) => new(null, time);
    }

    /// <summary>User Timing 3 §3.1.3 steps 3–11, after the caller checked the
    /// options dictionary.</summary>
    /// <exception cref="DomException">SyntaxError: an unknown mark name.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A negative time (TypeError).</exception>
    public PerformanceMeasure Measure(string name, TimePoint? start, TimePoint? end, double? duration, object? detail)
    {
        if (duration is { } checkedDuration)
        {
            Convert(TimePoint.At(checkedDuration));
        }

        double endTime = end is { } e ? Convert(e)
            : start is { } s0 && duration is { } d0 ? Convert(s0) + d0
            : clock.Now();
        double startTime = start is { } s ? Convert(s)
            : duration is { } d && end is not null ? endTime - d
            : 0;
        var measure = new PerformanceMeasure(name, startTime, endTime - startTime, detail, NavigationId);
        Queue(measure);
        return measure;
    }

    // User Timing 3 §3.1.4 "convert a mark to a timestamp".
    private double Convert(TimePoint point)
    {
        if (point.MarkName is not { } markName)
        {
            if (point.Time < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(point), "performance.measure: a time must not be negative.");
            }
            return point.Time;
        }
        if (TimingAttributes.Contains(markName))
        {
            var timing = clock.Timing;
            var end = timing[markName]!.Value;
            if (end == 0)
            {
                throw DomException.Create("InvalidAccessError", $"performance.measure: '{markName}' has not happened.");
            }

            return end - timing.NavigationStart;
        }
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i] is PerformanceMark mark && mark.Name == markName)
            {
                return mark.StartTime;
            }
        }

        throw DomException.Create("SyntaxError", $"performance.measure: no mark named '{markName}'.");
    }

    public void ClearMarks(string? name) => _entries.RemoveAll(e => e is PerformanceMark && (name is null || e.Name == name));

    public void ClearMeasures(string? name) => _entries.RemoveAll(e => e is PerformanceMeasure && (name is null || e.Name == name));

    public IReadOnlyList<PerformanceEntry> GetEntries() => CurrentEntries(null, null);
    public IReadOnlyList<PerformanceEntry> GetEntriesByType(string type) => CurrentEntries(null, type);
    public IReadOnlyList<PerformanceEntry> GetEntriesByName(string name, string? type) => CurrentEntries(name, type);

    private IReadOnlyList<PerformanceEntry> CurrentEntries(string? name, string? type)
    {
        CollectResourceTimings?.Invoke();
        return Filter(_entries, name, type);
    }

    /// <summary>Navigation Timing 2 §3.1 "queue the navigation timing entry",
    /// once the load event finished.</summary>
    public void QueueNavigationEntry()
    {
        CollectResourceTimings?.Invoke();
        if (!_entries.Contains(clock.NavigationEntry))
        {
            Queue(clock.NavigationEntry);
        }
    }

    /// <summary>Resource Timing §3.5. Observers see every entry, even when
    /// the performance entry buffer cannot retain it.</summary>
    public void QueueResourceTiming(ResourceTimingInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var entry = new PerformanceResourceTiming(clock.NavigationEntry.Navigation, info.Name, NavigationId, info);
        NotifyObservers(entry);
        if (_pendingResources is null)
        {
            if (_resourceCount < _resourceLimit)
            {
                _entries.Add(entry);
                _resourceCount++;
                return;
            }

            _pendingResources = new Queue<PerformanceResourceTiming>();
            _pendingResources.Enqueue(entry);
            queueTask(HandleFullBuffer);
            return;
        }
        _pendingResources.Enqueue(entry);
    }

    internal void ClearResourceTimings()
    {
        CollectResourceTimings?.Invoke();
        _entries.RemoveAll(static entry => entry.EntryType == "resource");
        _resourceCount = 0;
    }

    internal void SetResourceTimingBufferSize(uint limit)
    {
        CollectResourceTimings?.Invoke();
        _resourceLimit = limit;
    }

    private void HandleFullBuffer()
    {
        var pending = _pendingResources!;
        while (pending.Count != 0)
        {
            var before = pending.Count;
            if (_resourceCount >= _resourceLimit)
            {
                ResourceTimingBufferFull?.Invoke();
            }
            while (_resourceCount < _resourceLimit && pending.TryDequeue(out var entry))
            {
                _entries.Add(entry);
                _resourceCount++;
            }

            // A handler may enqueue another request synchronously. Only
            // fire again when the previous dispatch reduced the backlog.
            if (pending.Count >= before)
            {
                _droppedResources += pending.Count;
                break;
            }
        }
        _pendingResources = null;
    }

    public void Disconnect(PerformanceObserver observer)
    {
        _observers.Remove(observer);
        observer.Clear();
    }

    internal void Register(PerformanceObserver observer)
    {
        if (!_observers.Contains(observer))
        {
            _observers.Add(observer);
        }
    }

    // Performance Timeline 2 §5.1. User Timing buffers are unbounded.
    private void Queue(PerformanceEntry entry)
    {
        _entries.Add(entry);
        NotifyObservers(entry);
    }

    private void NotifyObservers(PerformanceEntry entry)
    {
        foreach (var observer in _observers)
        {
            if (observer.Types.Contains(entry.EntryType))
            {
                observer.Append(entry);
            }
        }

        QueueObserverTask();
    }

    // §5.3.
    internal void QueueObserverTask()
    {
        // With no observer the task would do nothing, and queuing it would
        // still hold the page's settling for a clock step.
        if (_taskQueued || _observers.Count == 0)
        {
            return;
        }

        _taskQueued = true;
        queueTask(() =>
        {
            _taskQueued = false;
            foreach (var observer in _observers.ToArray())
            {
                var entries = observer.TakeRecords();
                if (entries.Count == 0)
                {
                    continue;
                }

                int? dropped = observer.RequiresDroppedEntries
                    ? observer.Types.Contains("resource") ? _droppedResources : 0
                    : null;
                observer.RequiresDroppedEntries = false;
                Deliver?.Invoke(observer, new PerformanceObserverEntryList(entries), dropped);
            }
        });
    }

    // §5.5. A stable sort keeps insertion order for equal start times.
    internal static IReadOnlyList<PerformanceEntry> Filter(IReadOnlyList<PerformanceEntry> entries, string? name, string? type) =>
        entries.Where(e => (type is null || e.EntryType == type) && (name is null || e.Name == name))
            .OrderBy(e => e.StartTime)
            .ToArray();
}
