// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Js.Hosting;

namespace Starling.Engine;

/// <summary>
/// The part of a live page's load after its first frame: deferred and async scripts, <c>DOMContentLoaded</c>,
/// images, frames and <c>load</c>. The load runs only in a turn under the session's gate, given by a host call or by
/// the page loop, so nothing else touches the page at the same time. The navigate call gives the first turn, which
/// ends at the first frame.
/// </summary>
internal sealed class LoadTail
{
    private readonly Lock _lock = new();
    private readonly CancellationToken _abandoned;
    private TaskCompletionSource _turn = Completed();
    private TaskCompletionSource _handedBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Stopwatch timestamp at which the turn ends; long.MaxValue for a turn that runs the load to its end.
    private long _turnEnds;
    // What the load waits for outside its turn, such as a script fetch.
    private Task? _waitingOn;
    private readonly Action? _workQueued;
    private volatile bool _readyForTurn;

    /// <summary>Creates the turns of one load.</summary>
    /// <param name="abandoned">Cancelled when the host abandons the load. The load then ends without a turn.</param>
    /// <param name="workQueued">Called from any thread when the load can use a turn because something it waited
    /// for outside its turn finished. Null for none.</param>
    /// <param name="clock">How the clock of the loading page's event loop moves.</param>
    public LoadTail(CancellationToken abandoned, Action? workQueued, LoopClock clock)
    {
        _abandoned = abandoned;
        _workQueued = workQueued;
        Clock = clock;
    }

    /// <summary>How the clock of the loading page's event loop moves. A load without turns is always
    /// <see cref="LoopClock.Stepped"/>.</summary>
    public LoopClock Clock { get; }

    /// <summary>True when the load handed its last turn back with work it can do at once: its budget ran out, or
    /// it showed its first frame. False while it waits for the network or for the page's tasks.</summary>
    public bool ReadyForTurn => _readyForTurn;

    /// <summary>True once the load has handed a turn back. The host has owned the page since then.</summary>
    public bool HandedBack { get; private set; }

    /// <summary>True when the current turn runs the load to its end, so the load never hands it back.</summary>
    public bool RunsToEnd => Volatile.Read(ref _turnEnds) == long.MaxValue;

    /// <summary>Completes when the load hands its turn back, or when <paramref name="load"/> ends.</summary>
    public Task WhenHandedBackAsync(Task load)
    {
        lock (_lock)
        {
            return Task.WhenAny(_handedBack.Task, load);
        }
    }

    /// <summary>Gives the load a turn that ends after <paramref name="budget"/>, at its next step boundary. A
    /// script or layout in progress finishes first. Gives no turn while the load waits for the network.</summary>
    public Task StepAsync(TimeSpan budget, Task load)
        => GiveTurnAsync(Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency), load, skipWhileWaiting: true);

    /// <summary>Gives the load a turn that lasts until <paramref name="load"/> ends.</summary>
    public Task RunToEndAsync(Task load) => GiveTurnAsync(long.MaxValue, load, skipWhileWaiting: false);

    private Task GiveTurnAsync(long ends, Task load, bool skipWhileWaiting)
    {
        lock (_lock)
        {
            if (load.IsCompleted || (skipWhileWaiting && _waitingOn is { IsCompleted: false }))
            {
                return Task.CompletedTask;
            }

            Volatile.Write(ref _turnEnds, ends);
            _handedBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _turn.TrySetResult();
            return Task.WhenAny(_handedBack.Task, load);
        }
    }

    /// <summary>A step boundary: hands the turn back when it has ended. <paramref name="ct"/> is checked once
    /// the load has its turn again.</summary>
    public Task YieldIfDueAsync(CancellationToken ct)
        => Stopwatch.GetTimestamp() < Volatile.Read(ref _turnEnds) ? Task.CompletedTask : HandBackAsync(null, ready: true, ct);

    /// <summary>Hands the turn back with work it can do at once, and waits for the next turn.</summary>
    public Task YieldAsync(CancellationToken ct) => HandBackAsync(null, ready: true, ct);

    /// <summary>Hands the turn back until the page's tasks change what the load waits for, and waits for the next
    /// turn.</summary>
    public Task HandBackAsync(CancellationToken ct) => HandBackAsync(null, ready: false, ct);

    /// <summary>Waits for <paramref name="work"/> outside the turn, then for the next turn. In a turn that runs
    /// the load to its end, it waits in the turn. A cancelled <paramref name="ct"/> also ends the wait.</summary>
    public async Task WaitOutsideAsync(Task work, CancellationToken ct)
    {
        if (work.IsCompleted || RunsToEnd)
        {
            await work.WaitAsync(ct).ConfigureAwait(false);
            return;
        }

        PageLoop.SignalWhenDone(_workQueued, work);
        await HandBackAsync(work.WaitAsync(ct), ready: false, ct).ConfigureAwait(false);
        await work.ConfigureAwait(false);
    }

    private async Task HandBackAsync(Task? waitingOn, bool ready, CancellationToken ct)
    {
        Task turn;
        lock (_lock)
        {
            _readyForTurn = ready;
            _turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            turn = _turn.Task;
            _waitingOn = waitingOn;
            HandedBack = true;
            _handedBack.TrySetResult();
        }

        if (waitingOn is not null)
        {
            await waitingOn.WaitAsync(_abandoned).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await turn.WaitAsync(_abandoned).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }
}
