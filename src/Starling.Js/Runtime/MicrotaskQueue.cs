namespace Starling.Js.Runtime;

/// <summary>
/// Host-agnostic FIFO of Promise reaction jobs (HTML §8.1.5.1 "queue a
/// microtask"). Lives on <see cref="JsRealm"/> so the Promise impl can
/// schedule work without dragging in a hard dependency on
/// <c>Starling.Loop.WebEventLoop</c>.
/// </summary>
/// <remarks>
/// <para>
/// Two modes:
/// </para>
/// <list type="bullet">
///   <item>
///     <description><b>Internal drain (default).</b> Jobs are enqueued into
///     the in-process queue and run when <see cref="DrainAll"/> is invoked.
///     <see cref="JsVm.Run(Starling.Js.Bytecode.Chunk)"/> drains automatically
///     after each top-level script returns, so unit tests that don't wire up
///     a host loop still see promise reactions settle.</description>
///   </item>
///   <item>
///     <description><b>Host-scheduled.</b> A host (e.g. the renderer
///     wired against <c>WebEventLoop</c>) installs a scheduler via
///     <see cref="JsRuntime.SetMicrotaskScheduler"/>. Subsequent calls to
///     <see cref="Enqueue"/> delegate to the host instead of touching the
///     local queue; <see cref="DrainAll"/> becomes a no-op (the host pumps).
///     </description>
///   </item>
/// </list>
/// <para>
/// <see cref="DrainAll"/> follows §9.4.1: jobs may enqueue more jobs while
/// draining, so it keeps pulling until empty rather than snapshotting.
/// Exceptions thrown by a job are reported through
/// <see cref="UncaughtHandler"/> (default: rethrow). The Promise impl wires
/// this to surface unhandledrejection-style diagnostics through the realm's
/// console sink.
/// </para>
/// </remarks>
public sealed class MicrotaskQueue
{
    // B5-3: thread-safe so off-thread completions (fetch / XHR) can enqueue
    // resolve jobs from a thread-pool callback. Enqueue takes the lock; drain
    // takes the lock only around TryDequeue, releasing it while the job runs
    // so jobs can recursively enqueue without deadlocking.
    private readonly object _lock = new();
    private readonly Queue<Job> _queue = new();
    private sealed record Destination(MicrotaskQueue Queue, JsRuntime Runtime);
    private Destination? _destination;

    // Forwarding a job to the page must keep the frame's execution context
    // and exception reporter, even if the frame is removed before the drain.
    private readonly record struct Job(Action Callback, JsRuntime? Runtime)
    {
        public void Run()
        {
            if (Runtime is null)
            {
                Callback();
            }
            else
            {
                Runtime.RunMicrotask(Callback);
            }
        }
    }
    private Action<Action>? _hostScheduler;
    private bool _draining;
    private TaskCompletionSource? _jobQueued;

    /// <summary>Invoked when a microtask job throws an unhandled exception.
    /// Defaults to rethrow so test failures surface fast; <see cref="JsRuntime"/>
    /// installs a friendlier reporter once a console sink is available.</summary>
    public Action<Exception> UncaughtHandler { get; set; } = static ex => throw ex;

    /// <summary>Invoked after each <see cref="Enqueue"/>, on the enqueuing
    /// thread, so a host that sleeps between tasks can wake up for a job that
    /// another thread queued.</summary>
    public Action? Enqueued { get; set; }

    /// <summary>Count of jobs queued in the internal buffer. Host-scheduled
    /// jobs aren't reflected here — they live on the host loop.</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>Completes when the internal queue holds a job. A host scheduler
    /// owns its own queue and wake-up signal.</summary>
    public Task WhenJobQueued()
    {
        lock (_lock)
        {
            return _queue.Count > 0 ? Task.CompletedTask
                : (_jobQueued ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>Enqueue a job. Delegates to the host scheduler if one was
    /// installed; otherwise pushes to the internal queue. Per §9.4.1 the
    /// job runs at the next clean point on the JS event-loop spine.</summary>
    public void Enqueue(Action job)
    {
        ArgumentNullException.ThrowIfNull(job);
        EnqueueJob(new Job(job, null));
    }

    private void EnqueueJob(Job job)
    {
        Destination? destination;
        Action<Action>? scheduler;
        TaskCompletionSource? waiter = null;
        lock (_lock)
        {
            scheduler = _hostScheduler;
            destination = _destination;
            if (scheduler is null && destination is null)
            {
                _queue.Enqueue(job);
                waiter = _jobQueued;
                _jobQueued = null;
            }
        }

        if (scheduler is not null)
        {
            scheduler(job.Runtime is null ? job.Callback : job.Run);
        }
        else if (destination is not null)
        {
            destination.Queue.EnqueueJob(new Job(job.Callback, job.Runtime ?? destination.Runtime));
        }
        else
        {
            waiter?.TrySetResult();
            Enqueued?.Invoke();
        }
    }

    internal void ShareWith(MicrotaskQueue? queue, JsRuntime runtime)
    {
        lock (_lock)
        {
            _destination = queue is null ? null : new Destination(queue, runtime);
        }
    }

    /// <summary>The most jobs one <see cref="DrainAll"/> runs, or null for
    /// no limit. Jobs past the limit stay queued for the next drain, so an
    /// endless promise chain cannot keep the host inside one drain.</summary>
    public int? CheckpointJobLimit { get; set; }

    /// <summary>True while <see cref="DrainAll"/> is running jobs.</summary>
    public bool IsDraining => _draining;

    /// <summary>Drain the internal queue until empty, or until
    /// <see cref="CheckpointJobLimit"/> jobs have run. Jobs that enqueue more
    /// jobs are picked up in the same drain. No-op when a host scheduler is
    /// installed (the host pumps its own queue). A call made while a drain is
    /// running returns at once. A job canceled through the runtime's abort
    /// token ends the drain and leaves the rest queued.</summary>
    public void DrainAll()
    {
        // HTML "performing a microtask checkpoint" flag: a job that re-enters
        // the drain returns at once, and this loop runs the jobs after it.
        if (_draining)
        {
            return;
        }

        _draining = true;
        try
        {
            DrainUpToLimit();
        }
        finally
        {
            _draining = false;
        }
    }

    private void DrainUpToLimit()
    {
        var limit = CheckpointJobLimit;
        for (var ran = 0; limit is not { } max || ran < max; ran++)
        {
            Job job;
            lock (_lock)
            {
                if (_hostScheduler is not null)
                {
                    return;
                }

                if (!_queue.TryDequeue(out job))
                {
                    return;
                }
            }

            try
            {
                job.Run();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (job.Runtime?.Realm.Microtasks ?? this).UncaughtHandler(ex);
            }
        }
    }

    /// <summary>Install a host bridge so subsequent <see cref="Enqueue"/>
    /// calls feed into the host's loop instead of the internal queue. Pass
    /// <c>null</c> to revert to internal drain.</summary>
    /// <remarks>
    /// Contract: the host scheduler MUST eventually invoke each delegated
    /// job exactly once, on the microtask-checkpoint slot of its loop. Jobs
    /// must not be re-entered while a prior job is running. The host is
    /// responsible for capturing and surfacing exceptions — the engine has
    /// no opportunity to inspect what happens after the handoff.
    /// </remarks>
    public void SetHostScheduler(Action<Action>? scheduler)
    {
        lock (_lock)
        {
            _hostScheduler = scheduler;
        }
    }

    /// <summary>True when a host scheduler is currently installed.</summary>
    public bool HasHostScheduler
    {
        get
        {
            lock (_lock)
            {
                return _hostScheduler is not null;
            }
        }
    }
}
