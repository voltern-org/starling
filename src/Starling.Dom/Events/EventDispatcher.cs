using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Starling.Dom.Events;

/// <summary>
/// Implements [DOM §2.9 Dispatching events](https://dom.spec.whatwg.org/#dispatching-events).
/// </summary>
internal static class EventDispatcher
{
    [ThreadStatic]
    private static List<EventPathEntry>? t_path;

    public static bool Dispatch(EventTarget target, Event @event, Document? legacyTargetOverride = null)
    {
        Element? activationTarget = null;
        PreActivation preActivation = PreActivation.None.Instance;
        var clearTargets = false;
        List<EventPathEntry>? path = null;
        @event.DispatchFlag = true;
        @event.ListenerThrew = false;
        try
        {
            var originalRelated = @event.DispatchRelatedTarget;
            var touches = @event.TouchTargets;
            var relatedTarget = ShadowIncluding.Retarget(originalRelated, target);
            if (!ReferenceEquals(target, relatedTarget) || ReferenceEquals(target, originalRelated))
            {
                // The roots of the target and of each parent are carried up the path, so a path through a deep tree
                // costs time in proportion to its length.
                var targetRoot = (target as Node)?.GetRootNode(default);
                var firstRoot = targetRoot;
                // A listener may dispatch another event before this path is released.
                path = t_path ?? [];
                t_path = null;
                var lastTargetIndex = 0;
                // HTML can expose the document as the target of a window event.
                // The invocation target and the composed path still start at the window.
                var exposed = legacyTargetOverride ?? target;
                Append(path, target, exposed, exposed, relatedTarget, RetargetTouches(touches, target),
                    slotInClosedTree: false, inShadowTree: targetRoot is ShadowRoot);
                var isActivationEvent = HtmlActivation.IsActivationEvent(@event);
                if (isActivationEvent && target is Element element && HtmlActivation.HasActivationBehavior(element))
                {
                    activationTarget = element;
                }

                Node? slottable = target is Node targetNode && ShadowIncluding.AssignedSlot(targetNode) is not null
                    ? targetNode
                    : null;
                var slotInClosedTree = false;
                var child = target;
                var childRoot = targetRoot;

                // Retargeting against a node depends only on the root of its tree.
                var retargetedFor = (Valid: false, Root: (Node?)null);
                IReadOnlyList<EventTarget> touchTargets = [];
                var parent = GetTheParent(target, @event, firstRoot);
                while (parent is not null)
                {
                    var parentRoot = parent is not Node parentNode
                        ? null
                        : child is Node childNode && ReferenceEquals(childNode.ParentNode, parentNode)
                            ? childRoot
                            : parentNode.GetRootNode(default);
                    if (slottable is not null)
                    {
                        slottable = null;
                        if (parent is Node && parentRoot is ShadowRoot { Mode: ShadowRootMode.Closed })
                        {
                            slotInClosedTree = true;
                        }
                    }

                    if (parent is Node slotted && ShadowIncluding.AssignedSlot(slotted) is not null)
                    {
                        slottable = slotted;
                    }

                    if (parent is not Node || !retargetedFor.Valid || !ReferenceEquals(retargetedFor.Root, parentRoot))
                    {
                        relatedTarget = ShadowIncluding.Retarget(originalRelated, parent);
                        touchTargets = RetargetTouches(touches, parent);
                        retargetedFor = (parent is Node, parentRoot);
                    }

                    // [DOM] gives a window this case. Any parent that is not a node gets it too, so a non-node
                    // chain such as an IndexedDB request's keeps the original target, as in browsers.
                    if (parent is not Node
                        || target is not Node
                        || IsInRootChain(targetRoot, parentRoot))
                    {
                        if (isActivationEvent && @event.Bubbles && activationTarget is null && parent is Element candidate
                            && HtmlActivation.HasActivationBehavior(candidate))
                        {
                            activationTarget = candidate;
                        }

                        Append(path, parent, null, target, relatedTarget, touchTargets, slotInClosedTree, parentRoot is ShadowRoot);
                    }
                    else if (ReferenceEquals(parent, relatedTarget))
                    {
                        parent = null;
                    }
                    else
                    {
                        target = parent;
                        targetRoot = parentRoot;
                        if (isActivationEvent && activationTarget is null && target is Element host
                            && HtmlActivation.HasActivationBehavior(host))
                        {
                            activationTarget = host;
                        }

                        lastTargetIndex = path.Count;
                        Append(path, parent, target, target, relatedTarget, touchTargets, slotInClosedTree, parentRoot is ShadowRoot);
                    }

                    if (parent is not null)
                    {
                        child = parent;
                        childRoot = parentRoot;
                        parent = GetTheParent(parent, @event, firstRoot);
                    }

                    slotInClosedTree = false;
                }

                @event.Path = path;
                // The path stays fixed until dispatch finishes, even when listeners change the tree.
                ReadOnlySpan<EventPathEntry> entries = CollectionsMarshal.AsSpan(path);
                ref readonly var clearTargetsEntry = ref entries[lastTargetIndex];
                clearTargets = IsInShadowTree(clearTargetsEntry.ShadowAdjustedTarget)
                    || IsInShadowTree(clearTargetsEntry.RelatedTarget)
                    || (clearTargetsEntry.TouchTargets.Count > 0 && clearTargetsEntry.TouchTargets.Any(IsInShadowTree));

                if (activationTarget is not null)
                {
                    preActivation = HtmlActivation.LegacyPreActivation(activationTarget);
                }

                for (var i = entries.Length - 1; i >= 0; i--)
                {
                    @event.EventPhase = entries[i].ShadowAdjustedTarget is not null ? EventPhase.AtTarget : EventPhase.CapturingPhase;
                    Invoke(in entries[i], @event, capture: true);
                }

                for (var i = 0; i < entries.Length; i++)
                {
                    if (entries[i].ShadowAdjustedTarget is not null)
                    {
                        @event.EventPhase = EventPhase.AtTarget;
                    }
                    else if (!@event.Bubbles)
                    {
                        continue;
                    }
                    else
                    {
                        @event.EventPhase = EventPhase.BubblingPhase;
                    }

                    Invoke(in entries[i], @event, capture: false);
                }
            }
        }
        finally
        {
            // DOM §2.9 dispatch: reset eventPhase/currentTarget, clear the dispatch
            // flag, and unset the stop-propagation flags so the same event instance
            // can be dispatched again (canceled flag is preserved).
            @event.EventPhase = EventPhase.None;
            @event.CurrentTarget = null;
            @event.Path = null;
            if (path is { Capacity: <= 1024 })
            {
                path.Clear();
                t_path = path;
            }
            @event.InvocationTargetInShadowTree = false;
            @event.DispatchFlag = false;
            @event.ClearPropagationFlags();
            if (clearTargets)
            {
                @event.Target = null;
                @event.DispatchRelatedTarget = null;
            }
        }

        // DOM §2.9 dispatch step 11: activation runs after the event is reset, so its listeners see a finished
        // event and may dispatch it again.
        if (activationTarget is not null)
        {
            if (@event.DefaultPrevented)
            {
                HtmlActivation.LegacyCanceledActivation(activationTarget, preActivation);
            }
            else
            {
                HtmlActivation.Activate(activationTarget, @event, preActivation);
            }
        }

        return !@event.DefaultPrevented;
    }

    // DOM "append to an event path".
    private static void Append(List<EventPathEntry> path, EventTarget invocationTarget, EventTarget? shadowAdjustedTarget,
        EventTarget target, EventTarget? relatedTarget, IReadOnlyList<EventTarget> touchTargets, bool slotInClosedTree,
        bool inShadowTree)
        => path.Add(new EventPathEntry
        {
            InvocationTarget = invocationTarget,
            ShadowAdjustedTarget = shadowAdjustedTarget,
            Target = target,
            RelatedTarget = relatedTarget,
            TouchTargets = touchTargets,
            InvocationTargetInShadowTree = inShadowTree,
            RootOfClosedTree = invocationTarget is ShadowRoot { Mode: ShadowRootMode.Closed },
            SlotInClosedTree = slotInClosedTree,
        });

    private static bool IsInShadowTree(EventTarget? target) => target is Node node && node.GetRootNode(default) is ShadowRoot;

    // True when the tree rooted at targetRoot is the tree rooted at nodeRoot or holds it as a nested shadow tree:
    // the target's root is then a shadow-including inclusive ancestor of the node.
    private static bool IsInRootChain(Node? targetRoot, Node? nodeRoot)
    {
        for (var root = nodeRoot; root is not null; root = (root as ShadowRoot)?.Host?.GetRootNode(default))
        {
            if (ReferenceEquals(root, targetRoot))
            {
                return true;
            }
        }

        return false;
    }

    private static EventTarget[] RetargetTouches(IReadOnlyList<Touch> touches, EventTarget against)
    {
        if (touches.Count == 0)
        {
            return [];
        }
        var targets = new EventTarget[touches.Count];
        for (var i = 0; i < touches.Count; i++)
        {
            targets[i] = ShadowIncluding.Retarget(touches[i].OriginalTarget, against)!;
        }

        return targets;
    }

    // DOM "get the parent" for each kind of event target.
    private static EventTarget? GetTheParent(EventTarget target, Event @event, Node? firstRoot)
    {
        switch (target)
        {
            case ShadowRoot root:
                return !@event.Composed && ReferenceEquals(firstRoot, root)
                    ? null
                    : root.Host;
            case Document document:
                // A document without a browsing context has no window.
                return @event.Type == "load" ? null : document.WindowTarget;
            case Node node:
                return (EventTarget?)ShadowIncluding.AssignedSlot(node) ?? node.ParentNode;
            default:
                return target.GetTheParent();
        }
    }

    // DOM "invoke": the event's target is the nearest shadow-adjusted target at or before the entry.
    private static void Invoke(in EventPathEntry entry, Event @event, bool capture)
    {
        @event.Target = entry.Target;

        @event.DispatchRelatedTarget = entry.RelatedTarget;
        var touches = @event.TouchTargets;
        for (var i = 0; i < touches.Count; i++)
        {
            touches[i].Target = entry.TouchTargets[i];
        }

        if (@event.PropagationStopped)
        {
            return;
        }

        @event.InvocationTargetInShadowTree = entry.InvocationTargetInShadowTree;
        InvokeListeners(entry.InvocationTarget, @event, capture);
    }

    // DOM "inner invoke": the capturing pass runs capture listeners and the bubbling pass the others.
    private static void InvokeListeners(EventTarget target, Event @event, bool capture)
    {
        @event.CurrentTarget = target;
        // Snapshot to allow add/remove during dispatch (spec: only listeners present at start are invoked).
        var listeners = target.ListenersSnapshot();
        var needsCompact = false;

        foreach (var entry in listeners)
        {
            if (entry.Removed)
            {
                continue;
            }

            if (entry.Type != @event.Type)
            {
                continue;
            }

            if (entry.Capture != capture)
            {
                continue;
            }

            if (entry.Once)
            {
                entry.Removed = true;
                needsCompact = true;
            }

            // DOM §2.9 inner invoke: set the in-passive-listener flag while a
            // passive listener runs so its preventDefault() is a no-op.
            @event.InPassiveListener = entry.Passive;
            try
            {
                entry.Listener(@event);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                @event.ListenerThrew = true;
                // A listener's own failure does not stop the dispatch. Host cancellation does: it ends the
                // session's script, so it propagates to the host.
                EventDispatcherLog.ListenerException(NullLogger.Instance, ex, @event.Type);
            }
            finally
            {
                @event.InPassiveListener = false;
            }

            if (@event.ImmediatePropagationStopped)
            {
                break;
            }
        }

        if (needsCompact)
        {
            target.CompactListeners();
        }
    }
}

internal static partial class EventDispatcherLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "Event listener threw for event type '{EventType}'")]
    public static partial void ListenerException(ILogger logger, Exception ex, string eventType);
}
