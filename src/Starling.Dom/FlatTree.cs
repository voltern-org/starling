// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>
/// The flattened element tree of CSS Shadow 1 §4.1, computed on demand: a
/// shadow host is filled with the children of its shadow root, and a slot in
/// a shadow tree with the nodes assigned to it. Style inheritance and box
/// construction walk this tree; selectors and script walk the node trees.
/// </summary>
public static class FlatTree
{
    public static bool IsSlotElement(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.LocalName == "slot" && element.Namespace == Element.HtmlNamespace;
    }

    /// <summary>The flat tree children of <paramref name="parent"/>: the
    /// shadow root's children for a host; the assigned nodes for a slot that
    /// has any, else the slot's own children as fallback; the DOM children
    /// for any other node.</summary>
    public static FlatChildren Children(Node parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent is Element element)
        {
            if (element.ShadowRoot is { } shadow)
            {
                return new FlatChildren(shadow.FirstChild, assigned: null);
            }

            if (IsSlotElement(element) && element.GetRootNode(default) is ShadowRoot root)
            {
                var assigned = root.AssignedNodes(element);
                if (assigned.Count > 0)
                {
                    return new FlatChildren(first: null, assigned);
                }
            }
        }

        return new FlatChildren(parent.FirstChild, assigned: null);
    }

    /// <summary>True when <paramref name="element"/> is in the flat tree of a
    /// document: it is connected, no ancestor is a child of a shadow host that
    /// no slot takes, and no ancestor is fallback content of a slot that has
    /// assigned nodes.</summary>
    public static bool Contains(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return ContainsNode(element);
    }

    internal static bool ContainsNode(Node node)
    {
        if (!node.IsConnected)
        {
            return false;
        }

        while (node.ParentNode is { } parent)
        {
            switch (parent)
            {
                case ShadowRoot shadow:
                    node = shadow.Host;
                    break;
                case Element { ShadowRoot: { } shadow }:
                    if (shadow.AssignedSlot(node) is not { } assignedSlot)
                    {
                        return false;
                    }

                    node = assignedSlot;
                    break;
                case Element slot when IsSlotElement(slot) && slot.GetRootNode(default) is ShadowRoot root && root.AssignedNodes(slot).Count > 0:
                    return false;
                default:
                    node = parent;
                    break;
            }
        }

        return true;
    }

    /// <summary>The element whose computed style <paramref name="element"/>
    /// inherits from: the host for a child of a shadow root, the assigned slot
    /// for a child of a host, else the parent element. A child of a host that
    /// no slot takes is outside the flat tree and answers with the host, so a
    /// computed style query on it still resolves.</summary>
    public static Element? InheritanceParent(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.ParentNode switch
        {
            ShadowRoot shadow => shadow.Host,
            Element { ShadowRoot: { } shadow } host => shadow.AssignedSlot(element) ?? host,
            var parent => parent as Element,
        };
    }
}

/// <summary>The children of one node in the flat tree. Enumerates without
/// allocating.</summary>
public readonly struct FlatChildren
{
    private readonly Node? _first;
    private readonly IReadOnlyList<Node>? _assigned;

    internal FlatChildren(Node? first, IReadOnlyList<Node>? assigned)
    {
        _first = first;
        _assigned = assigned;
    }

    public Enumerator GetEnumerator() => new(_first, _assigned);

    public struct Enumerator
    {
        private readonly IReadOnlyList<Node>? _assigned;
        private Node? _next;
        private int _index;

        internal Enumerator(Node? first, IReadOnlyList<Node>? assigned)
        {
            _next = first;
            _assigned = assigned;
            _index = 0;
            Current = null!;
        }

        public Node Current { get; private set; }

        public bool MoveNext()
        {
            if (_assigned is not null)
            {
                if (_index >= _assigned.Count)
                {
                    return false;
                }

                Current = _assigned[_index++];
                return true;
            }

            if (_next is null)
            {
                return false;
            }

            Current = _next;
            _next = _next.NextSibling;
            return true;
        }
    }
}
