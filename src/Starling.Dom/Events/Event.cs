using System.Runtime.InteropServices;

namespace Starling.Dom.Events;

/// <summary>
/// Base DOM Event per [DOM §2.2](https://dom.spec.whatwg.org/#event).
/// </summary>
public class Event
{
    public Event(string type, EventInit init = default)
    {
        // Empty type is allowed: document.createEvent() produces an event whose
        // type is "" until legacy initEvent() sets it (DOM §2.9).
        ArgumentNullException.ThrowIfNull(type);
        Type = type;
        Bubbles = init.Bubbles;
        Cancelable = init.Cancelable;
        Composed = init.Composed;
        TimeStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public string Type { get; private set; }
    public EventTarget? Target { get; internal set; }
    public EventTarget? CurrentTarget { get; internal set; }
    public EventPhase EventPhase { get; internal set; } = EventPhase.None;
    public bool Bubbles { get; private set; }
    public bool Cancelable { get; private set; }
    public bool Composed { get; }

    /// <summary>True once a legacy <c>document.createEvent</c> + <c>initEvent</c>
    /// has initialized this event (or for constructor-built events, always).
    /// An uninitialized event must not be dispatched (DOM §2.9).</summary>
    public bool Initialized { get; internal set; } = true;

    /// <summary>DOM §2.9: mark this event as uninitialized. Called by the JS
    /// <c>document.createEvent()</c> binding so the event requires a
    /// subsequent <c>initEvent</c> call before it can be dispatched.</summary>
    public void MarkAsUninitialized() => Initialized = false;

    /// <summary>Legacy <c>Event.initEvent</c> (DOM §2.9). Re-initializes a
    /// not-yet-dispatched event; a no-op while dispatching. Sets type/bubbles/
    /// cancelable and clears the propagation + canceled flags.</summary>
    public void InitEvent(string type, bool bubbles, bool cancelable)
    {
        if (DispatchFlag)
        {
            return;
        }

        Initialized = true;
        Type = type;
        Bubbles = bubbles;
        Cancelable = cancelable;
        PropagationStopped = false;
        ImmediatePropagationStopped = false;
        DefaultPrevented = false;
    }
    public bool DefaultPrevented { get; internal set; }
    public bool IsTrusted { get; internal set; }
    public long TimeStamp { get; }

    public bool PropagationStopped { get; private set; }
    internal bool ImmediatePropagationStopped { get; private set; }
    internal bool DispatchFlag { get; set; }

    /// <summary>DOM §2.9 "in passive listener flag": set while a passive listener's
    /// callback runs so that <see cref="PreventDefault"/> becomes a no-op.</summary>
    internal bool InPassiveListener { get; set; }

    /// <summary>DOM §2.9 "legacy-output did listeners throw flag": set when a
    /// listener threw during the most recent dispatch.</summary>
    internal bool ListenerThrew { get; set; }

    /// <summary>Public accessor for the dispatch flag — used by JS bindings
    /// to check whether this event is already being dispatched before calling
    /// <c>EventTarget.DispatchEvent</c> (which would throw internally).</summary>
    public bool IsBeingDispatched => DispatchFlag;

    /// <summary>DOM §2.2 <c>composedPath()</c>: the path as seen from the current target. Targets inside a
    /// closed shadow tree that the current target is outside of are left out. Empty outside a dispatch.</summary>
    public IReadOnlyList<EventTarget> ComposedPath => Path is { Count: > 0 } path && CurrentTarget is { } current
        ? ComputeComposedPath(CollectionsMarshal.AsSpan(path), current)
        : [];

    /// <summary>The DOM "relatedTarget" of the event. <see cref="MouseEvent"/> and <see cref="FocusEvent"/> expose
    /// it; dispatch retargets it for each tree on the path.</summary>
    private protected EventTarget? RelatedTargetValue { get; set; }

    internal EventTarget? DispatchRelatedTarget
    {
        get => RelatedTargetValue;
        set => RelatedTargetValue = value;
    }

    /// <summary>[DOM] the touch target list. Only a <see cref="TouchEvent"/> has touches.</summary>
    internal virtual IReadOnlyList<Touch> TouchTargets => [];

    /// <summary>DOM "invocation-target-in-shadow-tree" of the path entry whose listeners run now. A window's
    /// current event is not set for such a listener.</summary>
    internal bool InvocationTargetInShadowTree { get; set; }

    internal List<EventPathEntry>? Path { get; set; }

    // DOM §2.2 composedPath() steps.
    private static List<EventTarget> ComputeComposedPath(ReadOnlySpan<EventPathEntry> path, EventTarget currentTarget)
    {
        var composedPath = new List<EventTarget>(path.Length);
        composedPath.Add(currentTarget);
        var currentTargetIndex = 0;
        var currentTargetHiddenSubtreeLevel = 0;
        for (var index = path.Length - 1; index >= 0; index--)
        {
            if (path[index].RootOfClosedTree)
            {
                currentTargetHiddenSubtreeLevel++;
            }

            if (ReferenceEquals(path[index].InvocationTarget, currentTarget))
            {
                currentTargetIndex = index;
                break;
            }

            if (path[index].SlotInClosedTree)
            {
                currentTargetHiddenSubtreeLevel--;
            }
        }

        var currentHiddenLevel = currentTargetHiddenSubtreeLevel;
        var maxHiddenLevel = currentTargetHiddenSubtreeLevel;
        for (var index = currentTargetIndex - 1; index >= 0; index--)
        {
            if (path[index].RootOfClosedTree)
            {
                currentHiddenLevel++;
            }

            if (currentHiddenLevel <= maxHiddenLevel)
            {
                composedPath.Add(path[index].InvocationTarget);
            }

            if (path[index].SlotInClosedTree)
            {
                currentHiddenLevel--;
                maxHiddenLevel = Math.Min(maxHiddenLevel, currentHiddenLevel);
            }
        }

        composedPath.Reverse();
        currentHiddenLevel = currentTargetHiddenSubtreeLevel;
        maxHiddenLevel = currentTargetHiddenSubtreeLevel;
        for (var index = currentTargetIndex + 1; index < path.Length; index++)
        {
            if (path[index].SlotInClosedTree)
            {
                currentHiddenLevel++;
            }

            if (currentHiddenLevel <= maxHiddenLevel)
            {
                composedPath.Add(path[index].InvocationTarget);
            }

            if (path[index].RootOfClosedTree)
            {
                currentHiddenLevel--;
                maxHiddenLevel = Math.Min(maxHiddenLevel, currentHiddenLevel);
            }
        }

        return composedPath;
    }

    public void StopPropagation() => PropagationStopped = true;

    public void StopImmediatePropagation()
    {
        PropagationStopped = true;
        ImmediatePropagationStopped = true;
    }

    public void PreventDefault()
    {
        // DOM §2.9: preventDefault is a no-op inside a passive listener.
        if (Cancelable && !InPassiveListener)
        {
            DefaultPrevented = true;
        }
    }

    /// <summary>DOM §2.9 dispatch step: after dispatch, unset the stop-propagation
    /// and stop-immediate-propagation flags so the same instance can be dispatched
    /// again. The canceled flag (defaultPrevented) is intentionally preserved.</summary>
    internal void ClearPropagationFlags()
    {
        PropagationStopped = false;
        ImmediatePropagationStopped = false;
    }

    /// <summary>Reset transient flags so the same instance can be re-dispatched (test-only path).</summary>
    internal void ResetForDispatch()
    {
        Target = null;
        CurrentTarget = null;
        EventPhase = EventPhase.None;
        DefaultPrevented = false;
        PropagationStopped = false;
        ImmediatePropagationStopped = false;
        Path = null;
    }
}

/// <summary>One entry of a DOM event path ("struct").</summary>
internal readonly struct EventPathEntry
{
    public required EventTarget InvocationTarget { get; init; }

    /// <summary>The target as seen from this entry's tree; null where the target is unchanged from an earlier
    /// entry.</summary>
    public required EventTarget? ShadowAdjustedTarget { get; init; }

    /// <summary>The target listeners at this entry see: the nearest shadow-adjusted target at or before it.</summary>
    public required EventTarget Target { get; init; }

    public required EventTarget? RelatedTarget { get; init; }

    /// <summary>Each touch's target retargeted against this entry, in <see cref="Event.TouchTargets"/>
    /// order.</summary>
    public required IReadOnlyList<EventTarget> TouchTargets { get; init; }

    public required bool InvocationTargetInShadowTree { get; init; }

    public required bool RootOfClosedTree { get; init; }

    public required bool SlotInClosedTree { get; init; }
}

public readonly record struct EventInit(
    bool Bubbles = false,
    bool Cancelable = false,
    bool Composed = false);

public enum EventPhase : byte
{
    None = 0,
    CapturingPhase = 1,
    AtTarget = 2,
    BubblingPhase = 3,
}
