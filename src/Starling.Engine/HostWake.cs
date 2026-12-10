// SPDX-License-Identifier: Apache-2.0
namespace Starling.Engine;

/// <summary>
/// Tells a host that sleeps between frames that its page has work another thread queued. It calls the host at
/// most once between two session calls that run page work: <see cref="Rearm"/> at the start of such a call allows
/// the next call. A source that queues work calls <see cref="Signal"/> after the work is visible to the pump.
/// </summary>
/// <remarks>
/// No work is lost: work that arrives before a call rearms is run by that call, which runs every source after it
/// rearms, or the call reports it as left over. Work that arrives after the rearm calls the host.
/// </remarks>
internal sealed class HostWake
{
    // Held across the host call, so a host that clears the callback knows no call is still running.
    private readonly Lock _lock = new();
    private Action? _callback;
    // 1 while the next Signal may call the host.
    private int _armed = 1;
    // Completes at the next Signal.
    private TaskCompletionSource _signalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The host's callback, or null for none. Readable and settable from any thread. Setting it waits
    /// for a call in progress, so the old callback never runs once the setter returns.</summary>
    public Action? Callback
    {
        get => Volatile.Read(ref _callback);
        set
        {
            lock (_lock)
            {
                Volatile.Write(ref _callback, value);
            }
        }
    }

    /// <summary>Calls the host unless it was called since the last <see cref="Rearm"/>. Safe from any thread.</summary>
    public void Signal()
    {
        Interlocked.Exchange(ref _signalled, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        if (Volatile.Read(ref _callback) is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_callback is { } callback && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                callback();
            }
        }
    }

    /// <summary>Completes at the first <see cref="Signal"/> after this call, whether or not that signal calls the
    /// host. For a session call that sleeps until work arrives.</summary>
    public Task NextSignal() => Volatile.Read(ref _signalled).Task;

    /// <summary>Lets the next <see cref="Signal"/> call the host. Call before the session runs any work source.</summary>
    public void Rearm() => Interlocked.Exchange(ref _armed, 1);

    /// <summary>Signals when <paramref name="work"/> completes.</summary>
    public static void SignalWhenDone(Action? signal, Task work)
    {
        if (signal is not null)
        {
            work.ContinueWith(static (_, state) => ((Action)state!)(), signal, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
