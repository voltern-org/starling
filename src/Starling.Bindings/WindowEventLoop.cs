// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Where the tasks of a window run. A session pumps the task queue of
/// its own window. A frame window has no loop of its own, so its tasks run on
/// the nearest ancestor window that a session pumps, inside the frame's runtime.</summary>
internal sealed class WindowEventLoop
{
    private readonly JsRealm _loopRealm;
    private readonly Func<Action, Action> _enter;

    private WindowEventLoop(JsRealm loopRealm, Func<Action, Action> enter)
    {
        _loopRealm = loopRealm;
        _enter = enter;
    }

    /// <summary>The loop of <paramref name="realm"/>, or null when no session
    /// pumps it or any ancestor window.</summary>
    public static WindowEventLoop? For(JsRealm realm)
    {
        Func<Action, Action> enter = static task => task;
        // A loop, not recursion: frame nesting depth is under page control.
        for (var current = realm; ;)
        {
            if (MessagingBinding.HasTaskQueue(current))
            {
                return new WindowEventLoop(current, enter);
            }

            if (IFrameBinding.ParentWindow(current) is not { } parent || WindowBinding.RuntimeForRealm(current) is not { } runtime)
            {
                return null;
            }

            var inner = enter;
            enter = task =>
            {
                var entered = inner(task);
                return () => runtime.WithActiveVm(entered);
            };
            current = parent;
        }
    }

    /// <summary>Transfers work from another thread to the realm's next
    /// microtask checkpoint, including frames that share an ancestor's loop.</summary>
    public static void QueueMicrotask(JsRealm realm, Action callback)
    {
        if (For(realm) is { } loop)
        {
            loop._loopRealm.Microtasks.Enqueue(loop._enter(callback));
        }
        else
        {
            realm.Microtasks.Enqueue(callback);
        }
    }

    /// <summary>Queues <paramref name="task"/> on the event loop of
    /// <paramref name="realm"/> from any thread. A realm that no session pumps
    /// runs it as a microtask instead.</summary>
    public static void Post(JsRealm realm, Action task)
    {
        if (For(realm) is { } loop)
        {
            loop.Post(task);
        }
        else
        {
            realm.Microtasks.Enqueue(task);
        }
    }

    /// <summary>Queues <paramref name="task"/> on the event loop of
    /// <paramref name="realm"/> from any thread. Returns false, dropping the
    /// task, when no session pumps the realm or any ancestor window.</summary>
    public static bool TryPost(JsRealm realm, Action task)
    {
        if (For(realm) is not { } loop)
        {
            return false;
        }

        loop.Post(task);
        return true;
    }

    /// <summary>Queues <paramref name="task"/>. Safe to call from any thread:
    /// the task crosses through the loop window's thread-safe microtask queue.</summary>
    public void Post(Action task)
    {
        var entered = _enter(task);
        _loopRealm.Microtasks.Enqueue(() =>
        {
            if (!MessagingBinding.TryQueueTask(_loopRealm, entered))
            {
                entered();
            }
        });
    }
}
