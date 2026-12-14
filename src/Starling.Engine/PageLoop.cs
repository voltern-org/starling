// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;

namespace Starling.Engine;

/// <summary>
/// Schedules the turns of a wall-clock page's event loop between host calls. A source that queues work for the
/// page, or changes what its load or settle waits for, calls <see cref="Signal"/> once the change is visible. The
/// loop then runs a turn on a pool thread. At most one turn is queued or running; a signal that arrives while one
/// runs queues one more after it. <see cref="WakeAfter"/> arms the one deadline, such as the next timer.
/// </summary>
internal sealed class PageLoop
{
    private readonly Lock _lock = new();
    private readonly Func<Task> _turn;
    private readonly Timer _deadline;
    private State _state;
    private bool _stopped;
    // Stopwatch timestamp the deadline timer is armed for; long.MaxValue when disarmed.
    private long _armedFor = long.MaxValue;

    private enum State
    {
        Idle = 0,
        Queued = 1,
        Running = 2,
        RunningSignalled = 3,
    }

    /// <summary>Creates a loop that runs <paramref name="turn"/> for each turn.</summary>
    /// <param name="turn">One turn. It takes the session's gate itself and must not throw.</param>
    public PageLoop(Func<Task> turn)
    {
        _turn = turn;
        _deadline = new Timer(static loop => ((PageLoop)loop!).DeadlinePassed(), this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Queues a turn. Safe from any thread, including one that holds an engine lock or runs the page's
    /// script: it never runs the turn inline. Does nothing once the loop has stopped.</summary>
    public void Signal()
    {
        lock (_lock)
        {
            switch (_state)
            {
                case State.Idle when !_stopped:
                    _state = State.Queued;
                    break;
                case State.Running:
                    _state = State.RunningSignalled;
                    return;
                default:
                    return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(static loop => _ = loop.RunTurnAsync(), this, preferLocal: false);
    }

    /// <summary>Arms the deadline to signal after <paramref name="delay"/>, replacing the one armed before. Null
    /// disarms it. Call with the gate held, after any change to the page's timers.</summary>
    public void WakeAfter(TimeSpan? delay)
    {
        lock (_lock)
        {
            if (_stopped)
            {
                return;
            }

            if (delay is not { } wait)
            {
                if (_armedFor != long.MaxValue)
                {
                    _armedFor = long.MaxValue;
                    _deadline.Change(Timeout.Infinite, Timeout.Infinite);
                }

                return;
            }

            // Whole milliseconds, rounded up, so the turn finds the timer due.
            var ms = (long)Math.Ceiling(Math.Max(0, wait.TotalMilliseconds));
            var at = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;
            if (_armedFor != long.MaxValue && Math.Abs(at - _armedFor) < Stopwatch.Frequency / 1000)
            {
                return;
            }

            _armedFor = at;
            _deadline.Change(ms, Timeout.Infinite);
        }
    }

    private void DeadlinePassed()
    {
        lock (_lock)
        {
            _armedFor = long.MaxValue;
        }

        Signal();
    }

    /// <summary>Stops the loop: no turn starts after this returns, and the deadline never fires. A turn already
    /// running or waiting for the gate still finishes; the session's gate orders it before disposal.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            _deadline.Dispose();
        }
    }

    private async Task RunTurnAsync()
    {
        lock (_lock)
        {
            if (_stopped)
            {
                _state = State.Idle;
                return;
            }

            _state = State.Running;
        }

        await _turn().ConfigureAwait(false);
        bool again;
        lock (_lock)
        {
            again = _state == State.RunningSignalled && !_stopped;
            _state = again ? State.Queued : State.Idle;
        }

        if (again)
        {
            // A fresh work item, so host calls that queued for the gate during the turn take it first.
            ThreadPool.UnsafeQueueUserWorkItem(static loop => _ = loop.RunTurnAsync(), this, preferLocal: false);
        }
    }

    /// <summary>Captures loads that a caller still needs to wait for.</summary>
    internal struct PendingLoads
    {
        private Task? _first;
        private List<Task>? _multiple;

        public void Add(Task load)
        {
            if (load.IsCompletedSuccessfully)
            {
                return;
            }

            if (_first is null)
            {
                _first = load;
            }
            else
            {
                (_multiple ??= [_first]).Add(load);
            }
        }

        public readonly Task WhenAll() => _multiple is null ? _first ?? Task.CompletedTask : Task.WhenAll(_multiple);

        // The pump handles each failed or cancelled fetch when it reads the results.
        public readonly Task WhenSettled() => _first is null ? Task.CompletedTask : Wait(WhenAll());

        private static async Task Wait(Task task) => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Calls <paramref name="signal"/> when <paramref name="work"/> completes. Null calls nothing.</summary>
    public static void SignalWhenDone(Action? signal, Task work)
    {
        if (signal is not null)
        {
            work.ContinueWith(static (_, state) => ((Action)state!)(), signal, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
