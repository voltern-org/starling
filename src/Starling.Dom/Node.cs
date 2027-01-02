using Starling.Dom.Events;

namespace Starling.Dom;

public readonly record struct GetRootNodeOptions(bool Composed);

/// <summary>
/// Base DOM node. v1 keeps children as a simple doubly-linked list inside the
/// parent (O(1) Append/Remove, O(n) by-index lookup). See 05_DOM.md §Design choices.
/// </summary>
/// <remarks>
/// Inherits <see cref="EventTarget"/> so every node can have listeners attached
/// per [DOM §4.4](https://dom.spec.whatwg.org/#interface-node).
/// </remarks>
public abstract class Node : EventTarget
{
    public abstract NodeKind Kind { get; }

    private Node? _parentNode;
    private bool _connected;
    private bool _inShadowTree;

    public Node? ParentNode
    {
        get => _parentNode;
        internal set
        {
            _parentNode = value;
            SetConnected(value is not null && value.IsConnectedToDocument);
            SetInShadowTree(value is not null && value.IsInShadowTree);
        }
    }

    public Node? PreviousSibling { get; internal set; }
    public Node? NextSibling { get; internal set; }
    public Node? FirstChild { get; internal set; }
    public Node? LastChild { get; internal set; }

    private ChildNodeList? _childNodeList;

    /// <summary>DOM <c>childNodes</c>: one live NodeList per node.</summary>
    public DomNodeList ChildNodeList => _childNodeList ??= new ChildNodeList(this, ChildNodes.Count());

    public virtual Document? OwnerDocument { get; internal set; }

    /// <summary>True when this node is reachable from its document root — i.e.
    /// part of the live, laid-out tree (DOM <c>isConnected</c>). A node created
    /// via <c>createElement</c> but not yet inserted has an owner document but is
    /// not connected; incremental layout only batches mutations on connected
    /// nodes, since detached-subtree edits are subsumed when the subtree is
    /// attached and reconciled.</summary>
    /// <summary>DOM §4.2.2 connected: the shadow-including root is a document. Each node
    /// keeps the answer, so a read costs the same at any depth.</summary>
    internal bool IsConnectedToDocument => _connected || this is Document;

    /// <summary>True when the root of this node is a shadow root. Each node keeps the
    /// answer, so a read costs the same at any depth.</summary>
    internal bool IsInShadowTree => _inShadowTree || this is ShadowRoot;

    // A shadow root's own subtree keeps its answer, so the walk stops at hosts.
    private void SetInShadowTree(bool inShadowTree)
    {
        if (_inShadowTree == inShadowTree)
        {
            return;
        }

        for (Node? node = this; node is not null; node = node.NextInSubtree(this))
        {
            node._inShadowTree = inShadowTree;
        }
    }

    /// <summary>Records <paramref name="connected"/> on this node and its shadow-including
    /// descendants, which share its shadow-including root.</summary>
    internal void SetConnected(bool connected)
    {
        if (_connected == connected)
        {
            return;
        }

        if (FirstChild is null && this is not Element { ShadowRoot: not null })
        {
            SetConnection(connected);
            return;
        }

        var pending = new Stack<Node>();
        pending.Push(this);
        while (pending.TryPop(out var node))
        {
            node.SetConnection(connected);
            for (var child = node.FirstChild; child is not null; child = child.NextSibling)
            {
                pending.Push(child);
            }

            if (node is Element { ShadowRoot: { } shadow })
            {
                pending.Push(shadow);
            }
        }
    }

    private void SetConnection(bool connected)
    {
        _connected = connected;
        if (!connected && this is Element { LocalName: "style" or "link" } owner)
        {
            HtmlStyleElements.Disconnected(owner);
        }
    }

    public virtual string NodeName => Kind.ToString();

    public ushort NodeType => (ushort)Kind;

    public string QualifiedNodeName => this is Element element ? element.QualifiedTagName : NodeName;

    internal Document? DomOwnerDocument => this is Document ? null : OwnerDocument;

    public IReadOnlyList<Element> Children => ChildElements();

    public virtual string? NodeValue
    {
        get => null;
        set { }
    }

    public Node AppendChild(Node child) => InsertBefore(child, null);

    public Node PreAppend(Node child) => PreInsert(child, null);

    /// <summary>
    /// WHATWG DOM §4.2.3 "pre-insert(node, child)": ensure pre-insertion validity,
    /// then insert. Throws <see cref="DomException"/> with the right error name on
    /// an invalid hierarchy. The generated <c>appendChild</c>/<c>insertBefore</c>
    /// bindings dispatch here so they stay thin; the HTML parser uses the
    /// lower-level <see cref="AppendChild"/>, which does not run these checks.
    /// </summary>
    public Node PreInsert(Node child, Node? referenceChild)
    {
        ArgumentNullException.ThrowIfNull(child);
        EnsurePreInsertValidity(child, referenceChild);

        // Inserting a node before itself still removes and reinserts it, so
        // live ranges and mutation observers see the move.
        if (ReferenceEquals(referenceChild, child))
        {
            referenceChild = child.NextSibling;
        }

        return InsertBefore(child, referenceChild);
    }

    /// <summary>WHATWG DOM §4.2.3 "ensure pre-insert validity" of
    /// <paramref name="node"/> into this node before <paramref name="child"/>
    /// (null appends). Throws HierarchyRequestError or NotFoundError.</summary>
    internal void EnsurePreInsertValidity(Node node, Node? child)
        => EnsureValidHierarchy(node, child, replaced: null);

    // The replace variant differs only in that the replaced child does not
    // count as an existing element or doctype, and a doctype being replaced
    // may be replaced by an element.
    // A node with no children and no shadow root is an ancestor only of itself, so
    // appending a new node at the bottom of a deep chain does not walk the chain.
    internal bool IsHostIncludingInclusiveDescendantOf(Node node)
    {
        if (node.FirstChild is null && node is not Element { ShadowRoot: not null }
            && node is not HtmlTemplateElement { ExistingContents: not null })
        {
            return ReferenceEquals(this, node);
        }

        for (var p = (Node?)this; p is not null;
            p = p.ParentNode ?? (p as ShadowRoot)?.Host ?? (p as HtmlTemplateElement.TemplateContents)?.Host)
        {
            if (ReferenceEquals(p, node))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureValidHierarchy(Node node, Node? child, Node? replaced)
    {
        if (this is not (Document or DocumentFragment or Element))
        {
            throw DomException.Create("HierarchyRequestError",
                $"Node of type '{GetType().Name}' cannot have children");
        }

        if (IsHostIncludingInclusiveDescendantOf(node))
        {
            throw DomException.Create("HierarchyRequestError", "The new child element contains the parent");
        }

        if (child is not null && !ReferenceEquals(child.ParentNode, this))
        {
            throw DomException.Create("NotFoundError", "The reference child is not a child of this node.");
        }

        if (node is not (DocumentFragment or DocumentType or Element or CharacterData))
        {
            throw DomException.Create("HierarchyRequestError",
                $"A node of type '{node.GetType().Name}' cannot be inserted into a tree.");
        }

        if (node is Text && this is Document)
        {
            throw DomException.Create("HierarchyRequestError", "A document cannot have a Text child.");
        }

        if (node is DocumentType && this is not Document)
        {
            throw DomException.Create("HierarchyRequestError", "A doctype can only be a child of a document.");
        }

        if (this is not Document)
        {
            return;
        }

        switch (node)
        {
            case DocumentFragment fragment:
                {
                    var elements = 0;
                    for (var c = fragment.FirstChild; c is not null; c = c.NextSibling)
                    {
                        if (c is Text)
                        {
                            throw DomException.Create("HierarchyRequestError", "A document cannot have a Text child.");
                        }

                        if (c is Element)
                        {
                            elements++;
                        }
                    }

                    if (elements > 1 || (elements == 1 && ElementPlacementInvalid(child, replaced)))
                    {
                        throw DomException.Create("HierarchyRequestError", "A document can have only one element child.");
                    }

                    break;
                }

            case Element when ElementPlacementInvalid(child, replaced):
                throw DomException.Create("HierarchyRequestError", "A document can have only one element child.");

            case DocumentType when HasChildOtherThan<DocumentType>(replaced)
                || (child is null ? HasChildOtherThan<Element>(null) : HasPrecedingSibling<Element>(child)):
                throw DomException.Create("HierarchyRequestError",
                    "A document can have only one doctype, and it must precede the element.");
        }
    }

    private bool ElementPlacementInvalid(Node? child, Node? replaced)
        => HasChildOtherThan<Element>(replaced)
            || (replaced is null && child is DocumentType)
            || (child is not null && HasFollowingSibling<DocumentType>(child));

    private bool HasChildOtherThan<T>(Node? excluded) where T : Node
    {
        for (var c = FirstChild; c is not null; c = c.NextSibling)
        {
            if (c is T && !ReferenceEquals(c, excluded))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPrecedingSibling<T>(Node node) where T : Node
    {
        for (var s = node.PreviousSibling; s is not null; s = s.PreviousSibling)
        {
            if (s is T)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasFollowingSibling<T>(Node node) where T : Node
    {
        for (var s = node.NextSibling; s is not null; s = s.NextSibling)
        {
            if (s is T)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>WHATWG DOM §4.2.3 "pre-remove(child)": throws NotFoundError when
    /// the child is not a child of this node, otherwise removes it. The generated
    /// <c>removeChild</c> binding dispatches here.</summary>
    public Node PreRemove(Node child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (!ReferenceEquals(child.ParentNode, this))
        {
            throw DomException.Create("NotFoundError", "The node to be removed is not a child of this node");
        }

        return RemoveChild(child);
    }

    /// <summary>WHATWG DOM §4.2.3 "replace(child, node)": validates the hierarchy
    /// and that the old child belongs to this node, then removes the old child and
    /// inserts the new one in its place. The generated <c>replaceChild</c> binding
    /// dispatches here.</summary>
    public Node PreReplace(Node newChild, Node oldChild)
    {
        ArgumentNullException.ThrowIfNull(newChild);
        ArgumentNullException.ThrowIfNull(oldChild);
        EnsureValidHierarchy(newChild, oldChild, replaced: oldChild);
        return ReplaceChild(newChild, oldChild);
    }

    /// <summary>WHATWG DOM §4.4 "contains": true when <paramref name="other"/> is
    /// an inclusive descendant of this node. The generated binding dispatches here.</summary>
    public bool Contains(Node? other)
    {
        for (var n = other; n is not null; n = n.ParentNode)
        {
            if (ReferenceEquals(n, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>WHATWG DOM §4.4 "isSameNode": identity comparison.</summary>
    public bool IsSameNode(Node? other) => ReferenceEquals(this, other);

    /// <summary>DOM §4.4 <c>getRootNode</c>: the root of this node's tree, or
    /// its shadow-including root when <c>Composed</c> is set.</summary>
    public Node GetRootNode(GetRootNodeOptions options)
    {
        var root = this;
        while (true)
        {
            if (root.ParentNode is { } parent)
            {
                root = parent;
            }
            else if (options.Composed && root is ShadowRoot shadow)
            {
                root = shadow.Host;
            }
            else
            {
                return root;
            }
        }
    }

    /// <summary>WHATWG DOM §4.4 "isEqualNode": structural equality.</summary>
    public bool IsEqualNode(Node? other) => NodesEqual(this, other);

    /// <summary>WHATWG DOM §4.4 "normalize": merge adjacent exclusive Text nodes
    /// (CDATA sections stay separate) and drop empty ones, recursively. Live
    /// range boundaries in a merged node move into the node that absorbs it.</summary>
    public void Normalize()
    {
        var child = FirstChild;
        while (child is not null)
        {
            var next = child.NextSibling;
            if (child is Text t and not CData)
            {
                if (t.Length == 0)
                {
                    RemoveChild(child);
                }
                else if (next is Text and not CData)
                {
                    MergeFollowingText(t);
                    next = t.NextSibling;
                }
            }
            else
            {
                child.Normalize();
            }

            child = next;
        }
    }

    private void MergeFollowingText(Text node)
    {
        var data = new System.Text.StringBuilder();
        for (var n = node.NextSibling; n is Text sibling and not CData; n = n.NextSibling)
        {
            data.Append(sibling.Data);
        }

        var length = node.Length;
        node.AppendData(data.ToString());
        for (var n = node.NextSibling; n is Text sibling and not CData; n = n.NextSibling)
        {
            DomRange.OnTextMerged(sibling, node, length);
            length += sibling.Length;
        }

        while (node.NextSibling is Text sibling and not CData)
        {
            RemoveChild(sibling);
        }
    }

    /// <summary>The element children of this node, in tree order.</summary>
    public IReadOnlyList<Element> ChildElements()
    {
        var list = new List<Element>();
        for (var n = FirstChild; n is not null; n = n.NextSibling)
        {
            if (n is Element e)
            {
                list.Add(e);
            }
        }

        return list;
    }

    /// <summary>The parent node when it is an element, else null.
    /// DOM §4.4 <c>parentElement</c>.</summary>
    public Element? ParentElement => ParentNode as Element;

    /// <summary>True when this node is connected to a document.
    /// DOM §4.4 <c>isConnected</c>.</summary>
    public bool IsConnected => IsConnectedToDocument;

    /// <summary>True when this node has any children.
    /// DOM §4.4 <c>hasChildNodes()</c>.</summary>
    public bool HasChildNodes() => FirstChild is not null;

    /// <summary>The first child that is an element, else null.
    /// DOM §4.2.6 ParentNode <c>firstElementChild</c>.</summary>
    public Element? FirstElementChild
    {
        get
        {
            for (var n = FirstChild; n is not null; n = n.NextSibling)
            {
                if (n is Element e)
                {
                    return e;
                }
            }

            return null;
        }
    }

    /// <summary>The last child that is an element, else null.
    /// DOM §4.2.6 ParentNode <c>lastElementChild</c>.</summary>
    public Element? LastElementChild
    {
        get
        {
            for (var n = LastChild; n is not null; n = n.PreviousSibling)
            {
                if (n is Element e)
                {
                    return e;
                }
            }

            return null;
        }
    }

    /// <summary>The number of element children.
    /// DOM §4.2.6 ParentNode <c>childElementCount</c>.</summary>
    public int ChildElementCount
    {
        get
        {
            int count = 0;
            for (var n = FirstChild; n is not null; n = n.NextSibling)
            {
                if (n is Element)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>The next sibling that is an element, else null.
    /// DOM §4.2.8 NonDocumentTypeChildNode <c>nextElementSibling</c>.</summary>
    public Element? NextElementSibling
    {
        get
        {
            for (var n = NextSibling; n is not null; n = n.NextSibling)
            {
                if (n is Element e)
                {
                    return e;
                }
            }

            return null;
        }
    }

    /// <summary>The previous sibling that is an element, else null.
    /// DOM §4.2.8 NonDocumentTypeChildNode <c>previousElementSibling</c>.</summary>
    public Element? PreviousElementSibling
    {
        get
        {
            for (var n = PreviousSibling; n is not null; n = n.PreviousSibling)
            {
                if (n is Element e)
                {
                    return e;
                }
            }

            return null;
        }
    }

    /// <summary>WHATWG DOM §4.4 "compareDocumentPosition": the position bitmask.
    /// Cross-root order is implementation-defined but internally consistent.</summary>
    public ushort CompareDocumentPosition(Node other)
    {
        const ushort disconnected = 1, preceding = 2, following = 4, contains = 8, containedBy = 16, implementationSpecific = 32;
        if (ReferenceEquals(this, other))
        {
            return 0;
        }

        // DOM §4.4: an attribute takes its element's place in the tree and
        // comes after the element itself.
        Node? node1 = other;
        Node? node2 = this;
        AttrNode? attr1 = null;
        AttrNode? attr2 = null;
        if (node1 is AttrNode otherAttr)
        {
            attr1 = otherAttr;
            node1 = otherAttr.OwnerElement;
        }

        if (node2 is AttrNode selfAttr)
        {
            attr2 = selfAttr;
            node2 = selfAttr.OwnerElement;
            if (attr1 is not null && node1 is Element element && ReferenceEquals(node1, node2))
            {
                var attributes = element.Attributes;
                for (var i = 0; i < attributes.Count; i++)
                {
                    if (ReferenceEquals(attributes[i], attr1))
                    {
                        return implementationSpecific | preceding;
                    }

                    if (ReferenceEquals(attributes[i], attr2))
                    {
                        return implementationSpecific | following;
                    }
                }
            }
        }

        if (node1 is null || node2 is null || !ReferenceEquals(node1.GetRootNode(default), node2.GetRootNode(default)))
        {
            int selfHash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            int otherHash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(other);
            int precedingOrFollowing = otherHash < selfHash || (otherHash == selfHash && GetHashCode() < other.GetHashCode()) ? preceding : following;
            return (ushort)(disconnected | implementationSpecific | precedingOrFollowing);
        }

        var same = ReferenceEquals(node1, node2);
        if ((attr1 is null && !same && node1.Contains(node2)) || (attr2 is not null && same))
        {
            return contains | preceding;
        }

        if ((attr2 is null && !same && node2.Contains(node1)) || (attr1 is not null && same))
        {
            return containedBy | following;
        }

        return IsBeforeInTreeOrder(node1, node2) ? preceding : following;
    }

    private static bool IsBeforeInTreeOrder(Node a, Node b)
    {
        static List<Node> Path(Node n)
        {
            var path = new List<Node>();
            for (var cur = (Node?)n; cur is not null; cur = cur.ParentNode)
            {
                path.Add(cur);
            }

            path.Reverse();
            return path;
        }

        var pa = Path(a);
        var pb = Path(b);
        int min = System.Math.Min(pa.Count, pb.Count);
        for (int i = 0; i < min; i++)
        {
            if (!ReferenceEquals(pa[i], pb[i]))
            {
                var parent = i > 0 ? pa[i - 1] : null;
                if (parent is null)
                {
                    return false;
                }

                for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
                {
                    if (ReferenceEquals(child, pa[i]))
                    {
                        return true;
                    }

                    if (ReferenceEquals(child, pb[i]))
                    {
                        return false;
                    }
                }
                return false;
            }
        }
        return pa.Count < pb.Count;
    }

    private static bool NodesEqual(Node? a, Node? b)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (a.Kind != b.Kind)
        {
            return false;
        }

        switch (a)
        {
            case Element ea when b is Element eb:
                if (ea.TagName != eb.TagName || ea.Namespace != eb.Namespace)
                {
                    return false;
                }

                var attrsA = ea.Attributes;
                var attrsB = eb.Attributes;
                if (attrsA.Count != attrsB.Count)
                {
                    return false;
                }

                for (var i = 0; i < attrsA.Count; i++)
                {
                    var atA = attrsA[i];
                    var atB = eb.GetAttributeNS(atA.Namespace, atA.LocalName);
                    if (atB is null || atA.Value != atB)
                    {
                        return false;
                    }
                }
                break;
            case Text ta when b is Text tb:
                if (ta.Data != tb.Data)
                {
                    return false;
                }

                break;
            case Comment ca when b is Comment cb:
                if (ca.Data != cb.Data)
                {
                    return false;
                }

                break;
            case ProcessingInstruction pia when b is ProcessingInstruction pib:
                if (pia.Target != pib.Target || pia.Data != pib.Data)
                {
                    return false;
                }

                break;
            case DocumentType dta when b is DocumentType dtb:
                if (dta.Name != dtb.Name || dta.PublicId != dtb.PublicId || dta.SystemId != dtb.SystemId)
                {
                    return false;
                }

                break;
            case AttrNode first when b is AttrNode second:
                return first.Namespace == second.Namespace && first.LocalName == second.LocalName && first.Value == second.Value;
        }

        var ac = a.FirstChild;
        var bc = b.FirstChild;
        while (ac is not null && bc is not null)
        {
            if (!NodesEqual(ac, bc))
            {
                return false;
            }

            ac = ac.NextSibling;
            bc = bc.NextSibling;
        }
        return ac is null && bc is null;
    }

    // ParentNode / ChildNode insertion methods (WHATWG DOM §4.2.1). The node-or-
    // string coercion happens in the binding marshaller; these take the resolved
    // nodes. The generated append/prepend/before/after/replaceWith/replaceChildren
    // bindings dispatch here.

    /// <summary>ParentNode "append" (DOM §4.2.6): pre-insert the nodes, as one node, at the end.</summary>
    public void Append(IReadOnlyList<Node> nodes)
    {
        using var reactions = new CustomElementReactionScope(this);
        if (ConvertIntoNode(nodes) is { } node)
        {
            PreInsert(node, null);
        }
    }

    /// <summary>ParentNode "prepend": pre-insert the nodes, as one node, before the first child.</summary>
    public void Prepend(IReadOnlyList<Node> nodes)
    {
        using var reactions = new CustomElementReactionScope(this);
        if (ConvertIntoNode(nodes) is { } node)
        {
            PreInsert(node, FirstChild);
        }
    }

    /// <summary>ChildNode "before" (DOM §4.2.8). The nodes can include this
    /// node's siblings, so the insertion point is the first preceding sibling
    /// that is not one of them, found before the nodes move.</summary>
    public void Before(IReadOnlyList<Node> nodes)
    {
        if (ParentNode is not { } parent)
        {
            return;
        }

        using var reactions = new CustomElementReactionScope(parent);
        var viablePrevious = PreviousSibling;
        while (viablePrevious is not null && Contains(nodes, viablePrevious))
        {
            viablePrevious = viablePrevious.PreviousSibling;
        }

        if (ConvertIntoNode(nodes) is { } node)
        {
            parent.PreInsert(node, viablePrevious is null ? parent.FirstChild : viablePrevious.NextSibling);
        }
    }

    /// <summary>ChildNode "after": insert the nodes before the first following
    /// sibling that is not one of them.</summary>
    public void After(IReadOnlyList<Node> nodes)
    {
        if (ParentNode is not { } parent)
        {
            return;
        }

        using var reactions = new CustomElementReactionScope(parent);
        var viableNext = ViableNextSibling(nodes);
        if (ConvertIntoNode(nodes) is { } node)
        {
            parent.PreInsert(node, viableNext);
        }
    }

    /// <summary>ChildNode "replaceWith": replace this node with the nodes, or insert
    /// them before the viable next sibling when one of them moved this node.</summary>
    public void ReplaceWith(IReadOnlyList<Node> nodes)
    {
        if (ParentNode is not { } parent)
        {
            return;
        }

        using var reactions = new CustomElementReactionScope(parent);
        var viableNext = ViableNextSibling(nodes);
        var node = ConvertIntoNode(nodes);
        if (ReferenceEquals(ParentNode, parent))
        {
            if (node is null)
            {
                parent.RemoveChild(this);
            }
            else
            {
                parent.ReplaceChild(node, this);
            }
        }
        else if (node is not null)
        {
            parent.PreInsert(node, viableNext);
        }
    }

    /// <summary>ParentNode "replaceChildren": check the nodes, then replace all children with them.</summary>
    public void ReplaceChildren(IReadOnlyList<Node> nodes)
    {
        using var reactions = new CustomElementReactionScope(this);
        var node = ConvertIntoNode(nodes);
        if (node is not null)
        {
            EnsurePreInsertValidity(node, null);
        }

        ReplaceAll(node);
    }

    private Node? ViableNextSibling(IReadOnlyList<Node> nodes)
    {
        var viableNext = NextSibling;
        while (viableNext is not null && Contains(nodes, viableNext))
        {
            viableNext = viableNext.NextSibling;
        }

        return viableNext;
    }

    private static bool Contains(IReadOnlyList<Node> nodes, Node node)
    {
        foreach (var n in nodes)
        {
            if (ReferenceEquals(n, node))
            {
                return true;
            }
        }

        return false;
    }

    // DOM §4.2.6 "convert nodes into a node": one node stays itself; several
    // go into a new fragment of this node's document, in order.
    private Node? ConvertIntoNode(IReadOnlyList<Node> nodes)
    {
        if (nodes.Count == 0)
        {
            return null;
        }

        if (nodes.Count == 1)
        {
            return nodes[0];
        }

        var fragment = new DocumentFragment { OwnerDocument = this as Document ?? OwnerDocument };
        foreach (var n in nodes)
        {
            fragment.PreAppend(n);
        }

        return fragment;
    }


    public Node InsertBefore(Node child, Node? referenceChild) => InsertReplacing(child, referenceChild, removed: null);

    // DOM §4.2.3 "replace" and "replace all" report the nodes they removed in the
    // insertion's childList record, so one record covers the whole replacement.
    private Node InsertReplacing(Node child, Node? referenceChild, IReadOnlyList<Node>? removed)
    {
        ArgumentNullException.ThrowIfNull(child);
        using var childReactions = new CustomElementReactionScope(child);
        using var reactions = new CustomElementReactionScope(this);
        if (referenceChild is not null && referenceChild.ParentNode != this)
        {
            throw DomException.Create("NotFoundError", "The reference child is not a child of this node.");
        }

        if (child == referenceChild)
        {
            return child;
        }

        if (child == this)
        {
            throw DomException.Create("HierarchyRequestError", "A node cannot be its own child.");
        }

        if (IsHostIncludingInclusiveDescendantOf(child))
        {
            throw DomException.Create("HierarchyRequestError", "A node cannot be inserted into one of its descendants.");
        }

        if (child is DocumentFragment fragment)
        {
            // DOM §4.2.3 "insert": all of the fragment's children move into this
            // node and are reported in a SINGLE childList record whose addedNodes
            // is the whole moved set. Snapshot first — linking unlinks each node
            // from the fragment as we go.
            var moved = new List<Node>();
            for (var n = fragment.FirstChild; n is not null; n = n.NextSibling)
            {
                moved.Add(n);
            }

            if (moved.Count == 0)
            {
                return fragment;
            }
            // DOM §4.2.3: empty the fragment with the suppress-observers flag set,
            // so the per-child removal from the fragment queues no record — the
            // single insertion record below covers the whole move.
            foreach (var node in moved)
            {
                LinkChild(node, referenceChild, suppressRemoveRecord: true);
            }

            // DOM §4.2.3 "insert" step 4: the fragment's observers see one removal record.
            (fragment.OwnerDocument ?? OwnerDocument ?? this as Document)?.ChildListMutated?.Invoke(
                fragment, null, moved, null, null);
            // Capture the inserted range's siblings before any re-entrant
            // NotifyConnected can mutate the tree, then fire one record.
            var fragPrev = moved[0].PreviousSibling;
            var fragNext = moved[^1].NextSibling;
            (OwnerDocument ?? this as Document)?.ChildListMutated?.Invoke(
                this, moved, removed, fragPrev, fragNext);
            SlotChangeSignals.ChildrenChanged(this, moved, null);
            HtmlScriptElements.ChildrenInserted(this);
            foreach (var node in moved)
            {
                NotifyConnected(node);
            }

            return fragment;
        }

        LinkChild(child, referenceChild, suppressRemoveRecord: false);
        // Capture sibling positions and queue the childList MutationRecord BEFORE
        // NotifyConnected. NotifyConnected can run host hooks (e.g. execute an
        // injected <script>) that re-enter and mutate the tree, which would leave
        // child.PreviousSibling/NextSibling stale by the time the record is built.
        var insertedPrev = child.PreviousSibling;
        var insertedNext = child.NextSibling;
        (OwnerDocument ?? this as Document)?.ChildListMutated?.Invoke(
            this, new[] { child }, removed, insertedPrev, insertedNext);
        SlotChangeSignals.ChildrenChanged(this, [child], null);
        HtmlScriptElements.ChildrenInserted(this);
        NotifyConnected(child);
        return child;
    }

    /// <summary>Link a single child into the tree before <paramref name="referenceChild"/>
    /// (append when null): update sibling/parent links, owner document, live Ranges,
    /// and layout bookkeeping. Does NOT fire the childList MutationRecord or
    /// NotifyConnected — the InsertBefore caller does that once per logical insertion
    /// (so a DocumentFragment yields a single record covering all moved nodes).</summary>
    private void LinkChild(Node child, Node? referenceChild, bool suppressRemoveRecord)
    {
        child.RemoveFromParent(suppressRemoveRecord);
        child.ParentNode = this;
        child.SetOwnerDocumentRecursive(OwnerDocument ?? (this as Document));

        if (referenceChild is null)
        {
            if (LastChild is null)
            {
                FirstChild = child;
                LastChild = child;
            }
            else
            {
                LastChild.NextSibling = child;
                child.PreviousSibling = LastChild;
                LastChild = child;
            }
        }
        else
        {
            var previous = referenceChild.PreviousSibling;
            child.NextSibling = referenceChild;
            child.PreviousSibling = previous;
            referenceChild.PreviousSibling = child;
            if (previous is null)
            {
                FirstChild = child;
            }
            else
            {
                previous.NextSibling = child;
            }
        }

        _childNodeList?.ChildAdded();

        // DOM §5.3.4 "insert": update live Range boundary points now that the
        // child is linked into the tree. An appended child lands at the old
        // child count, and no boundary offset on this node can exceed that, so
        // an append moves no boundary and skips the index lookup.
        if (referenceChild is not null)
        {
            DomRange.OnChildInserted(this, child);
        }

        (OwnerDocument ?? this as Document)?.NoteChildInserted(this, child);
        HtmlDetails.Inserted(this, child);
        HtmlFormControls.ChildrenChanged(this, child, inserted: true);
        if (child is Element { IsConnectedToDocument: true } inserted && inserted.OwnerDocument is { } dialogDocument)
        {
            HtmlDialog.Inserted(inserted, dialogDocument);
        }

        HtmlImageElements.ChildrenChanged(this, child);
        HtmlMediaElements.ChildrenChanged(this, child);
        // HTML §4.2.6 "update a style block": inserting a style element, or
        // changing the children of one, replaces its sheet.
        if (this is Element { LocalName: "style" } styleParent)
        {
            HtmlStyleElements.Update(styleParent);
        }

        if (child.IsConnectedToDocument && (IsStyleElement(this) || HoldsStyleInput(child)))
        {
            (OwnerDocument ?? this as Document)?.NotifyStyleSheetsChanged();
            if (child is Element insertedRoot)
            {
                UpdateStyleBlocks(insertedRoot);
            }
        }

        var childAffectsLayout = !NeverRenders(child) && !NeverRenders(this);
        OnTreeMutated(affectsLayout: childAffectsLayout);
        if (childAffectsLayout)
        {
            var document = OwnerDocument ?? this as Document;
            document?.RecordLayoutMutation(this, LayoutChangeKind.ChildInserted);
            document?.RecordSlotTreeChange(this, child);
        }
    }

    /// <summary>If <paramref name="inserted"/> is now connected to a document
    /// that has a host hook attached, raise the connection notification for the
    /// inserted node and every shadow-including descendant, in
    /// shadow-including tree order. The engine uses this to discover
    /// <c>&lt;script&gt;</c> elements injected at runtime; pure-DOM callers pay
    /// only a null check.</summary>
    private void NotifyConnected(Node inserted)
    {
        var document = OwnerDocument ?? (this as Document);
        // Insertion into a detached subtree (such as a fragment the HTML
        // fragment parser is building) connects nothing.
        var customElementHost = document?.CustomElementReactionHost;
        if (document is null || !inserted.IsConnectedToDocument)
        {
            if (document?.MayHaveCustomFormControls == true)
            {
                HtmlFormControls.CustomFormTreeChanged(this, inserted, detached: true);
            }
            return;
        }

        // HTML queues the custom element reactions of every inserted element
        // before any inserted script runs.
        if (customElementHost is { NeedsConnectionSteps: true } host)
        {
            CustomElementConnection(host, document, inserted);
            foreach (var descendant in inserted.ShadowIncludingDescendants())
            {
                CustomElementConnection(host, document, descendant);
            }
        }
        if (document.MayHaveCustomFormControls)
        {
            HtmlFormControls.CustomFormTreeChanged(this, inserted, detached: false);
        }

        if (document.MayHoldSelectedContent)
        {
            HtmlFormControls.SelectPostConnection(inserted);
        }
        if (document.EmbeddedSizingPolicy is null && inserted is Element)
        {
            HtmlMetaElements.ConsiderEmbeddedSizing(document, inserted);
            foreach (var descendant in inserted.Descendants())
            {
                HtmlMetaElements.ConsiderEmbeddedSizing(document, descendant);
            }
        }
        if (document.NodeConnected is not null)
        {
            document.NotifyNodeConnected(inserted);
            foreach (var descendant in inserted.ShadowIncludingDescendants())
            {
                if (document.MayHoldSelectedContent)
                {
                    HtmlFormControls.SelectPostConnection(descendant);
                }
                document.NotifyNodeConnected(descendant);
            }
        }
        else if (document.MayHoldSelectedContent && inserted is Element)
        {
            for (var node = inserted.FirstChild; node is not null; node = node.NextInSubtree(inserted))
            {
                HtmlFormControls.SelectPostConnection(node);
            }
        }

        // A connection hook can start the realm that attaches these steps, so they are read afterwards.
        if (document.MetaRefreshInserted is { } refresh)
        {
            HtmlMetaElements.Connected(refresh, inserted);
            foreach (var descendant in inserted.ShadowIncludingDescendants())
            {
                HtmlMetaElements.Connected(refresh, descendant);
            }
        }

        if (document.FrameSteps is { } frames)
        {
            HtmlIFrameElements.Connected(frames, inserted);
            foreach (var descendant in inserted.ShadowIncludingDescendants())
            {
                HtmlIFrameElements.Connected(frames, descendant);
            }
        }
    }

    public Node ReplaceChild(Node newChild, Node oldChild)
    {
        ArgumentNullException.ThrowIfNull(newChild);
        ArgumentNullException.ThrowIfNull(oldChild);
        if (oldChild.ParentNode != this)
        {
            throw DomException.Create("NotFoundError", "The old child is not a child of this node.");
        }

        using var reactions = new CustomElementReactionScope(this);
        var reference = ReferenceEquals(oldChild.NextSibling, newChild) ? newChild.NextSibling : oldChild.NextSibling;
        if (newChild is DocumentFragment { FirstChild: null })
        {
            RemoveChild(oldChild);
            return oldChild;
        }

        // DOM §4.2.3 "replace": adopting the new node removes it from its parent with
        // its own record. The old child, if still a child, goes without one.
        newChild.RemoveFromParent();
        IReadOnlyList<Node>? removed = null;
        if (ReferenceEquals(oldChild.ParentNode, this))
        {
            removed = [oldChild];
            oldChild.RemoveFromParent(suppressObservers: true);
        }

        InsertReplacing(newChild, reference, removed);
        return oldChild;
    }

    /// <summary>DOM §4.2.3 "replace all": remove every child and insert
    /// <paramref name="node"/>, reported as one childList record.</summary>
    internal void ReplaceAll(Node? node)
    {
        using var reactions = new CustomElementReactionScope(this);
        var removed = new List<Node>();
        for (var child = FirstChild; child is not null; child = child.NextSibling)
        {
            removed.Add(child);
        }

        foreach (var child in removed)
        {
            child.RemoveFromParent(suppressObservers: true, replacingAll: true);
        }

        if (node is not null && node is not DocumentFragment { FirstChild: null })
        {
            InsertReplacing(node, null, removed.Count == 0 ? null : removed);
        }
        else if (removed.Count > 0)
        {
            (OwnerDocument ?? this as Document)?.ChildListMutated?.Invoke(this, null, removed, null, null);
        }
    }

    public Node RemoveChild(Node child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.ParentNode != this)
        {
            throw DomException.Create("NotFoundError", "The node is not a child of this node.");
        }

        child.RemoveFromParent();
        return child;
    }

    /// <summary>Detach this node from its parent. No-op if already orphaned.</summary>
    public void RemoveFromParent() => RemoveFromParent(suppressObservers: false);

    /// <summary>Detach this node from its parent. When <paramref name="suppressObservers"/>
    /// is set, no childList MutationRecord is queued for the removal — DOM §4.2.3
    /// "insert" sets the suppress-observers flag while emptying a DocumentFragment
    /// into its new parent, since that move is reported by the single insertion
    /// record instead. Live Ranges and NodeIterators still update either way.</summary>
    internal void RemoveFromParent(bool suppressObservers, bool replacingAll = false)
    {
        var parent = ParentNode;
        if (parent is null)
        {
            return;
        }

        using var reactions = new CustomElementReactionScope(parent);
        var customElementHost = (OwnerDocument ?? this as Document)?.CustomElementReactionHost;
        var wasConnected = customElementHost is { HasDefinitions: true } && IsConnectedToDocument;
        // HTML §4.2.4, §4.2.6: a link's or style element's sheet leaves the
        // cascade with it, and a style element's sheet follows its children.
        var removesSheet = IsConnectedToDocument && (HoldsLinkElement(this) || HoldsStyleInput(this) || IsStyleElement(parent));
        var frameRemoved = IsConnectedToDocument ? (OwnerDocument ?? this as Document)?.FrameElementRemovedHandlers : null;

        // DOM §6.3.3: notify live NodeIterators before the parent link is cleared.
        if ((OwnerDocument ?? this as Document) is { } doc)
        {
            NodeIterator.NotifyNodeRemoval(doc, this);
            if (doc.HasOpaqueRanges && IsConnectedToDocument)
            {
                OpaqueRange.DisconnectFrom(this);
                foreach (var descendant in ShadowIncludingDescendants())
                {
                    OpaqueRange.DisconnectFrom(descendant);
                }
            }
        }

        // DOM §5.3.4 "remove": update live Range boundary points before the
        // node is unlinked (needs the old parent and old index).
        DomRange.OnChildRemoving(this, parent);

        // Capture the old siblings for the childList MutationRecord before unlinking.
        var oldPrev = PreviousSibling;
        var oldNext = NextSibling;

        if (PreviousSibling is not null)
        {
            PreviousSibling.NextSibling = NextSibling;
        }
        else
        {
            parent.FirstChild = NextSibling;
        }

        if (NextSibling is not null)
        {
            NextSibling.PreviousSibling = PreviousSibling;
        }
        else
        {
            parent.LastChild = PreviousSibling;
        }

        ParentNode = null;
        PreviousSibling = null;
        NextSibling = null;
        parent._childNodeList?.ChildRemoved();
        (parent.OwnerDocument ?? parent as Document)?.NoteChildRemoved(parent, this);
        HtmlFormControls.ChildrenChanged(parent, this, inserted: false, replacingAll: replacingAll);
        HtmlImageElements.ChildrenChanged(parent, this);
        HtmlMediaElements.ChildrenChanged(parent, this);
        if (OwnerDocument is { } popoverDocument)
        {
            HtmlFocus.Removed(this, popoverDocument);
            HtmlPopover.Removed(this, popoverDocument);
            HtmlDialog.Removed(this, popoverDocument);
            HtmlFullscreen.Removed(this, popoverDocument);
        }

        var removedAffectsLayout = !NeverRenders(this) && !NeverRenders(parent);
        parent.OnTreeMutated(affectsLayout: removedAffectsLayout);
        if (removedAffectsLayout)
        {
            var document = parent.OwnerDocument ?? parent as Document;
            document?.RecordLayoutMutation(parent, LayoutChangeKind.ChildRemoved);
            document?.RecordSlotTreeChange(parent, this);
        }

        if (parent is Element { LocalName: "style" } styleParent)
        {
            HtmlStyleElements.Update(styleParent);
        }

        if (removesSheet)
        {
            (parent.OwnerDocument ?? parent as Document)?.NotifyStyleSheetsChanged();
        }

        if (!suppressObservers)
        {
            (parent.OwnerDocument ?? parent as Document)?.ChildListMutated?.Invoke(
                parent, null, new[] { this }, oldPrev, oldNext);
        }

        SlotChangeSignals.ChildrenChanged(parent, null, [this]);

        if (frameRemoved is not null)
        {
            NotifyFramesRemoved(frameRemoved);
        }

        if (wasConnected)
        {
            if (this is Element { CustomElementState: CustomElementState.Custom } root)
            {
                customElementHost!.Disconnected(root);
            }

            foreach (var descendant in ShadowIncludingDescendants())
            {
                if (descendant is Element { CustomElementState: CustomElementState.Custom } element)
                {
                    customElementHost!.Disconnected(element);
                }
            }
        }
        if (OwnerDocument?.MayHaveCustomFormControls == true)
        {
            HtmlFormControls.CustomFormTreeChanged(parent, this, detached: !wasConnected);
        }
    }

    /// <summary>
    /// DOM §4.2.3 <c>moveBefore(node, child)</c>: moves <paramref name="node"/>
    /// before <paramref name="child"/> (to the end when null) without the
    /// removing and insertion steps, so focus, running scripts, loaded frames
    /// and element state survive. Live ranges, node iterators, mutation
    /// records and custom element reactions see one move.
    /// </summary>
    /// <exception cref="DomException">HierarchyRequestError when the move
    /// leaves the shadow-including tree or breaks the hierarchy rules;
    /// NotFoundError when <paramref name="child"/> is not a child of this node.</exception>
    public void MoveBefore(Node node, Node? child)
    {
        ArgumentNullException.ThrowIfNull(node);
        using var reactions = new CustomElementReactionScope(this);
        var referenceChild = ReferenceEquals(child, node) ? node.NextSibling : child;
        Move(node, referenceChild);
    }

    // DOM §4.2.3 "move".
    private void Move(Node node, Node? child)
    {
        var composed = new GetRootNodeOptions(Composed: true);
        if (!ReferenceEquals(GetRootNode(composed), node.GetRootNode(composed)))
        {
            throw DomException.Create("HierarchyRequestError", "The node and the new parent are in different trees.");
        }

        for (Node? ancestor = this; ancestor is not null; ancestor = ancestor.ParentNode ?? (ancestor as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(ancestor, node))
            {
                throw DomException.Create("HierarchyRequestError", "A node cannot be moved into one of its descendants.");
            }
        }

        if (child is not null && !ReferenceEquals(child.ParentNode, this))
        {
            throw DomException.Create("NotFoundError", "The reference child is not a child of this node.");
        }

        if (node is not (Element or CharacterData))
        {
            throw DomException.Create("HierarchyRequestError", "Only elements and character data can be moved.");
        }

        if (node is Text && this is Document)
        {
            throw DomException.Create("HierarchyRequestError", "A document cannot hold text.");
        }

        if (this is Document && node is Element
            && (FirstElementChild is not null || child is DocumentType || (child is not null && HasFollowingSibling<DocumentType>(child))))
        {
            throw DomException.Create("HierarchyRequestError", "The document cannot hold this element there.");
        }

        var oldParent = node.ParentNode!;
        var document = OwnerDocument ?? this as Document;
        if (document is not null)
        {
            NodeIterator.NotifyNodeRemoval(document, node);
        }

        DomRange.OnChildRemoving(node, oldParent);
        var oldPrevious = node.PreviousSibling;
        var oldNext = node.NextSibling;
        node.UnlinkSiblings(oldParent);
        document?.NoteChildRemoved(oldParent, node);
        HtmlFormControls.ChildrenChanged(oldParent, node, inserted: false, moving: true);
        var removedAffectsLayout = !NeverRenders(node) && !NeverRenders(oldParent);
        oldParent.OnTreeMutated(affectsLayout: removedAffectsLayout);
        if (removedAffectsLayout)
        {
            document?.RecordLayoutMutation(oldParent, LayoutChangeKind.ChildRemoved);
            document?.RecordSlotTreeChange(oldParent, node);
        }

        var newPrevious = child is null ? LastChild : child.PreviousSibling;
        node.ParentNode = this;
        LinkSiblings(node, child);
        if (child is not null)
        {
            DomRange.OnChildInserted(this, node);
        }

        document?.NoteChildInserted(this, node);
        HtmlDetails.Inserted(this, node);
        HtmlFormControls.ChildrenChanged(this, node, inserted: true, moving: true);
        HtmlFormControls.SelectSubtreeMoved(node, oldParent);
        var insertedAffectsLayout = !NeverRenders(node) && !NeverRenders(this);
        OnTreeMutated(affectsLayout: insertedAffectsLayout);
        if (insertedAffectsLayout)
        {
            document?.RecordLayoutMutation(this, LayoutChangeKind.ChildInserted);
            document?.RecordSlotTreeChange(this, node);
        }

        // Tree order selects the first valid color scheme and orders the style sheets.
        if (document is not null && node.IsConnectedToDocument && (HoldsLinkElement(node) || HoldsStyleInput(node)))
        {
            document.NotifyStyleSheetsChanged();
        }

        if (node.IsConnectedToDocument && document?.CustomElementReactionHost is { HasDefinitions: true } host)
        {
            if (node is Element movedElement)
            {
                MovingSteps(host, movedElement);
            }

            foreach (var descendant in node.ShadowIncludingDescendants())
            {
                if (descendant is Element element)
                {
                    MovingSteps(host, element);
                }
            }
        }

        if (document?.MayHaveCustomFormControls == true)
        {
            if (oldParent != this)
            {
                HtmlFormControls.CustomFormTreeChanged(oldParent, node, detached: false);
            }
            HtmlFormControls.CustomFormTreeChanged(this, node, detached: !node.IsConnectedToDocument);
        }

        document?.ChildListMutated?.Invoke(oldParent, null, new[] { node }, oldPrevious, oldNext);
        document?.ChildListMutated?.Invoke(this, new[] { node }, null, newPrevious, child);
        SlotChangeSignals.ChildrenChanged(oldParent, null, [node]);
        SlotChangeSignals.ChildrenChanged(this, [node], null);
    }

    private static void CustomElementConnection(ICustomElementHost host, Document document, Node node)
    {
        if (node is Element element)
        {
            element.RegistryMode.Scoped?.Associate(document);
            if (element.CustomElementState is CustomElementState.Custom or CustomElementState.Undefined)
            {
                host.Connected(element);
            }
        }
        else if (node is ShadowRoot shadow)
        {
            shadow.RegistryMode.Scoped?.Associate(document);
        }
    }

    private static void MovingSteps(ICustomElementHost host, Element element)
    {
        if (element.CustomElementState == CustomElementState.Custom)
        {
            host.Moved(element);
            HtmlFormControls.UpdateFormAssociatedState(element);
        }
    }

    // Unlinks this node from parent's child list without the removing steps.
    private void UnlinkSiblings(Node parent)
    {
        if (PreviousSibling is not null)
        {
            PreviousSibling.NextSibling = NextSibling;
        }
        else
        {
            parent.FirstChild = NextSibling;
        }

        if (NextSibling is not null)
        {
            NextSibling.PreviousSibling = PreviousSibling;
        }
        else
        {
            parent.LastChild = PreviousSibling;
        }

        // An atomic move keeps its shadow-including root and connection.
        // Insertion updates the shadow-tree flag for the new parent.
        _parentNode = null;
        PreviousSibling = null;
        NextSibling = null;
        parent._childNodeList?.ChildRemoved();
    }

    // Links child into this node's child list before referenceChild, or last.
    private void LinkSiblings(Node child, Node? referenceChild)
    {
        if (referenceChild is null)
        {
            if (LastChild is null)
            {
                FirstChild = child;
                LastChild = child;
            }
            else
            {
                LastChild.NextSibling = child;
                child.PreviousSibling = LastChild;
                LastChild = child;
            }

            _childNodeList?.ChildAdded();
            return;
        }

        var previous = referenceChild.PreviousSibling;
        child.NextSibling = referenceChild;
        child.PreviousSibling = previous;
        referenceChild.PreviousSibling = child;
        if (previous is null)
        {
            FirstChild = child;
        }
        else
        {
            previous.NextSibling = child;
        }

        _childNodeList?.ChildAdded();
    }

    private void NotifyFramesRemoved(Action<Element> frameRemoved)
    {
        if (IsFrame(this))
        {
            frameRemoved((Element)this);
        }

        foreach (var descendant in ShadowIncludingDescendants())
        {
            if (IsFrame(descendant))
            {
                frameRemoved((Element)descendant);
            }
        }

        static bool IsFrame(Node node) =>
            node is Element { Namespace: Element.HtmlNamespace, LocalName: "iframe" or "frame" or "object" or "embed" };
    }

    public IEnumerable<Node> ChildNodes
    {
        get
        {
            for (var child = FirstChild; child is not null; child = child.NextSibling)
            {
                yield return child;
            }
        }
    }

    // Use this preorder walk only while the tree is stable. A public iterator
    // must still visit siblings that were pending before a caller removed a node.
    internal Node? NextInSubtree(Node? root)
    {
        return FirstChild ?? NextAfterSubtree(root);
    }

    internal Node? NextAfterSubtree(Node? root) => this == root ? null : NextSibling ?? NextAncestorSibling(root);

    private Node? NextAncestorSibling(Node? root)
    {
        for (var node = ParentNode; node is not null && node != root; node = node.ParentNode)
        {
            if (node.NextSibling is { } sibling)
            {
                return sibling;
            }
        }
        return null;
    }

    public IEnumerable<Node> Descendants()
    {
        // Iterative pre-order walk avoids unbounded recursion on hostile DOM depth.
        var stack = new Stack<Node>();
        for (var child = LastChild; child is not null; child = child.PreviousSibling)
        {
            stack.Push(child);
        }

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            for (var child = node.LastChild; child is not null; child = child.PreviousSibling)
            {
                stack.Push(child);
            }
        }
    }

    public IEnumerable<Element> DescendantElements() => Descendants().OfType<Element>();

    internal static bool IsStyleElement(Node? node) => node is Element { LocalName: "style" };

    // CSSOM §6.3 "add a CSS style sheet": the sheets of inserted style
    // elements are added in tree order, so the first title among them can
    // name the preferred style sheet set.
    private static void UpdateStyleBlocks(Element root)
    {
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is Element { LocalName: "style" } style)
            {
                HtmlStyleElements.Update(style);
            }
        }
    }

    private static bool HoldsStyleInput(Node root)
    {
        if (root is not Element element)
        {
            return false;
        }

        if (IsStyleElement(element) || HtmlMetaElements.IsColorScheme(element))
        {
            return true;
        }

        for (var node = element.FirstChild; node is not null; node = node.NextInSubtree(element))
        {
            if (IsStyleElement(node) || HtmlMetaElements.IsColorScheme(node))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HoldsLinkElement(Node root)
    {
        if (root is not Element element)
        {
            return false;
        }

        if (element.LocalName == "link")
        {
            return true;
        }

        for (var node = element.FirstChild; node is not null; node = node.NextInSubtree(element))
        {
            if (node is Element { LocalName: "link" })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The shadow-including descendants in shadow-including tree
    /// order (DOM §4.8): the descendants, with the shadow root of each host
    /// and that root's tree just after the host. Roots of every mode are
    /// entered. <see cref="Descendants"/> stops at each shadow boundary.</summary>
    public IEnumerable<Node> ShadowIncludingDescendants()
    {
        var stack = new Stack<Node>();
        PushShadowIncludingChildren(this, stack);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            PushShadowIncludingChildren(node, stack);
        }
    }

    // The shadow root is pushed last, so it leaves the stack before the
    // host's own children.
    private static void PushShadowIncludingChildren(Node node, Stack<Node> stack)
    {
        for (var child = node.LastChild; child is not null; child = child.PreviousSibling)
        {
            stack.Push(child);
        }

        if (node is Element { ShadowRoot: { } shadow })
        {
            stack.Push(shadow);
        }
    }

    // ---- Namespace lookup (DOM §4.4 "locate a namespace / prefix").
    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";

    public string? LookupNamespaceURI(string? prefix)
        => LocateNamespace(this, string.IsNullOrEmpty(prefix) ? null : prefix);

    public bool IsDefaultNamespace(string? @namespace)
        => LookupNamespaceURI(null) == (string.IsNullOrEmpty(@namespace) ? null : @namespace);

    public string? LookupPrefix(string? @namespace)
    {
        if (string.IsNullOrEmpty(@namespace))
        {
            return null;
        }

        return LocatePrefix(this is Document d ? d.DocumentElement : this as Element ?? ParentNode as Element, @namespace);
    }

    private static string? LocateNamespace(Node? node, string? prefix)
    {
        switch (node)
        {
            case AttrNode attr:
                return LocateNamespace(attr.OwnerElement, prefix);
            case Element el:
                if (prefix == "xml")
                {
                    return "http://www.w3.org/XML/1998/namespace";
                }

                if (prefix == "xmlns")
                {
                    return XmlnsNamespace;
                }

                if (!string.IsNullOrEmpty(el.Namespace) && el.Prefix == prefix)
                {
                    return el.Namespace;
                }

                foreach (var a in el.Attributes)
                {
                    if (a.Namespace != XmlnsNamespace)
                    {
                        continue;
                    }

                    var (pfx, local) = SplitName(a.Name);
                    if (pfx == "xmlns" && local == prefix)
                    {
                        return string.IsNullOrEmpty(a.Value) ? null : a.Value;
                    }

                    if (pfx is null && a.Name == "xmlns" && prefix is null)
                    {
                        return string.IsNullOrEmpty(a.Value) ? null : a.Value;
                    }
                }
                // Walk up to element ancestors only — stop at the document to avoid
                // documentElement<->Document recursion.
                return el.ParentNode is Element ep ? LocateNamespace(ep, prefix) : null;
            case Document doc:
                return doc.DocumentElement is { } de ? LocateNamespace(de, prefix) : null;
            default:
                return node?.ParentNode is Element p ? LocateNamespace(p, prefix) : null;
        }
    }

    private static string? LocatePrefix(Element? el, string ns)
    {
        for (var node = el; node is not null; node = node.ParentNode as Element)
        {
            if (node.Namespace == ns && node.Prefix is not null)
            {
                return node.Prefix;
            }

            foreach (var a in node.Attributes)
            {
                if (a.Namespace != XmlnsNamespace)
                {
                    continue;
                }

                var (pfx, local) = SplitName(a.Name);
                if (pfx == "xmlns" && a.Value == ns)
                {
                    return local;
                }
            }
        }
        return null;
    }

    private static (string? Prefix, string Local) SplitName(string name)
    {
        var i = name.IndexOf(':', StringComparison.Ordinal);
        return i >= 0 ? (name[..i], name[(i + 1)..]) : (null, name);
    }

    [ThreadStatic]
    private static List<Text>? t_textNodes;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public virtual string TextContent
    {
        get
        {
            Text? first = null;
            for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
            {
                if (node is Text { Length: > 0 } text)
                {
                    if (first is not null)
                    {
                        return JoinText(first, text);
                    }
                    first = text;
                }
            }

            return first?.Data ?? string.Empty;
        }
        set
        {
            // DOM §4.4 "string replace all".
            var document = OwnerDocument ?? this as Document;
            ReplaceAll(string.IsNullOrEmpty(value) ? null
                : document is null ? new Text(value) : document.CreateTextNode(value));
        }
    }

    // Keep only the source nodes during the walk. A second tree walk would
    // visit every intervening element again to copy the text.
    private string JoinText(Text first, Text second)
    {
        var nodes = t_textNodes ?? [];
        t_textNodes = null;
        try
        {
            nodes.Add(first);
            var length = first.Length;
            for (Node? node = second; node is not null; node = node.NextInSubtree(this))
            {
                if (node is Text { Length: > 0 } text)
                {
                    nodes.Add(text);
                    length = checked(length + text.Length);
                }
            }

            return string.Create(length, nodes, static (target, sources) =>
            {
                foreach (var text in sources)
                {
                    text.CopyTo(target);
                    target = target[text.Length..];
                }
            });
        }
        finally
        {
            if (nodes.Capacity <= 4096)
            {
                nodes.Clear();
                t_textNodes = nodes;
            }
        }
    }

    /// <summary>DOM §4.4 <c>textContent</c>: null for a document or doctype, whose setter
    /// changes nothing. <see cref="TextContent"/> gives a document its descendant text.</summary>
    public string? DomTextContent
    {
        get => this is Document or DocumentType ? null : TextContent;
        set
        {
            if (this is not (Document or DocumentType))
            {
                TextContent = value;
            }
        }
    }

    protected virtual void OnTreeMutated() => OnTreeMutated(affectsLayout: true);

    /// <summary>Variant that lets callers opt out of the layout-invalidation
    /// bump when the moved child is known not to participate in the box tree
    /// (e.g. <c>&lt;script&gt;</c>, <c>&lt;meta&gt;</c>, <c>&lt;link&gt;</c>).
    /// On real pages script-injected non-rendered elements drive most of the
    /// spurious mid-execution reflows; google.com's startup hits two forced
    /// prelayouts that this skip avoids when only such elements were appended
    /// between the reads.</summary>
    protected virtual void OnTreeMutated(bool affectsLayout)
    {
        if (OwnerDocument is { } document)
        {
            // Structural / text mutations always invalidate the mutation
            // version (observers, live collections, MutationObserver rely on
            // it). Layout invalidation is opt-out for non-rendered children.
            document.BumpMutationVersion();
            if (affectsLayout)
            {
                document.BumpLayoutInvalidationVersion();
                document.BumpRenderInvalidationVersion();
            }
        }
        else
        {
            ParentNode?.OnTreeMutated(affectsLayout);
        }
    }

    /// <summary>True for a node that produces no box and holds none: an element from
    /// <see cref="IsLayoutInvariantElement"/> in a document where layout has built no box for one.
    /// A stylesheet can give such an element a <c>display</c> value, and then its content paints.</summary>
    internal static bool NeverRenders(Node n)
        => IsLayoutInvariantElement(n) && n.OwnerDocument is not { UnrenderedElementsHaveBoxes: true };

    /// <summary>An element that never produces a box and contributes no
    /// stylesheet rules: <c>script</c>, <c>meta</c>, <c>title</c>, <c>base</c>,
    /// <c>noscript</c>, <c>template</c>. Inserting or removing it cannot
    /// change any other element's layout, so we can skip the
    /// LayoutInvalidationVersion bump. <c>&lt;style&gt;</c> and
    /// <c>&lt;link&gt;</c> are excluded (they can add author CSS that
    /// recascades layout).</summary>
    internal static bool IsLayoutInvariantElement(Node n)
    {
        if (n is not Element e)
        {
            return false;
        }

        var name = e.LocalName;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return name.Equals("script", StringComparison.OrdinalIgnoreCase)
            || name.Equals("meta", StringComparison.OrdinalIgnoreCase)
            || name.Equals("title", StringComparison.OrdinalIgnoreCase)
            || name.Equals("base", StringComparison.OrdinalIgnoreCase)
            || name.Equals("noscript", StringComparison.OrdinalIgnoreCase)
            || name.Equals("template", StringComparison.OrdinalIgnoreCase);
    }

    internal void SetOwnerDocumentRecursive(Document? document)
    {
        // Every node of a tree shares one node document, so a subtree that
        // already belongs to the document needs no walk.
        if (this is not Document && ReferenceEquals(OwnerDocument, document))
        {
            return;
        }

        if (OwnerDocument is { } oldDocument && document is not null && !ReferenceEquals(oldDocument, document))
        {
            DomRange.OnAdopting(this, oldDocument, document);
        }

        var stack = new Stack<Node>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is not Document)
            {
                var previous = node.OwnerDocument;
                node.OwnerDocument = document;
                if (node is Element owned)
                {
                    if (previous is not null && previous != document)
                    {
                        OpaqueRange.DisconnectFrom(owned);
                        HtmlImageElements.Adopted(owned);
                        if (owned.RegistryMode.Scoped is { } scoped && document is { CustomElementHost: null })
                        {
                            document.ScopedReactionHost ??= scoped;
                        }
                        else if (!previous.IsFragmentParserDocument && owned.RegistryMode != CustomElementRegistryMode.KeepNull
                            && owned.RegistryMode.Resolve(previous) is null)
                        {
                            // DOM §4.5 adopts only an effective global registry.
                            // A scoped or null parent leaves this descendant null.
                            owned.RegistryMode = owned == this || CustomElementRegistries.Inherited(owned.ParentNode) == CustomElementRegistryMode.Global
                                ? CustomElementRegistryMode.Global : CustomElementRegistryMode.Null;
                        }
                    }

                    document?.NoteElementOwned(owned);
                    if (document is not null && owned is HtmlTemplateElement { ExistingContents: { } contents }
                        && contents.OwnerDocument is { } oldOwner && oldOwner != document.TemplateDocument)
                    {
                        // Switch to the inert document only once. For a
                        // nested template the current stack has that owner.
                        if (document == document.TemplateDocument)
                        {
                            DomRange.OnAdopting(contents, oldOwner, document);
                            stack.Push(contents);
                        }
                        else
                        {
                            contents.SetOwnerDocumentRecursive(document.TemplateDocument);
                        }
                    }
                }

                if (node is ShadowRoot shadow && previous is not null && document is not null
                    && !ReferenceEquals(previous.OutsideTemplates(), document.OutsideTemplates()))
                {
                    if (shadow.RegistryMode == CustomElementRegistryMode.Null)
                    {
                        shadow.RegistryMode = CustomElementRegistryMode.Global;
                    }
                    shadow.DocumentMoves++;
                }

                if (node is Element { CustomElementState: CustomElementState.Custom } element
                    && previous is not null && document is not null && !ReferenceEquals(previous, document)
                    && (document.CustomElementReactionHost ?? previous.CustomElementReactionHost) is { } host)
                {
                    host.Adopted(element, previous, document);
                }

                // The new document's script realm, if any, takes over the
                // element's event handler content attributes.
                if (node is Element adopted && document is not null && !ReferenceEquals(previous, document) && adopted.HasAttributes())
                {
                    foreach (var attribute in adopted.Attributes)
                    {
                        attribute.OwnerDocument = document;
                        if (Element.IsEventHandlerAttributeName(attribute))
                        {
                            document.NoteEventHandlerAttribute(adopted, attribute.LocalName);
                        }
                    }
                }
            }

            PushShadowIncludingChildren(node, stack);
        }
    }
}
