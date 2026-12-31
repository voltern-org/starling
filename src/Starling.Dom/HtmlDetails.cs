// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>HTML §4.11.1. Details name groups and queued toggle events.</summary>
internal static class HtmlDetails
{
    private static readonly ConditionalWeakTable<Element, PendingToggle> Pending = [];
    private static readonly ConditionalWeakTable<Document, WeakReference<Action<Action>>> InertQueues = [];
    private static readonly ConditionalWeakTable<Node, object> DetailSubtrees = [];
    private static readonly object DetailMarker = new();

    // A document without a browsing context still fires toggle events
    // on its creator's event loop. It must not keep the creator alive.
    internal static void InheritTasks(Document document, Document owner)
    {
        owner = owner.OutsideTemplates();
        if (owner.UserInteractionTaskQueue is { } queue)
        {
            InertQueues.AddOrUpdate(document, new WeakReference<Action<Action>>(queue));
        }
        else if (InertQueues.TryGetValue(owner, out var inherited))
        {
            InertQueues.AddOrUpdate(document, inherited);
        }
        else
        {
            return;
        }

        // DOMParser and document responses can set open while parsing,
        // before the document gets its task source.
        if (document.DocumentElement is { } root)
        {
            for (Node? node = root; node is not null; node = node.NextInSubtree(root))
            {
                if (node is Element { LocalName: "details" } details)
                {
                    Resume(details);
                }
            }
        }
    }

    private static void Resume(Element details)
    {
        if (Pending.TryGetValue(details, out var pending) && !pending.Queued && details.OwnerDocument is { } document)
        {
            pending.Schedule(document);
        }
    }

    // A detached fragment and a shadow root each have their own groups.
    // Inserting a subtree can join its existing groups to those in the destination.
    // The marker keeps ordinary element insertion O(1) for deep trees.
    internal static void Inserted(Node parent, Node inserted)
    {
        if (inserted is not Element)
        {
            return;
        }
        if (!DetailSubtrees.TryGetValue(inserted, out _))
        {
            if (inserted is not Element { Namespace: Element.HtmlNamespace, LocalName: "details" })
            {
                return;
            }
            DetailSubtrees.AddOrUpdate(inserted, DetailMarker);
        }
        for (Node? ancestor = parent; ancestor is not null; ancestor = ancestor.ParentNode)
        {
            if (DetailSubtrees.TryGetValue(ancestor, out _))
            {
                break;
            }
            DetailSubtrees.AddOrUpdate(ancestor, DetailMarker);
        }
        for (Node? node = inserted; node is not null; node = node.NextInSubtree(inserted))
        {
            if (node is Element { Namespace: Element.HtmlNamespace, LocalName: "details" } details)
            {
                JoinGroup(details);
                Resume(details);
            }
        }
    }

    internal static void JoinGroup(Element details)
    {
        if (details.HasAttributeNS(null, "open") && OtherOpenMember(details) is not null)
        {
            details.RemoveAttributeNS(null, "open");
        }
    }

    private static Element? OtherOpenMember(Element details)
    {
        if (details.GetAttributeNS(null, "name") is not { Length: > 0 } name)
        {
            return null;
        }
        var root = details.GetRootNode(default);
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (!ReferenceEquals(node, details)
                && node is Element { Namespace: Element.HtmlNamespace, LocalName: "details" } candidate
                && candidate.HasAttributeNS(null, "open") && candidate.GetAttributeNS(null, "name") == name)
            {
                return candidate;
            }
        }
        return null;
    }

    // [HTML] "queue a details toggle event task": a pending task keeps its old state and is replaced, so quick
    // changes fire one event.
    internal static void OpenChanged(Element details, bool wasOpen, bool isOpen)
    {
        if (wasOpen == isOpen || details.OwnerDocument is not { } document)
        {
            return;
        }

        var oldState = wasOpen ? "open" : "closed";
        if (Pending.TryGetValue(details, out var pending))
        {
            oldState = pending.OldState;
            pending.Cancelled = true;
        }

        var task = new PendingToggle(details, oldState, isOpen ? "open" : "closed");
        Pending.AddOrUpdate(details, task);
        task.Schedule(document);

        // A new open attribute wins over an old one. Queue this member's
        // event before the peer's removal queues its closing event.
        if (isOpen)
        {
            OtherOpenMember(details)?.RemoveAttributeNS(null, "open");
        }
    }

    private sealed class PendingToggle(Element details, string oldState, string newState)
    {
        public string OldState { get; } = oldState;

        public bool Cancelled { get; set; }

        public bool Queued { get; private set; }

        public void Schedule(Document document)
        {
            document = document.OutsideTemplates();
            if (InertQueues.TryGetValue(document, out var queue) && queue.TryGetTarget(out var schedule))
            {
                Queued = true;
                schedule(Fire);
            }
            else
            {
                Queued = HtmlPopover.TryQueueElementTask(document, Fire);
            }
        }

        private void Fire()
        {
            if (!Cancelled)
            {
                Pending.Remove(details);
                details.DispatchEvent(new ToggleEvent("toggle") { OldState = OldState, NewState = newState, IsTrusted = true });
            }
        }
    }
}
