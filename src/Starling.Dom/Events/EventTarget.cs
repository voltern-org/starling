namespace Starling.Dom.Events;

/// <summary>
/// Base type for any object that can receive DOM events. The DOM spec marks
/// <c>Node</c> as inheriting from <c>EventTarget</c>; we follow that shape so
/// downstream consumers can attach listeners to nodes uniformly.
/// </summary>
public abstract class EventTarget
{
    private sealed class ListenerList : List<ListenerEntry>
    {
        public ListenerEntry[]? Snapshot { get; set; }
    }

    private ListenerList? _listeners;

    public void AddEventListener(string type, EventListener listener, AddEventListenerOptions options = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(listener);

        _listeners ??= [];

        // Per spec, identical (type, callback, capture) triples are deduplicated.
        foreach (var entry in _listeners)
        {
            if (entry.Removed)
            {
                continue;
            }

            if (entry.Type == type && entry.Capture == options.Capture && entry.Listener == listener)
            {
                return;
            }
        }

        _listeners.Add(new ListenerEntry(type, listener, options));
        _listeners.Snapshot = null;
        ListenersChanged(type);
    }

    /// <summary>Whether a listener for <paramref name="type"/> is registered and not removed.</summary>
    public bool HasEventListener(string type)
    {
        if (_listeners is not null)
        {
            foreach (var entry in _listeners)
            {
                if (!entry.Removed && entry.Type == type)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Runs after <see cref="AddEventListener"/> adds a listener or
    /// <see cref="RemoveEventListener"/> removes one. A <c>once</c> listener removed by
    /// dispatch does not run it.</summary>
    protected virtual void ListenersChanged(string type)
    {
    }

    public bool RemoveEventListener(string type, EventListener listener, RemoveEventListenerOptions options = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(listener);
        if (_listeners is null)
        {
            return false;
        }

        for (var i = 0; i < _listeners.Count; i++)
        {
            var entry = _listeners[i];
            if (entry.Removed)
            {
                continue;
            }

            if (entry.Type == type && entry.Capture == options.Capture && entry.Listener == listener)
            {
                entry.Removed = true;
                _listeners.RemoveAt(i);
                _listeners.Snapshot = null;
                ListenersChanged(type);
                return true;
            }
        }
        return false;
    }

    /// <summary>DOM "remove all event listeners". A dispatch in progress
    /// skips the removed listeners.</summary>
    public void RemoveAllEventListeners()
    {
        if (_listeners is null)
        {
            return;
        }

        foreach (var entry in _listeners)
        {
            entry.Removed = true;
        }

        _listeners = null;
    }

    public bool DispatchEvent(Event @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event.DispatchFlag)
        {
            throw DomException.Create("InvalidStateError", "Event is already being dispatched.");
        }

        return EventDispatcher.Dispatch(this, @event);
    }

    /// <summary>DOM §2.7 "get the parent" for a target that is not a node.
    /// Null ends the event path.</summary>
    protected internal virtual EventTarget? GetTheParent() => null;

    // The array fixes the invocation order. Each entry's Removed flag remains
    // visible to a listener loop that already holds an older snapshot.
    internal ListenerEntry[] ListenersSnapshot()
        => _listeners is null ? [] : _listeners.Snapshot ??= _listeners.ToArray();

    internal void CompactListeners()
    {
        if (_listeners is null)
        {
            return;
        }

        if (_listeners.RemoveAll(static e => e.Removed) > 0)
        {
            _listeners.Snapshot = null;
        }
    }
}

public delegate void EventListener(Event @event);

public readonly record struct AddEventListenerOptions(
    bool Capture = false,
    bool Once = false,
    bool Passive = false);

public readonly record struct RemoveEventListenerOptions(bool Capture = false);

internal sealed class ListenerEntry
{
    public ListenerEntry(string type, EventListener listener, AddEventListenerOptions options)
    {
        Type = type;
        Listener = listener;
        Capture = options.Capture;
        Once = options.Once;
        Passive = options.Passive;
    }

    public string Type { get; }
    public EventListener Listener { get; }
    public bool Capture { get; }
    public bool Once { get; }
    public bool Passive { get; }
    public bool Removed { get; set; }
}
