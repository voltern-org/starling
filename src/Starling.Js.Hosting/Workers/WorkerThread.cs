// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Loop;

namespace Starling.Js.Hosting.Workers;

/// <summary>What a script engine runs on a <see cref="WorkerThread"/>.</summary>
/// <param name="RunTask">Runs one task from <see cref="WorkerThread.Post"/>,
/// with its microtask checkpoint.</param>
/// <param name="HasPendingJobs">True while the engine has jobs of its own,
/// such as microtasks that another thread queued.</param>
/// <param name="RunPendingJobs">Runs those jobs.</param>
public sealed record WorkerThreadSteps(Action<Action> RunTask, Func<bool> HasPendingJobs, Action RunPendingJobs);

/// <summary>
/// The thread and event loop of one dedicated worker (HTML §10.2.4 "run a
/// worker"). Other threads reach it only through <see cref="Post"/>,
/// <see cref="Wake"/>, <see cref="Close"/> and <see cref="Terminate"/>. The
/// timers of <see cref="Loop"/> follow real time from the thread's start.
/// </summary>
public sealed class WorkerThread : IDisposable
{
    // The same stack the Test262 agents use, so a worker reaches the VM's
    // own recursion limit before the native stack runs out.
    private const int StackSize = 16 * 1024 * 1024;

    private static int s_running;

    private readonly object _lock = new();
    private readonly Queue<(Action Task, IDisposable? Hold)> _tasks = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _terminate = new();
    private readonly CancellationToken _lifetime;
    private CancellationTokenRegistration _lifetimeRegistration;
    private readonly Stopwatch _clock = new();
    private readonly Thread _thread;
    private readonly Func<WorkerThread, WorkerThreadSteps> _setup;
    private readonly Action<Exception> _faulted;
    private readonly Action _exited;
    private bool _closing;

    /// <summary>Create the thread. <see cref="Start"/> starts it.</summary>
    /// <param name="setup">Runs first, on the worker thread. It creates the
    /// engine and returns its steps.</param>
    /// <param name="faulted">Receives an unexpected exception that ended the
    /// thread, on the worker thread.</param>
    /// <param name="exited">Runs last, on the worker thread, after the
    /// worker has stopped running script.</param>
    /// <param name="lifetime">Terminates the worker when canceled.</param>
    public WorkerThread(Func<WorkerThread, WorkerThreadSteps> setup, Action<Exception> faulted, Action exited, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(faulted);
        ArgumentNullException.ThrowIfNull(exited);
        _setup = setup;
        _faulted = faulted;
        _exited = exited;
        _lifetime = lifetime;
        Loop = new WebEventLoop(() => (long)NowMilliseconds);
        _thread = new Thread(Run, StackSize) { IsBackground = true, Name = "starling-worker" };
    }

    /// <summary>The worker's timers. Use it only on the worker thread.</summary>
    public WebEventLoop Loop { get; }

    /// <summary>Milliseconds since the thread started.</summary>
    public double NowMilliseconds => _clock.Elapsed.TotalMilliseconds;

    /// <summary>Canceled by <see cref="Terminate"/> or by the lifetime token.
    /// The engine stops running script when it is canceled.</summary>
    public CancellationToken Termination => _terminate.Token;

    /// <summary>True from <see cref="Close"/> or <see cref="Terminate"/>: the
    /// worker takes no more tasks.</summary>
    public bool IsClosing
    {
        get
        {
            lock (_lock)
            {
                return _closing || _terminate.IsCancellationRequested;
            }
        }
    }

    /// <summary>The number of worker threads in the process that have
    /// started and not yet ended.</summary>
    public static int RunningCount => Volatile.Read(ref s_running);

    public void Start()
    {
        Interlocked.Increment(ref s_running);

        // The registration ends with the thread, so a page that starts many
        // short-lived workers does not pile up callbacks on its lifetime.
        try
        {
            _lifetimeRegistration = _lifetime.Register(Terminate);
            _thread.Start();
        }
        catch
        {
            Interlocked.Decrement(ref s_running);
            _lifetimeRegistration.Dispose();
            DiscardTasks();
            throw;
        }
    }

    /// <summary>Queue a task. <paramref name="hold"/> is disposed once the task
    /// has run, or when the worker discards it. Returns false, after disposing
    /// the hold, when the worker is closing.</summary>
    public bool Post(Action task, IDisposable? hold)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            if (!_closing && !_terminate.IsCancellationRequested)
            {
                _tasks.Enqueue((task, hold));
                _wake.Set();
                return true;
            }
        }

        hold?.Dispose();
        return false;
    }

    /// <summary>Wake the thread to check <see cref="WorkerThreadSteps.HasPendingJobs"/>.</summary>
    public void Wake() => _wake.Set();

    /// <summary>HTML <c>close()</c>: discard queued tasks and timers. The
    /// running task finishes, then the thread ends.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closing = true;
        }

        DiscardTasks();
        _wake.Set();
    }

    /// <summary>HTML "terminate a worker": discard queued tasks and abort the
    /// running script.</summary>
    public void Terminate()
    {
        try
        {
            _terminate.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        DiscardTasks();
        _wake.Set();
    }

    /// <summary>Wait for the thread to end. Returns false on timeout.</summary>
    public bool Join(TimeSpan timeout) =>
        _thread.ThreadState.HasFlag(System.Threading.ThreadState.Unstarted) || _thread.Join(timeout);

    public void Dispose()
    {
        Terminate();
        if (Join(TimeSpan.FromSeconds(5)))
        {
            _terminate.Dispose();
            _wake.Dispose();
        }
    }

    private void Run()
    {
        _clock.Start();
        try
        {
            var steps = _setup(this);
            while (true)
            {
                _terminate.Token.ThrowIfCancellationRequested();
                // An IndexedDB success listener can queue another request indefinitely.
                // Give the other task sources a turn before taking the next request.
                var ranTask = TryTake(out var item);
                if (ranTask)
                {
                    try
                    {
                        steps.RunTask(item.Task);
                    }
                    finally
                    {
                        item.Hold?.Dispose();
                    }
                }

                if (IsClosing)
                {
                    return;
                }

                if (steps.HasPendingJobs())
                {
                    steps.RunPendingJobs();
                    if (IsClosing)
                    {
                        return;
                    }

                    ranTask = true;
                }

                if (Loop.RunNextDueTimer() || ranTask)
                {
                    continue;
                }

                var wait = Loop.NextTimerDueMilliseconds is { } next
                    ? TimeSpan.FromMilliseconds(Math.Max(next - Loop.NowMilliseconds, 1))
                    : Timeout.InfiniteTimeSpan;
                WaitHandle.WaitAny([_wake, _terminate.Token.WaitHandle], wait);
            }
        }
        catch (OperationCanceledException) when (_terminate.IsCancellationRequested)
        {
            // Terminated: the running script was aborted.
        }
        catch (Exception ex)
        {
            _faulted(ex);
        }
        finally
        {
            lock (_lock)
            {
                _closing = true;
            }

            DiscardTasks();
            try
            {
                _exited();
            }
            catch (Exception ex)
            {
                _faulted(ex);
            }

            _lifetimeRegistration.Dispose();
            Interlocked.Decrement(ref s_running);
        }
    }

    private bool TryTake(out (Action Task, IDisposable? Hold) item)
    {
        lock (_lock)
        {
            if (!_closing)
            {
                return _tasks.TryDequeue(out item);
            }
        }

        item = default;
        return false;
    }

    private void DiscardTasks()
    {
        List<IDisposable> holds = [];
        lock (_lock)
        {
            while (_tasks.TryDequeue(out var item))
            {
                if (item.Hold is { } hold)
                {
                    holds.Add(hold);
                }
            }
        }

        foreach (var hold in holds)
        {
            hold.Dispose();
        }
    }
}
