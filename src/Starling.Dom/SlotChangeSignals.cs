// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>DOM §4.2.2.5 "signal a slot change" and the <c>slotchange</c> events
/// that the mutation observer microtask fires for the signal slots.</summary>
public static class SlotChangeSignals
{
    private static readonly ConditionalWeakTable<Document, MutationNotifications> States = new();
    private static readonly ConditionalWeakTable<ShadowRoot, Dictionary<Element, Node[]>> Signaled = new();

    /// <summary>Lets <paramref name="document"/> fire <c>slotchange</c>.
    /// <paramref name="queueMicrotask"/> queues a job on the document's microtask
    /// queue. Slots in a document without a scheduler are not signaled.</summary>
    public static void SetScheduler(Document document, Action<Action> queueMicrotask)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(queueMicrotask);
        Attach(document, new MutationNotifications(queueMicrotask));
    }

    internal static void Attach(Document document, MutationNotifications notifications) =>
        States.AddOrUpdate(document.OutsideTemplates(), notifications);

    // A script can also manipulate slots in documents without a Window.
    // Template contents share their source document's notification queue.
    internal static void AttachIfMissing(Document document, MutationNotifications notifications) =>
        States.TryAdd(document.OutsideTemplates(), notifications);

    // DOM §4.2.3 insert and §4.2.4 remove: the steps that assign slottables.
    internal static void ChildrenChanged(Node parent, IReadOnlyList<Node>? added, IReadOnlyList<Node>? removed)
    {
        if ((parent.OwnerDocument ?? parent as Document) is not { } document || !States.TryGetValue(document.OutsideTemplates(), out var state))
        {
            return;
        }

        if (parent is Element { ShadowRoot: { } hostRoot })
        {
            Reassign(state, hostRoot);
        }

        if ((ContainsSlot(added) || ContainsSlot(removed)) && parent.GetRootNode(default) is ShadowRoot root)
        {
            Reassign(state, root);
        }

        if (parent is Element slot && FlatTree.IsSlotElement(slot) && slot.GetRootNode(default) is ShadowRoot slotRoot
            && slotRoot.AssignedNodes(slot).Count == 0)
        {
            state.Signal(slot);
        }
    }

    // DOM §4.2.2.1: changing a slottable's slot attribute or a slot's name
    // assigns slottables again.
    internal static void AttributeChanged(Element element, string? attributeNamespace, string localName)
    {
        if (attributeNamespace is not null
            || element.OwnerDocument is not { } document
            || !States.TryGetValue(document.OutsideTemplates(), out var state))
        {
            return;
        }

        if (localName == "slot" && element.ParentNode is Element { ShadowRoot: { } hostRoot })
        {
            Reassign(state, hostRoot);
        }
        else if (localName == "name" && FlatTree.IsSlotElement(element) && element.GetRootNode(default) is ShadowRoot root)
        {
            Reassign(state, root);
        }
    }

    // HTML assign(): the manual assignment changed.
    internal static void ManualAssignmentChanged(ShadowRoot root)
    {
        if (root.OwnerDocument is { } document && States.TryGetValue(document.OutsideTemplates(), out var state))
        {
            Reassign(state, root);
        }
    }

    private static bool ContainsSlot(IReadOnlyList<Node>? nodes)
    {
        if (nodes is null)
        {
            return false;
        }

        foreach (var node in nodes)
        {
            if (node is Element element && FlatTree.IsSlotElement(element))
            {
                return true;
            }

            foreach (var descendant in node.Descendants())
            {
                if (descendant is Element inner && FlatTree.IsSlotElement(inner))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Compares each slot's assigned nodes with what script last could have
    // seen and signals every slot whose list changed, in tree order. A slot
    // that left the tree loses its assigned nodes.
    private static void Reassign(MutationNotifications state, ShadowRoot root)
    {
        var previous = Signaled.GetValue(root, static _ => new Dictionary<Element, Node[]>(ReferenceEqualityComparer.Instance));
        var current = new Dictionary<Element, Node[]>(ReferenceEqualityComparer.Instance);
        root.ForgetSlotAssignments();
        foreach (var node in root.Descendants())
        {
            if (node is not Element slot || !FlatTree.IsSlotElement(slot))
            {
                continue;
            }

            var assigned = root.AssignedNodes(slot);
            if (assigned.Count != 0)
            {
                current[slot] = [.. assigned];
            }

            if (!SameNodes(previous.GetValueOrDefault(slot), assigned))
            {
                state.Signal(slot);
            }
        }

        foreach (var (slot, _) in previous)
        {
            if (!current.ContainsKey(slot) && !ReferenceEquals(slot.GetRootNode(default), root))
            {
                state.Signal(slot);
            }
        }

        Signaled.AddOrUpdate(root, current);
    }

    private static bool SameNodes(Node[]? previous, IReadOnlyList<Node> current)
    {
        var count = previous?.Length ?? 0;
        if (count != current.Count)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!ReferenceEquals(previous![i], current[i]))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class MutationNotifications(Action<Action> queueMicrotask)
{
    private readonly SortedList<long, Action> _observers = [];
    private readonly HashSet<Element> _pending = new(ReferenceEqualityComparer.Instance);
    private readonly List<Element> _slots = [];
    private long _nextIndex;

    public MutationObserver CreateObserver(Action<MutationObserver> deliver)
    {
        var index = _nextIndex++;
        return new MutationObserver(observer =>
        {
            if (_observers.TryAdd(index, () => deliver(observer)))
            {
                QueueIfFirst();
            }
        });
    }

    public void Signal(Element slot)
    {
        if (_pending.Add(slot))
        {
            _slots.Add(slot);
            QueueIfFirst();
        }
    }

    private void QueueIfFirst()
    {
        if (_observers.Count + _slots.Count == 1)
        {
            queueMicrotask(Notify);
        }
    }

    // DOM §4.3 snapshots both sets before invoking script. Reentrant changes
    // can schedule another notification, even for the same slot.
    private void Notify()
    {
        var observers = _observers.Values.ToArray();
        var slots = _slots.ToArray();
        _observers.Clear();
        _slots.Clear();
        _pending.Clear();
        foreach (var deliver in observers)
        {
            deliver();
        }

        foreach (var slot in slots)
        {
            slot.DispatchEvent(new Event("slotchange", new EventInit(Bubbles: true)) { IsTrusted = true });
        }
    }
}
