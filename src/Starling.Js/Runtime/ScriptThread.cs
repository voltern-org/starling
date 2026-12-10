// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>
/// The thread running script on one event loop. The runtimes that share a loop
/// share one instance. Any thread may enter when none is inside, so the thread
/// can change between host calls, but a second thread that enters while one
/// is inside throws.
/// </summary>
/// <remarks>Off-thread work must queue a task on the event loop instead of
/// entering. Entry is one interlocked operation; nested entry on the same
/// thread is one read.</remarks>
internal sealed class ScriptThread
{
    // The managed thread ID inside, or 0. Only the thread inside changes _depth.
    private int _thread;
    private int _depth;

    /// <summary>The <see cref="System.Diagnostics.Stopwatch"/> timestamp at which the running task entered script.</summary>
    public long TaskStartedAt { get; set; }

    public void Enter()
    {
        var current = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _thread) != current)
        {
            var inside = Interlocked.CompareExchange(ref _thread, current, 0);
            if (inside != 0)
            {
                throw new InvalidOperationException(
                    $"Thread {current} entered the script runtime while thread {inside} is running script on the same event loop. "
                    + "Work that finishes on another thread must queue a task on the event loop.");
            }
        }

        _depth++;
    }

    /// <summary>True when the calling thread is inside.</summary>
    public bool IsCurrentThreadInside => Volatile.Read(ref _thread) == Environment.CurrentManagedThreadId;

    public void Exit()
    {
        if (--_depth == 0)
        {
            Volatile.Write(ref _thread, 0);
        }
    }

    /// <summary>Hands the loop from <paramref name="from"/>, which is inside and
    /// will wait, to the calling thread. Returns false, changing nothing, when
    /// <paramref name="from"/> is not inside.</summary>
    public bool TryTakeFrom(int from) =>
        Interlocked.CompareExchange(ref _thread, Environment.CurrentManagedThreadId, from) == from;

    /// <summary>Hands the loop back to <paramref name="to"/> after <see cref="TryTakeFrom"/>.</summary>
    public void ReturnTo(int to) => Volatile.Write(ref _thread, to);
}
