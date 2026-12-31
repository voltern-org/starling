namespace Starling.Loop;

/// <summary>
/// Deterministic event loop core for tests/headless hosts. Microtasks drain
/// before timers; timers run once their due time is reached;
/// requestAnimationFrame callbacks fire once per <see cref="RunFrame(double)"/>;
/// idle callbacks run after them, in the time left before the next timer.
/// </summary>
public sealed class WebEventLoop
{
    private readonly PriorityQueue<TimerTask, TimerKey> _timers = new();
    // Handles of timers that are scheduled and not cleared. A cleared timer
    // stays in the heap and is skipped when it reaches the top.
    private readonly HashSet<int> _liveTimers = [];
    private readonly Queue<Action> _microtasks = new();
    private readonly Queue<Action> _tasks = new();
    private AnimationBatch _pendingAnimations = new();
    private AnimationBatch? _runningAnimations;
    private AnimationBatch? _spareAnimations;
    // HTML "update the rendering" steps that run once, before the animation
    // frame callbacks of the next frame.
    private List<Action> _renderingSteps = [];
    private List<Action>? _spareSteps;
    // The two queues hold only handles. Removing a callback releases its references
    // immediately, whether the timeout or the idle period got to it first.
    private readonly Dictionary<int, Action<IdleDeadline>> _idleCallbacks = [];
    private readonly Queue<IdleRequest> _idleRequests = new();
    private readonly PriorityQueue<int, TimerKey> _idleTimeouts = new();
    // Includes the real time that script has used in tasks, so it can fall between whole milliseconds.
    private double _nowMs;
    private double _taskTimeMs;
    private int _nextTimerId = 1;
    private int _nextRafId = 1;
    private int _nextIdleCallbackId = 1;
    private readonly Func<double>? _clock;
    private long _sequence;
    private int _runningTimerNestingLevel;

    private const int MaxIdlePeriodMilliseconds = 50;

    // HTML timer initialization steps: past this nesting level a timeout below
    // MinimumNestedTimeoutMilliseconds is raised to it.
    private const int MaxUnclampedNestingLevel = 5;
    private const int MinimumNestedTimeoutMilliseconds = 4;

    // Bounds one pass over due timers, so a page that fans timers out cannot
    // keep the host inside one pass.
    private const int MaxTimerTasksPerPass = 10_000;

    /// <summary>A loop with a host-controlled clock.</summary>
    public WebEventLoop()
    {
    }

    /// <summary>A loop whose clock follows <paramref name="clock"/>, in
    /// milliseconds, each time it is read. Timers measure their delay from the
    /// clock's time when they are set, and run only in a step that runs them.</summary>
    public WebEventLoop(Func<double> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    public long NowMilliseconds
    {
        get
        {
            SyncClock();
            return (long)_nowMs;
        }
    }
    public int PendingTimerCount => _liveTimers.Count;
    public int PendingMicrotaskCount => _microtasks.Count;
    /// <summary>Tasks from <see cref="QueueTask(Action)"/> that have not run.</summary>
    public int PendingTaskCount => _tasks.Count;
    /// <summary>Animation frame callbacks and rendering steps that wait for
    /// the next frame.</summary>
    public int PendingAnimationFrameCount
    {
        get
        {
            int count = _pendingAnimations.Remaining + _renderingSteps.Count;
            for (var running = _runningAnimations; running is not null; running = running.Outer)
            {
                count += running.Remaining;
            }

            return count;
        }
    }

    public int PendingIdleCallbackCount => _idleCallbacks.Count;

    /// <summary>The clock time with its fraction of a millisecond.</summary>
    public double PreciseNowMilliseconds
    {
        get
        {
            SyncClock();
            return _nowMs;
        }
    }

    /// <summary>Returns the real time, in milliseconds, that script has run in its current task since the last
    /// call. The clock adds it each time it is read, so the time script spends in a task passes on the clock
    /// itself, and timers count their delay from the clock time that script saw. Null keeps the clock still while
    /// tasks run.</summary>
    public Func<double>? TaskTime { get; set; }

    /// <summary>Returns the real time that <see cref="TaskTime"/> has added to the clock since the last call, in
    /// milliseconds. A host that advances the clock by its own elapsed time subtracts it, because that elapsed
    /// time already includes the tasks.</summary>
    public double TakeTaskTime()
    {
        SyncClock();
        var taken = _taskTimeMs;
        _taskTimeMs = 0;
        return taken;
    }

    /// <summary>The CSSOM View "evaluate media queries and report changes"
    /// step. It runs before animations and their events.</summary>
    public Action? EvaluateMediaQueries { get; set; }

    /// <summary>The HTML "update animations and send events" step of each
    /// frame, run with the frame time before the animation frame callbacks.
    /// Null when nothing animates.</summary>
    public Action<double>? UpdateAnimations { get; set; }

    /// <summary>WICG <c>requestVideoFrameCallback</c> "run the video frame request callbacks" of each frame, run
    /// with the frame time immediately before the animation frame callbacks. Null when no document runs them.</summary>
    public Action<double>? RunVideoFrameCallbacks { get; set; }

    /// <summary>The HTML "update the rendering" paint of each frame, run with
    /// the frame time after the animation frame callbacks. Null for a loop
    /// whose frames paint nothing that script observes.</summary>
    public Action<double>? Paint { get; set; }

    /// <summary>The clock time at which the earliest pending timer is due, or
    /// null when no timer is pending.</summary>
    public long? NextTimerDueMilliseconds => NextLiveTimerDue() is { } due ? (long)Math.Ceiling(due) : null;

    public void QueueMicrotask(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _microtasks.Enqueue(callback);
    }

    /// <summary>HTML "queue a task" on a task source that the loop prefers to its timers, as HTML lets a user
    /// agent prefer the user interaction task source. <paramref name="callback"/> is ready at once, whatever
    /// the clock. It runs in <see cref="RunQueuedTasks"/>, and before the next timer runs, so before every
    /// timer that is set after this call. It has no handle.</summary>
    public void QueueTask(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _tasks.Enqueue(callback);
    }

    /// <summary>Run the tasks that <see cref="QueueTask(Action)"/> queued before this call, in order, with a
    /// microtask drain after each. The clock does not move. A task that one of them queues waits for the next
    /// call or the next timer, so tasks that keep queuing tasks cannot hold the caller. Returns true when a
    /// task ran.</summary>
    public bool RunQueuedTasks()
    {
        var ran = false;
        for (var count = _tasks.Count; count > 0 && _tasks.TryDequeue(out var task); count--)
        {
            task();
            DrainMicrotasks();
            ran = true;
        }

        return ran;
    }

    /// <summary>HTML "run steps after a timeout": queue <paramref name="callback"/>
    /// as a task once <paramref name="delayMilliseconds"/> have passed. A
    /// negative delay counts as zero. The task has timer nesting level zero.
    /// Returns a handle for <see cref="ClearTimeout(int)"/>.</summary>
    public int SetTimeout(Action callback, int delayMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Schedule(callback, Math.Max(0, delayMilliseconds), nestingLevel: 0);
    }

    /// <summary>HTML timer initialization steps for <c>setTimeout</c> and
    /// <c>setInterval</c>. A negative timeout counts as zero. A timer started
    /// from a timer task nests one level deeper than that task. Past nesting
    /// level 5, a timeout below 4 ms becomes 4 ms. Returns a handle for
    /// <see cref="ClearTimeout(int)"/>.</summary>
    public int StartTimer(Action callback, int timeoutMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var nestingLevel = _runningTimerNestingLevel;
        var timeout = Math.Max(0, timeoutMilliseconds);
        if (nestingLevel > MaxUnclampedNestingLevel && timeout < MinimumNestedTimeoutMilliseconds)
        {
            timeout = MinimumNestedTimeoutMilliseconds;
        }

        return Schedule(callback, timeout, nestingLevel + 1);
    }

    private int Schedule(Action callback, int delayMilliseconds, int nestingLevel)
    {
        SyncClock();
        var id = _nextTimerId++;
        _liveTimers.Add(id);
        _timers.Enqueue(new TimerTask(id, callback, nestingLevel), new TimerKey(_nowMs + delayMilliseconds, _sequence++));
        return id;
    }

    public bool ClearTimeout(int id)
    {
        if (!_liveTimers.Remove(id))
        {
            return false;
        }

        // Cleared entries wait in the heap until they reach the top. Rebuild
        // it when they outnumber the live ones, so set-then-clear loops with
        // long delays do not grow it without bound.
        if (_liveTimers.Count == 0)
        {
            _timers.Clear();
        }
        else if (_timers.Count > 1024 && _timers.Count > 2 * _liveTimers.Count)
        {
            var live = new List<(TimerTask, TimerKey)>(_liveTimers.Count);
            foreach (var (task, key) in _timers.UnorderedItems)
            {
                if (_liveTimers.Contains(task.Id))
                {
                    live.Add((task, key));
                }
            }

            _timers.Clear();
            _timers.EnqueueRange(live);
        }

        return true;
    }

    /// <summary>Schedule <paramref name="callback"/> to fire on the next
    /// <see cref="RunFrame(double)"/>, receiving that frame's timestamp.
    /// Returns a handle usable with <see cref="CancelAnimationFrame(int)"/>.</summary>
    public int RequestAnimationFrame(Action<double> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _nextRafId++;
        _pendingAnimations.Add(id, callback);
        return id;
    }

    /// <summary>Run <paramref name="step"/> once in the next
    /// <see cref="RunFrame(double)"/>, before that frame's animation frame
    /// callbacks, as a step of HTML "update the rendering".</summary>
    public void QueueRenderingStep(Action step)
    {
        ArgumentNullException.ThrowIfNull(step);
        _renderingSteps.Add(step);
    }

    /// <summary>Cancel a pending rAF callback by handle, including one that
    /// the running frame has not reached yet. Returns true if a pending
    /// callback was removed.</summary>
    public bool CancelAnimationFrame(int handle)
    {
        if (_pendingAnimations.Cancel(handle))
        {
            return true;
        }

        for (var running = _runningAnimations; running is not null; running = running.Outer)
        {
            if (running.Cancel(handle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Schedule <paramref name="callback"/> for the next idle period:
    /// the end of a <see cref="RunFrame(double)"/> that leaves time before the next
    /// timer. A positive <paramref name="timeoutMilliseconds"/> bounds the wait:
    /// once it elapses the callback runs after that frame's timers with
    /// <see cref="IdleDeadline.DidTimeout"/> set. Null or zero means no bound.
    /// Returns a handle usable with <see cref="CancelIdleCallback(int)"/>.</summary>
    public int RequestIdleCallback(Action<IdleDeadline> callback, int? timeoutMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _nextIdleCallbackId++;
        SyncClock();
        var timeoutAt = timeoutMilliseconds is > 0 ? _nowMs + timeoutMilliseconds.Value : double.PositiveInfinity;
        var key = new TimerKey(timeoutAt, _sequence++);
        _idleCallbacks.Add(id, callback);
        _idleRequests.Enqueue(new IdleRequest(id, key));
        if (timeoutMilliseconds is > 0)
        {
            _idleTimeouts.Enqueue(id, key);
        }

        return id;
    }

    /// <summary>Cancel a pending idle callback by handle. Returns true if one
    /// was removed.</summary>
    public bool CancelIdleCallback(int handle)
    {
        if (!_idleCallbacks.Remove(handle))
        {
            return false;
        }

        TrimIdleQueues();
        return true;
    }

    // Limit the space used by cancelled handles even if no idle period starts.
    private void TrimIdleQueues()
    {
        if (_idleCallbacks.Count == 0)
        {
            _idleRequests.Clear();
            _idleTimeouts.Clear();
            return;
        }

        int limit = Math.Max(1024, 2 * _idleCallbacks.Count);
        if (_idleRequests.Count <= limit && _idleTimeouts.Count <= limit)
        {
            return;
        }

        _idleTimeouts.Clear();
        for (int remaining = _idleRequests.Count; remaining > 0; remaining--)
        {
            var request = _idleRequests.Dequeue();
            if (_idleCallbacks.ContainsKey(request.Id))
            {
                _idleRequests.Enqueue(request);
                if (double.IsFinite(request.Key.DueMilliseconds))
                {
                    _idleTimeouts.Enqueue(request.Id, request.Key);
                }
            }
        }
    }

    /// <summary>Drop every pending timer, queued task, animation frame callback,
    /// idle callback and microtask. A discarded document's tasks never run.</summary>
    public void Discard()
    {
        _timers.Clear();
        _liveTimers.Clear();
        _pendingAnimations.Clear();
        for (var running = _runningAnimations; running is not null; running = running.Outer)
        {
            running.Clear();
        }

        _idleRequests.Clear();
        _idleTimeouts.Clear();
        _idleCallbacks.Clear();
        _tasks.Clear();
        _microtasks.Clear();
    }

    /// <summary>Run the earliest timer that is due at the current clock time,
    /// then drain microtasks. Returns false when no timer is due. A host that
    /// also runs other tasks calls it once per turn, so a timer that keeps
    /// rescheduling itself with no delay cannot starve those tasks.</summary>
    public bool RunNextDueTimer()
    {
        SyncClock();
        if (NextLiveTimerDue() is not { } due || due > _nowMs)
        {
            return false;
        }

        RunTimer(_timers.Dequeue(), due);
        return true;
    }

    private void SyncClock()
    {
        if (_clock is not null)
        {
            _nowMs = Math.Max(_nowMs, _clock());
        }

        if (TaskTime is { } taskTime && taskTime() is > 0 and var used)
        {
            _nowMs += used;
            _taskTimeMs += used;
        }
    }

    /// <summary>Includes elapsed time in milliseconds without dispatching tasks or rendering a frame.</summary>
    public void AdvanceClockTo(double milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        if (!double.IsFinite(milliseconds))
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        }

        _nowMs = Math.Max(_nowMs, milliseconds);
    }

    public void AdvanceBy(int milliseconds)
    {
        if (milliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "Cannot move event-loop time backwards.");
        }

        SyncClock();
        RunFrame(_nowMs + milliseconds);
    }

    /// <summary>
    /// Advance the loop's monotonic clock to <paramref name="nowMs"/>, then
    /// run one "task + frame" cycle: drain microtasks, fire the timers due by
    /// then (see <see cref="RunUntilIdle"/>), run the idle callbacks whose
    /// timeout has elapsed, run the animation frame callbacks, drain
    /// microtasks once more, and run one idle period. Each timer runs with the
    /// clock at its due time. Every animation frame callback of one frame
    /// receives <paramref name="nowMs"/>. When script in a timer moves the
    /// clock past <paramref name="nowMs"/>, the frame runs at that later time.
    /// </summary>
    public void RunFrame(double nowMs)
    {
        SyncClock();
        if (nowMs < Math.Floor(_nowMs))
        {
            throw new ArgumentOutOfRangeException(nameof(nowMs), "Cannot move event-loop time backwards.");
        }

        RunFrameAt(nowMs);
    }

    /// <summary><see cref="RunFrame(double)"/> at the clock's time when the
    /// call starts, for a loop whose clock follows a clock of its own.</summary>
    public void RunFrame()
    {
        SyncClock();
        RunFrameAt(_nowMs);
    }

    private void RunFrameAt(double nowMs)
    {
        RunDueTimers(nowMs);
        SyncClock();
        _nowMs = Math.Max(_nowMs, nowMs);
        nowMs = _nowMs;
        if (_idleTimeouts.Count != 0)
        {
            RunTimedOutIdleCallbacks();
        }

        // HTML "update the rendering" steps 10 and 11 precede the
        // fullscreen steps and animation frame callbacks.
        if (EvaluateMediaQueries is { } evaluateMediaQueries)
        {
            evaluateMediaQueries();
            DrainMicrotasks();
        }

        if (UpdateAnimations is { } updateAnimations)
        {
            updateAnimations(nowMs);
            DrainMicrotasks();
        }

        if (_renderingSteps.Count == 1)
        {
            var step = _renderingSteps[0];
            _renderingSteps.Clear();
            step();
            DrainMicrotasks();
        }
        else if (_renderingSteps.Count > 1)
        {
            RunRenderingSteps();
        }

        if (RunVideoFrameCallbacks is { } runVideoFrameCallbacks)
        {
            runVideoFrameCallbacks(nowMs);
            DrainMicrotasks();
        }

        if (_pendingAnimations.Remaining > 0)
        {
            RunAnimationCallbacks(nowMs);
        }

        DrainMicrotasks();
        if (Paint is { } paint)
        {
            paint(nowMs);
            DrainMicrotasks();
        }

        RunIdlePeriod();
    }

    private void RunRenderingSteps()
    {
        var steps = _renderingSteps;
        _renderingSteps = _spareSteps ?? [];
        _spareSteps = null;
        try
        {
            foreach (var step in steps)
            {
                step();
                DrainMicrotasks();
            }
        }
        finally
        {
            steps.Clear();
            _spareSteps = steps;
        }
    }

    private void RunAnimationCallbacks(double nowMs)
    {
        // Detach this batch so only a later frame can run newly scheduled callbacks.
        var batch = _pendingAnimations;
        _pendingAnimations = _spareAnimations ?? new AnimationBatch();
        _spareAnimations = null;
        batch.Outer = _runningAnimations;
        _runningAnimations = batch;
        try
        {
            for (int i = 0; i < batch.Callbacks.Count; i++)
            {
                if (batch.Take(i) is { } callback)
                {
                    callback(nowMs);
                    DrainMicrotasks();
                }
            }
        }
        finally
        {
            _runningAnimations = batch.Outer;
            batch.Outer = null;
            batch.Clear();
            _spareAnimations = batch;
        }
    }

    // Handles in one batch are consecutive. A cancelled slot stays in place so
    // later handles still address their original callbacks, even in a nested frame.
    private sealed class AnimationBatch
    {
        private int _firstHandle;
        public List<Action<double>?> Callbacks { get; } = [];
        public int Remaining { get; private set; }
        public AnimationBatch? Outer { get; set; }

        public void Add(int handle, Action<double> callback)
        {
            if (Callbacks.Count == 0)
            {
                _firstHandle = handle;
            }

            Callbacks.Add(callback);
            Remaining++;
        }

        public bool Cancel(int handle)
        {
            int index = unchecked(handle - _firstHandle);
            if ((uint)index >= (uint)Callbacks.Count || Take(index) is null)
            {
                return false;
            }

            if (Remaining == 0)
            {
                Clear();
            }

            return true;
        }

        public Action<double>? Take(int index)
        {
            var callback = Callbacks[index];
            if (callback is not null)
            {
                Callbacks[index] = null;
                Remaining--;
            }

            return callback;
        }

        public void Clear()
        {
            Callbacks.Clear();
            Remaining = 0;
        }
    }

    /// <summary>Drain microtasks, then run the timers due at the current
    /// time in expiry order, with a microtask drain after each. One pass runs
    /// at most 10,000 timers. The rest stay due for the next pass.</summary>
    public void RunUntilIdle()
    {
        SyncClock();
        RunDueTimers(_nowMs);
    }

    /// <summary>Drain microtasks, then run the timers due at the current time in expiry order, with a microtask
    /// drain after each, until none is due or the <see cref="System.Diagnostics.Stopwatch"/> timestamp
    /// <paramref name="deadline"/> has passed. The first due timer runs whatever the deadline. Timers that come due
    /// during the pass wait for the next one. Returns true when a timer ran.</summary>
    public bool RunDueTimersUntil(long deadline)
    {
        SyncClock();
        return RunDueTimers(_nowMs, deadline) > 0;
    }

    private void RunDueTimers(double untilMs) => RunDueTimers(untilMs, long.MaxValue);

    private int RunDueTimers(double untilMs, long deadline)
    {
        DrainMicrotasks();
        var ran = 0;
        while (ran < MaxTimerTasksPerPass && _timers.TryPeek(out var task, out var key) && key.DueMilliseconds <= untilMs)
        {
            if (!_liveTimers.Contains(task.Id))
            {
                _timers.Dequeue();
                continue;
            }

            if (ran > 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
            {
                break;
            }

            RunTimer(_timers.Dequeue(), key.DueMilliseconds);
            ran++;
        }

        RunQueuedTasks();
        return ran;
    }

    private void RunTimer(TimerTask task, double dueMilliseconds)
    {
        // Queued tasks go first, at the clock time before this timer's.
        RunQueuedTasks();
        _liveTimers.Remove(task.Id);
        _nowMs = Math.Max(_nowMs, dueMilliseconds);
        _runningTimerNestingLevel = task.NestingLevel;
        try
        {
            task.Callback();
            DrainMicrotasks();
        }
        finally
        {
            _runningTimerNestingLevel = 0;
        }
    }

    // requestIdleCallback §5.3 "invoke idle callback timeout algorithm", earliest
    // timeout first.
    private void RunTimedOutIdleCallbacks()
    {
        while (_idleTimeouts.TryPeek(out int handle, out var key) && key.DueMilliseconds <= _nowMs)
        {
            _idleTimeouts.Dequeue();
            if (_idleCallbacks.Remove(handle, out var callback))
            {
                callback(new IdleDeadline(0, didTimeout: true));
                DrainMicrotasks();
            }
        }

        if (_idleRequests.Count > _idleCallbacks.Count)
        {
            TrimIdleQueues();
        }
    }

    // requestIdleCallback §5.1 and §5.2: the idle period lasts until the next
    // timer is due, and no longer than MaxIdlePeriodMilliseconds. The clock
    // stands still during the period, so every runnable callback gets its turn.
    private void RunIdlePeriod()
    {
        if (PendingIdleCallbackCount == 0)
        {
            return;
        }

        SyncClock();
        var deadline = _nowMs + MaxIdlePeriodMilliseconds;
        if (NextLiveTimerDue() is { } due && due < deadline)
        {
            deadline = due;
        }

        if (deadline <= _nowMs)
        {
            return;
        }

        // Requests made by these callbacks wait for a later idle period.
        long end = _sequence;
        while (_idleRequests.TryPeek(out var request) && request.Key.Sequence < end)
        {
            _idleRequests.Dequeue();
            if (_idleCallbacks.Remove(request.Id, out var callback))
            {
                callback(new IdleDeadline(deadline - _nowMs, didTimeout: false));
                DrainMicrotasks();
            }
        }

        TrimIdleQueues();
    }

    private double? NextLiveTimerDue()
    {
        while (_timers.TryPeek(out var task, out var key))
        {
            if (_liveTimers.Contains(task.Id))
            {
                return key.DueMilliseconds;
            }

            _timers.Dequeue();
        }

        return null;
    }

    private void DrainMicrotasks()
    {
        while (_microtasks.TryDequeue(out var callback))
        {
            callback();
        }
    }

    private readonly record struct TimerTask(int Id, Action Callback, int NestingLevel);

    private readonly record struct IdleRequest(int Id, TimerKey Key);

    private readonly record struct TimerKey(double DueMilliseconds, long Sequence) : IComparable<TimerKey>
    {
        public int CompareTo(TimerKey other)
        {
            var byDue = DueMilliseconds.CompareTo(other.DueMilliseconds);
            return byDue != 0 ? byDue : Sequence.CompareTo(other.Sequence);
        }
    }
}
