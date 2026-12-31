// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsRuntime
{
    private SharedEventLoop? _eventLoop;

    /// <summary>
    /// Makes this runtime share <paramref name="owner"/>'s event loop, as a frame's
    /// window shares its page's. A microtask checkpoint of either runs the jobs of
    /// every runtime on the loop, each in its own realm, until none is left.
    /// </summary>
    public void JoinEventLoop(JsRuntime owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (ReferenceEquals(this, owner) || (_eventLoop is not null && ReferenceEquals(_eventLoop, owner._eventLoop)))
        {
            return;
        }

        LeaveEventLoop();
        var loop = owner._eventLoop ??= new SharedEventLoop(owner);
        loop.Add(this);
        _eventLoop = loop;
        _scriptThread = owner._scriptThread;
        Realm.Microtasks.ShareWith(loop.Owner.Realm.Microtasks, this);
    }

    /// <summary>Stops sharing an event loop, such as when a frame's window ends.</summary>
    public void LeaveEventLoop() => LeaveEventLoop(keepMicrotaskQueue: false);

    /// <summary>A discarded window can still be the realm of a promise reaction.
    /// Keep its queue on the page until the last reference to that window is gone.</summary>
    public void LeaveEventLoop(bool keepMicrotaskQueue)
    {
        if (!keepMicrotaskQueue)
        {
            Realm.Microtasks.ShareWith(null, this);
        }

        if (_eventLoop is { } loop)
        {
            loop.Remove(this);
            _eventLoop = null;
            _scriptThread = new ScriptThread();
        }
    }

    // A shared job is part of its caller's checkpoint. It does not start
    // another task or reset the time budget of the task in progress.
    internal void RunMicrotask(Action job)
    {
        var thread = _scriptThread;
        thread.Enter();
        var previous = Realm.ActiveVm;
        Realm.ActiveVm = previous ?? GetOrCreatePrimaryVm();
        try
        {
            job();
        }
        finally
        {
            Realm.ActiveVm = previous;
            thread.Exit();
        }
    }

    private void RunOwnCheckpoint()
    {
        var previous = Realm.ActiveVm;
        Realm.ActiveVm = previous ?? GetOrCreatePrimaryVm();
        try
        {
            DrainOwnMicrotasks();
        }
        finally
        {
            Realm.ActiveVm = previous;
        }
    }

    /// <summary>The runtimes of one HTML event loop. Only the thread that runs the
    /// loop touches it.</summary>
    private sealed class SharedEventLoop
    {
        private readonly List<JsRuntime> _runtimes = [];
        private bool _draining;

        public SharedEventLoop(JsRuntime owner)
        {
            Owner = owner;
            _runtimes.Add(owner);
        }

        public JsRuntime Owner { get; }

        public void Add(JsRuntime runtime)
        {
            if (!_runtimes.Contains(runtime))
            {
                _runtimes.Add(runtime);
            }
        }

        public void Remove(JsRuntime runtime) => _runtimes.Remove(runtime);

        // HTML "perform a microtask checkpoint": a checkpoint requested while one
        // runs is the same checkpoint.
        public void Checkpoint(JsRuntime caller)
        {
            if (_draining)
            {
                return;
            }

            _draining = true;
            try
            {
                // Every window queues new jobs on the same FIFO. A second
                // drain of that queue would double the job limit.
                Owner.RunOwnCheckpoint();
                if (Owner.Realm.Microtasks.PendingCount != 0)
                {
                    return;
                }

                // A frame can own jobs queued before it joined, or have
                // end-of-checkpoint work even when it queued no jobs itself.
                foreach (var runtime in _runtimes.ToArray())
                {
                    if (!ReferenceEquals(runtime, Owner) &&
                        (ReferenceEquals(runtime, caller) || runtime._pendingUnhandledRejections.Count > 0 ||
                        runtime.Realm.KeptAlive.Count > 0 || runtime.Realm.FinalizationRegistries.Count > 0 ||
                        runtime.Realm.Microtasks.PendingCount > 0))
                    {
                        runtime.RunOwnCheckpoint();
                    }
                }
            }
            finally
            {
                _draining = false;
            }
        }
    }
}
