using System.Runtime.CompilerServices;

namespace Starling.Dom;

/// <summary>
/// DOM §4.6 — Live Range. Represents a contiguous portion of the DOM tree
/// defined by two boundary points (start, end), each a (node, offset) pair.
/// Offsets into CharacterData nodes are code-unit offsets into the character
/// data; offsets into other nodes count child nodes.
/// </summary>
/// <remarks>
/// Named <c>DomRange</c> (not <c>Range</c>) to avoid a collision with
/// <see cref="System.Range"/> and the JS engine's RangeErrorPrototype slot.
/// The JS-visible name is "Range" — the binding layer installs it under that key.
/// </remarks>
public sealed class DomRange : IAbstractRange
{
    // §4.6: A range has a start and an end, both boundary points.
    // A boundary point is a (node, offset) tuple.

    public Node StartContainer
    {
        get;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                Selection?.RangeBoundaryChanged();
            }
        }
    }

    public int StartOffset
    {
        get;
        private set
        {
            if (field != value)
            {
                field = value;
                Selection?.RangeBoundaryChanged();
            }
        }
    }

    public Node EndContainer
    {
        get;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                Selection?.RangeBoundaryChanged();
            }
        }
    }

    public int EndOffset
    {
        get;
        private set
        {
            if (field != value)
            {
                field = value;
                Selection?.RangeBoundaryChanged();
            }
        }
    }

    /// <summary>The selection this range is the range of, or null. It hears of every boundary change.</summary>
    internal DomSelection? Selection { get; set; }

    /// <summary>§4.6 — collapsed: start and end are the same boundary point.</summary>
    public bool Collapsed => ReferenceEquals(StartContainer, EndContainer) && StartOffset == EndOffset;

    /// <summary>§4.6 — commonAncestorContainer: the deepest node that contains
    /// both boundary points.</summary>
    public Node CommonAncestorContainer
    {
        get
        {
            // Walk from start container; stop when we reach an inclusive ancestor of end.
            var container = StartContainer;
            while (!IsInclusiveAncestor(container, EndContainer))
            {
                container = container.ParentNode!;
            }

            return container;
        }
    }

    // -----------------------------------------------------------------------
    // Constructors

    /// <summary>Create a collapsed range at (document, 0) — the §4.6
    /// "new Range()" initializer. The document is the associated document
    /// for the "new Range()" constructor; it is the owner document of the
    /// current page.</summary>
    public DomRange(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        StartContainer = document;
        StartOffset = 0;
        EndContainer = document;
        EndOffset = 0;
        Register(document);
    }

    private DomRange(Node startContainer, int startOffset, Node endContainer, int endOffset)
    {
        StartContainer = startContainer;
        StartOffset = startOffset;
        EndContainer = endContainer;
        EndOffset = endOffset;
        if ((startContainer.OwnerDocument ?? startContainer as Document) is { } d)
        {
            Register(d);
        }
    }

    // ---- Live-range registry (§5.3.4 mutation algorithms) -------------------
    //
    // Per-document weak list of ranges. CharacterData mutations call
    // OnReplaceData on the modified node, and each registered range whose
    // boundary points into that node is shifted per the spec.

    private static readonly ConditionalWeakTable<Document, List<WeakReference<DomRange>>> LiveRanges = new();

    // The document this range last registered with, so boundary moves within
    // one document skip the registry.
    private Document? _registeredDocument;

    private void Register(Document doc)
    {
        _registeredDocument = doc;
        var list = LiveRanges.GetValue(doc, static _ => []);
        lock (list)
        {
            foreach (var weak in list)
            {
                if (weak.TryGetTarget(out var range) && range == this)
                {
                    return;
                }
            }
            list.Add(new WeakReference<DomRange>(this));
        }
    }

    private void TrackDocumentOf(Node node)
    {
        if ((node.OwnerDocument ?? node as Document) is { } doc && !ReferenceEquals(doc, _registeredDocument))
        {
            Register(doc);
        }
    }

    /// <summary>Ranges are found through their nodes' document, so a range
    /// with a boundary in <paramref name="root"/>'s subtree must follow the
    /// subtree into <paramref name="newDocument"/>.</summary>
    internal static void OnAdopting(Node root, Document oldDocument, Document newDocument)
    {
        if (!LiveRanges.TryGetValue(oldDocument, out var list))
        {
            return;
        }

        // Registration can take a second document's lock. Release this one first.
        WeakReference<DomRange>[] snapshot;
        lock (list)
        {
            snapshot = [.. list];
        }

        foreach (var wr in snapshot)
        {
            if (wr.TryGetTarget(out var range)
                && (IsInclusiveAncestor(root, range.StartContainer) || IsInclusiveAncestor(root, range.EndContainer)))
            {
                range.Register(newDocument);
            }
        }
    }

    /// <summary>DOM §5.3.4 — when a CharacterData node has data replaced at
    /// <paramref name="offset"/> (deleting <paramref name="count"/> code
    /// units, inserting <paramref name="insertedLength"/>), adjust any live
    /// Range whose boundary points into the node.</summary>
    public static void OnReplaceData(CharacterData node, int offset, int count, int insertedLength)
    {
        ArgumentNullException.ThrowIfNull(node);
        var doc = node.OwnerDocument;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return;
        }

        UpdateRanges(list, (node, offset, count, insertedLength), static (range, edit) =>
            range.ShiftForCharacterDataReplace(edit.node, edit.offset, edit.count, edit.insertedLength));
    }

    // Boundary adjustments only write fields on the ranges. They cannot
    // register another range or call user code while the list is locked.
    private static void UpdateRanges<T>(List<WeakReference<DomRange>> list, T state, Action<DomRange, T> update)
    {
        lock (list)
        {
            var hasDeadEntries = false;
            foreach (var weak in list)
            {
                if (weak.TryGetTarget(out var range))
                {
                    update(range, state);
                }
                else
                {
                    hasDeadEntries = true;
                }
            }

            if (hasDeadEntries)
            {
                list.RemoveAll(static weak => !weak.TryGetTarget(out _));
            }
        }
    }

    /// <summary>DOM §5.3.4 "split a Text node" — after splitting
    /// <paramref name="original"/> at <paramref name="offset"/>, half of the
    /// data is now in <paramref name="newText"/>. Adjust ranges whose
    /// boundary points fell past the split point.</summary>
    public static void OnSplitText(Text original, Text newText, int offset)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(newText);
        var doc = original.OwnerDocument;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return;
        }

        var parent = original.ParentNode;
        var newTextIndex = parent is null ? -1 : IndexOf(newText);
        UpdateRanges(list, (original, newText, offset, parent, newTextIndex), static (range, edit) =>
        {
            var (original, newText, offset, parent, newTextIndex) = edit;
            // Boundary on original past offset → move to newText with shifted offset.
            if (ReferenceEquals(range.StartContainer, original) && range.StartOffset > offset)
            {
                range.StartContainer = newText;
                range.StartOffset -= offset;
            }
            if (ReferenceEquals(range.EndContainer, original) && range.EndOffset > offset)
            {
                range.EndContainer = newText;
                range.EndOffset -= offset;
            }
            // §5.3.4 splitText special substep — a boundary on the parent whose
            // offset equals newText's index gains 1. (Boundaries strictly past
            // newText's index were already shifted by OnNodeInserted when
            // newText was linked into the tree.)
            if (parent is not null)
            {
                if (ReferenceEquals(range.StartContainer, parent) && range.StartOffset == newTextIndex)
                {
                    range.StartOffset++;
                }

                if (ReferenceEquals(range.EndContainer, parent) && range.EndOffset == newTextIndex)
                {
                    range.EndOffset++;
                }
            }
        });
    }

    /// <summary>DOM §4.4 normalize step 6: <paramref name="merged"/> is about
    /// to be removed after its data was appended to <paramref name="target"/>
    /// at <paramref name="offset"/>. Boundaries in or just before it move into
    /// the target.</summary>
    internal static void OnTextMerged(Text merged, Text target, int offset)
    {
        var doc = merged.OwnerDocument;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return;
        }

        UpdateRanges(list, (merged, target, offset, merged.ParentNode, IndexOf(merged)), static (range, edit) =>
        {
            var (merged, target, offset, parent, index) = edit;
            if (ReferenceEquals(range.StartContainer, merged))
            {
                range.StartContainer = target;
                range.StartOffset += offset;
            }
            else if (ReferenceEquals(range.StartContainer, parent) && range.StartOffset == index)
            {
                range.StartContainer = target;
                range.StartOffset = offset;
            }

            if (ReferenceEquals(range.EndContainer, merged))
            {
                range.EndContainer = target;
                range.EndOffset += offset;
            }
            else if (ReferenceEquals(range.EndContainer, parent) && range.EndOffset == index)
            {
                range.EndContainer = target;
                range.EndOffset = offset;
            }
        });
    }

    // Tree mutations report the node, not its index: finding an index walks
    // the sibling list, so it is only done for a document that has live ranges.

    /// <summary>Tree-mutation form of <see cref="OnNodeInserted"/> for one
    /// <paramref name="child"/> already linked into <paramref name="parent"/>.</summary>
    internal static void OnChildInserted(Node parent, Node child)
    {
        if (HasLiveRanges(parent))
        {
            OnNodeInserted(parent, IndexOf(child), 1);
        }
    }

    /// <summary>Tree-mutation form of <see cref="OnNodeRemoved"/> for a
    /// <paramref name="node"/> still linked into <paramref name="oldParent"/>.</summary>
    internal static void OnChildRemoving(Node node, Node oldParent)
    {
        if (HasLiveRanges(oldParent))
        {
            OnNodeRemoved(node, oldParent, IndexOf(node));
        }
    }

    private static bool HasLiveRanges(Node node)
    {
        var doc = node.OwnerDocument ?? node as Document;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return false;
        }

        lock (list)
        {
            return list.Count > 0;
        }
    }

    /// <summary>DOM §5.3.4 "insert" — after a node has been
    /// inserted into <paramref name="parent"/> at <paramref name="index"/>
    /// (inserting <paramref name="count"/> child nodes), shift any live Range
    /// boundary that points at <paramref name="parent"/> past the insertion
    /// point. Called AFTER the node is linked into the tree.</summary>
    public static void OnNodeInserted(Node parent, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var doc = parent.OwnerDocument ?? parent as Document;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return;
        }

        UpdateRanges(list, (parent, index, count), static (range, edit) =>
        {
            var (parent, index, count) = edit;
            // §5.3.4 insert: "For each live range whose start node is parent and
            // start offset is greater than index, increase its start offset by
            // count." Same for end.
            if (ReferenceEquals(range.StartContainer, parent) && range.StartOffset > index)
            {
                range.StartOffset += count;
            }

            if (ReferenceEquals(range.EndContainer, parent) && range.EndOffset > index)
            {
                range.EndOffset += count;
            }
        });
    }

    /// <summary>DOM §5.3.4 — when <paramref name="node"/> is being removed
    /// from <paramref name="oldParent"/>, ranges whose boundary points were
    /// inside or just past the node collapse / shift accordingly.</summary>
    public static void OnNodeRemoved(Node node, Node oldParent, int oldIndex)
    {
        ArgumentNullException.ThrowIfNull(node);
        var doc = oldParent.OwnerDocument ?? oldParent as Document;
        if (doc is null || !LiveRanges.TryGetValue(doc, out var list))
        {
            return;
        }

        UpdateRanges(list, (node, oldParent, oldIndex), static (range, edit) =>
            range.ShiftForNodeRemoval(edit.node, edit.oldParent, edit.oldIndex));
        doc.ExistingSelection?.RemovingShadowAncestor(node, oldParent, oldIndex);
    }

    private void ShiftForCharacterDataReplace(CharacterData node, int offset, int count, int insertedLength)
    {
        if (ReferenceEquals(StartContainer, node))
        {
            StartOffset = OffsetAfterReplace(StartOffset, offset, count, insertedLength);
        }

        if (ReferenceEquals(EndContainer, node))
        {
            EndOffset = OffsetAfterReplace(EndOffset, offset, count, insertedLength);
        }
    }

    // DOM “replace data”: the replaced interval includes its trailing boundary.
    internal static int OffsetAfterReplace(int position, int offset, int count, int insertedLength) =>
        position > offset + count ? position - count + insertedLength : Math.Min(position, offset);

    private void ShiftForNodeRemoval(Node removed, Node parent, int oldIndex)
    {
        // §5.3.4 "remove": for each range whose container is an inclusive
        // descendant of removed, set container to parent, offset to oldIndex.
        if (IsInclusiveAncestor(removed, StartContainer))
        {
            StartContainer = parent;
            StartOffset = oldIndex;
        }
        if (IsInclusiveAncestor(removed, EndContainer))
        {
            EndContainer = parent;
            EndOffset = oldIndex;
        }
        // For ranges whose container is the parent and whose offset is greater
        // than oldIndex, decrease by 1 (the removed child shifted everything
        // after it down).
        if (ReferenceEquals(StartContainer, parent) && StartOffset > oldIndex)
        {
            StartOffset--;
        }

        if (ReferenceEquals(EndContainer, parent) && EndOffset > oldIndex)
        {
            EndOffset--;
        }
    }

    // -----------------------------------------------------------------------
    // Setters (§4.6.3)

    /// <summary>§4.6.3 set the start.</summary>
    public void SetStart(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateNotDocumentType(node, "setStart");
        ValidateOffset(node, offset, "setStart");
        Selection?.BeforeRangeEdit(this);
        TrackDocumentOf(node);

        // If the new start is after the old end (or in a different tree),
        // collapse to the new start.
        if (!SameRoot(node, EndContainer) || ComparePoints(node, offset, EndContainer, EndOffset) > 0)
        {
            StartContainer = node;
            StartOffset = offset;
            EndContainer = node;
            EndOffset = offset;
        }
        else
        {
            StartContainer = node;
            StartOffset = offset;
        }
    }

    /// <summary>§4.6.3 set the end.</summary>
    public void SetEnd(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateNotDocumentType(node, "setEnd");
        ValidateOffset(node, offset, "setEnd");
        Selection?.BeforeRangeEdit(this);
        TrackDocumentOf(node);

        // If the new end is before the old start (or in a different tree),
        // collapse to the new end.
        if (!SameRoot(node, StartContainer) || ComparePoints(node, offset, StartContainer, StartOffset) < 0)
        {
            StartContainer = node;
            StartOffset = offset;
            EndContainer = node;
            EndOffset = offset;
        }
        else
        {
            EndContainer = node;
            EndOffset = offset;
        }
    }

    /// <summary>§4.6.3 setStartBefore.</summary>
    public void SetStartBefore(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var parent = node.ParentNode ?? throw DomRangeException.Create("InvalidNodeTypeError",
            "setStartBefore: node has no parent");
        SetStart(parent, IndexOf(node));
    }

    /// <summary>§4.6.3 setStartAfter.</summary>
    public void SetStartAfter(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var parent = node.ParentNode ?? throw DomRangeException.Create("InvalidNodeTypeError",
            "setStartAfter: node has no parent");
        SetStart(parent, IndexOf(node) + 1);
    }

    /// <summary>§4.6.3 setEndBefore.</summary>
    public void SetEndBefore(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var parent = node.ParentNode ?? throw DomRangeException.Create("InvalidNodeTypeError",
            "setEndBefore: node has no parent");
        SetEnd(parent, IndexOf(node));
    }

    /// <summary>§4.6.3 setEndAfter.</summary>
    public void SetEndAfter(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var parent = node.ParentNode ?? throw DomRangeException.Create("InvalidNodeTypeError",
            "setEndAfter: node has no parent");
        SetEnd(parent, IndexOf(node) + 1);
    }

    /// <summary>§4.6.3 collapse(toStart?). Default is toStart=false (collapse to end).</summary>
    public void Collapse(bool toStart = false)
    {
        Selection?.BeforeRangeEdit(this);
        if (toStart)
        {
            EndContainer = StartContainer;
            EndOffset = StartOffset;
        }
        else
        {
            StartContainer = EndContainer;
            StartOffset = EndOffset;
        }
    }

    /// <summary>§4.6.3 selectNode.</summary>
    public void SelectNode(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var parent = node.ParentNode ?? throw DomRangeException.Create("InvalidNodeTypeError",
            "selectNode: node has no parent");
        var index = IndexOf(node);
        Selection?.BeforeRangeEdit(this);
        TrackDocumentOf(parent);
        StartContainer = parent;
        StartOffset = index;
        EndContainer = parent;
        EndOffset = index + 1;
    }

    /// <summary>§4.6.3 selectNodeContents.</summary>
    public void SelectNodeContents(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "selectNodeContents: cannot select a doctype node");
        }

        Selection?.BeforeRangeEdit(this);
        TrackDocumentOf(node);
        StartContainer = node;
        StartOffset = 0;
        EndContainer = node;
        EndOffset = NodeLength(node);
    }

    // -----------------------------------------------------------------------
    // Comparison (§4.6.4)

    public const int START_TO_START = 0;
    public const int START_TO_END = 1;
    public const int END_TO_END = 2;
    public const int END_TO_START = 3;

    /// <summary>§4.6.4 compareBoundaryPoints.</summary>
    public int CompareBoundaryPoints(int how, DomRange other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (how is < 0 or > 3)
        {
            throw DomRangeException.Create("NotSupportedError", $"compareBoundaryPoints: invalid 'how' argument {how}");
        }

        // If the two ranges are not in the same tree, throw WrongDocumentError.
        if (!SameRoot(StartContainer, other.StartContainer))
        {
            throw DomRangeException.Create("WrongDocumentError",
                "compareBoundaryPoints: ranges are not in the same tree");
        }

        Node thisPoint, otherPoint;
        int thisOffset, otherOffset;

        switch (how)
        {
            case START_TO_START:
                thisPoint = StartContainer; thisOffset = StartOffset;
                otherPoint = other.StartContainer; otherOffset = other.StartOffset;
                break;
            case START_TO_END:
                thisPoint = EndContainer; thisOffset = EndOffset;
                otherPoint = other.StartContainer; otherOffset = other.StartOffset;
                break;
            case END_TO_END:
                thisPoint = EndContainer; thisOffset = EndOffset;
                otherPoint = other.EndContainer; otherOffset = other.EndOffset;
                break;
            case END_TO_START:
                thisPoint = StartContainer; thisOffset = StartOffset;
                otherPoint = other.EndContainer; otherOffset = other.EndOffset;
                break;
            default:
                throw new InvalidOperationException("unreachable");
        }

        return ComparePoints(thisPoint, thisOffset, otherPoint, otherOffset);
    }

    /// <summary>§4.6.4 comparePoint(node, offset).</summary>
    public int ComparePoint(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!SameRoot(node, StartContainer))
        {
            throw DomRangeException.Create("WrongDocumentError",
                "comparePoint: node and range are not in the same tree");
        }

        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "comparePoint: doctype node is not allowed");
        }

        ValidateOffset(node, offset, "comparePoint");

        if (ComparePoints(node, offset, StartContainer, StartOffset) < 0)
        {
            return -1;
        }

        if (ComparePoints(node, offset, EndContainer, EndOffset) > 0)
        {
            return 1;
        }

        return 0;
    }

    /// <summary>§4.6.4 isPointInRange.</summary>
    public bool IsPointInRange(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!SameRoot(node, StartContainer))
        {
            return false;
        }

        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "isPointInRange: doctype node is not allowed");
        }

        ValidateOffset(node, offset, "isPointInRange");

        return ComparePoints(node, offset, StartContainer, StartOffset) >= 0
            && ComparePoints(node, offset, EndContainer, EndOffset) <= 0;
    }

    /// <summary>§4.6.4 intersectsNode.</summary>
    public bool IntersectsNode(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!SameRoot(node, StartContainer))
        {
            return false;
        }

        var parent = node.ParentNode;
        if (parent is null)
        {
            return true; // orphan root intersects any range in the same tree
        }

        var offset = IndexOf(node);
        // The node overlaps the range if [offset, offset+1) intersects [start, end).
        return ComparePoints(parent, offset + 1, StartContainer, StartOffset) > 0
            && ComparePoints(parent, offset, EndContainer, EndOffset) < 0;
    }

    // -----------------------------------------------------------------------
    // Cloning (§4.6.5)

    /// <summary>§4.6.5 cloneRange — returns an independent copy.</summary>
    public DomRange CloneRange() =>
        new(StartContainer, StartOffset, EndContainer, EndOffset);

    /// <summary>§4.6.5 detach — no-op per current spec (ranges no longer get detached).</summary>
    public void Detach() { /* spec says no-op */ }

    // -----------------------------------------------------------------------
    // String representation (§4.6.6)

    /// <summary>§4.6.6 stringify: concatenates all text covered by the range.
    /// Walks all text nodes (CharacterData) in document order between start
    /// and end, slicing the boundary containers as needed.</summary>
    public string Stringify()
    {
        var sb = new System.Text.StringBuilder();

        if (ReferenceEquals(StartContainer, EndContainer))
        {
            // Same container — slice character data, or collect child text.
            if (StartContainer is CharacterData cd)
            {
                sb.Append(cd.Data, StartOffset, EndOffset - StartOffset);
            }
            else
            {
                // Element/Document: concatenate text from children [start, end).
                var i = 0;
                for (var c = StartContainer.FirstChild; c is not null; c = c.NextSibling)
                {
                    if (i >= StartOffset && i < EndOffset)
                    {
                        CollectText(c, sb);
                    }

                    i++;
                }
            }
            return sb.ToString();
        }

        // Walk all text descendants of the common ancestor in pre-order.
        // For each Text/CharacterData node, determine which slice to include.
        foreach (var textNode in TextNodesInPreOrder(CommonAncestorContainer))
        {
            if (ReferenceEquals(textNode, StartContainer))
            {
                sb.Append(textNode.Data, StartOffset, textNode.Data.Length - StartOffset);
            }
            else if (ReferenceEquals(textNode, EndContainer))
            {
                sb.Append(textNode.Data, 0, EndOffset);
                break; // End container is the last one.
            }
            else
            {
                // Fully contained? Check it's after start and before end.
                if (IsAfterOrAt(textNode) && IsBeforeOrAt(textNode))
                {
                    sb.Append(textNode.Data);
                }
            }
        }

        return sb.ToString();
    }

    private static void CollectText(Node node, System.Text.StringBuilder sb)
    {
        if (node is CharacterData cd) { sb.Append(cd.Data); return; }
        for (var c = node.FirstChild; c is not null; c = c.NextSibling)
        {
            CollectText(c, sb);
        }
    }

    private IEnumerable<CharacterData> TextNodesInPreOrder(Node root)
    {
        if (root is CharacterData rootCd) { yield return rootCd; yield break; }
        var stack = new Stack<Node>();
        for (var c = root.LastChild; c is not null; c = c.PreviousSibling)
        {
            stack.Push(c);
        }

        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n is CharacterData cd) { yield return cd; continue; }
            for (var c = n.LastChild; c is not null; c = c.PreviousSibling)
            {
                stack.Push(c);
            }
        }
    }

    private bool IsAfterOrAt(Node node)
    {
        // Is node at or after StartContainer?
        if (ReferenceEquals(node, StartContainer))
        {
            return true;
        }

        return ComparePoints(StartContainer, StartOffset, node, 0) <= 0;
    }

    private bool IsBeforeOrAt(Node node)
    {
        // Is node at or before EndContainer?
        if (ReferenceEquals(node, EndContainer))
        {
            return true;
        }

        return ComparePoints(node, NodeLength(node), EndContainer, EndOffset) <= 0;
    }

    // -----------------------------------------------------------------------
    // Extraction / manipulation

    /// <summary>DOM §5.5 deleteContents — remove the contained nodes, trim
    /// the partially selected character data, and collapse the range.
    /// <a href="https://dom.spec.whatwg.org/#dom-range-deletecontents">DOM §5.5</a></summary>
    public void DeleteContents()
    {
        if (Collapsed)
        {
            return;
        }

        var sn = StartContainer;
        var so = StartOffset;
        var en = EndContainer;
        var eo = EndOffset;

        if (ReferenceEquals(sn, en) && sn is CharacterData same)
        {
            same.ReplaceData((uint)so, (uint)(eo - so), string.Empty);
            return;
        }

        var nodesToRemove = NodesInRange().ToList();

        Node newNode;
        int newOffset;
        if (IsInclusiveAncestor(sn, en))
        {
            newNode = sn;
            newOffset = so;
        }
        else
        {
            var reference = sn;
            while (reference.ParentNode is { } p && !IsInclusiveAncestor(p, en))
            {
                reference = p;
            }

            newNode = reference.ParentNode!;
            newOffset = IndexOf(reference) + 1;
        }

        if (sn is CharacterData startData)
        {
            startData.ReplaceData((uint)so, (uint)(startData.Length - so), string.Empty);
        }

        foreach (var node in nodesToRemove)
        {
            node.RemoveFromParent();
        }

        if (en is CharacterData endData)
        {
            endData.ReplaceData(0, (uint)eo, string.Empty);
        }

        StartContainer = newNode;
        StartOffset = newOffset;
        EndContainer = newNode;
        EndOffset = newOffset;
    }

    // -----------------------------------------------------------------------
    // §4.6.13 cloneContents / §4.6.14 extractContents / §4.6.16 insertNode /
    // §4.6.17 surroundContents
    //
    // The spec algorithms are mechanical but long. Comments below name the
    // spec step each block implements so the implementation stays scrutable.

    /// <summary>DOM §4.6.13 — clone the range's contents into a new
    /// DocumentFragment without modifying the source tree.</summary>
    public DocumentFragment CloneContents()
    {
        var doc = StartContainer.OwnerDocument ?? (StartContainer as Document) ?? new Document();
        var fragment = doc.CreateDocumentFragment();
        if (Collapsed)
        {
            return fragment;
        }

        var sn = StartContainer; var so = StartOffset;
        var en = EndContainer; var eo = EndOffset;

        // §4.6.13 step 4 — same CharacterData container.
        if (ReferenceEquals(sn, en) && sn is CharacterData cd0)
        {
            var clone = (CharacterData)NodeClone.Shallow(cd0);
            clone.Data = SafeSubstring(cd0.Data, so, eo - so);
            fragment.AppendChild(clone);
            return fragment;
        }

        // §4.6.13 step 5–6 — common ancestor.
        var commonAncestor = sn;
        while (!IsInclusiveAncestor(commonAncestor, en))
        {
            commonAncestor = commonAncestor.ParentNode ?? throw new InvalidOperationException("range nodes have no common ancestor");
        }

        // §4.6.13 step 7–10 — partially contained children + contained children.
        Node? firstPartial = null;
        if (!IsInclusiveAncestor(sn, en))
        {
            firstPartial = FirstChildPartiallyContaining(commonAncestor, sn);
        }

        Node? lastPartial = null;
        if (!IsInclusiveAncestor(en, sn))
        {
            lastPartial = LastChildPartiallyContaining(commonAncestor, en);
        }

        var contained = new List<Node>();
        for (var c = commonAncestor.FirstChild; c is not null; c = c.NextSibling)
        {
            if (IsContainedInRange(c))
            {
                contained.Add(c);
            }
        }

        // §4.6.13 step 12 — doctype contained → HierarchyRequestError.
        foreach (var c in contained)
        {
            if (c is DocumentType)
            {
                throw DomRangeException.Create("HierarchyRequestError",
                    "cloneContents: doctype in range");
            }
        }

        // §4.6.13 step 13 — first partial is CharacterData → clone + substring.
        if (firstPartial is CharacterData fcd)
        {
            var clone = (CharacterData)NodeClone.Shallow(fcd);
            clone.Data = SafeSubstring(fcd.Data, so, fcd.Data.Length - so);
            fragment.AppendChild(clone);
        }
        else if (firstPartial is not null)
        {
            // §4.6.13 step 14 — first partial is element-ish; recurse on a subrange.
            var clone = NodeClone.Shallow(firstPartial);
            fragment.AppendChild(clone);
            var subrange = new DomRange(sn, so, firstPartial, NodeLength(firstPartial));
            var sub = subrange.CloneContents();
            // Move subfragment's children into clone.
            MoveAllChildren(sub, clone);
        }

        // §4.6.13 step 15 — fully-contained children deep-cloned.
        foreach (var c in contained)
        {
            fragment.AppendChild(NodeClone.Deep(c));
        }

        // §4.6.13 step 16 — last partial is CharacterData.
        if (lastPartial is CharacterData lcd)
        {
            var clone = (CharacterData)NodeClone.Shallow(lcd);
            clone.Data = SafeSubstring(lcd.Data, 0, eo);
            fragment.AppendChild(clone);
        }
        else if (lastPartial is not null)
        {
            // §4.6.13 step 17.
            var clone = NodeClone.Shallow(lastPartial);
            fragment.AppendChild(clone);
            var subrange = new DomRange(lastPartial, 0, en, eo);
            var sub = subrange.CloneContents();
            MoveAllChildren(sub, clone);
        }
        return fragment;
    }

    /// <summary>DOM §4.6.14 — extract the range's contents into a new
    /// DocumentFragment, mutating the source tree to remove what was
    /// extracted. After: the range is collapsed to (originalStart).</summary>
    public DocumentFragment ExtractContents()
    {
        var doc = StartContainer.OwnerDocument ?? (StartContainer as Document) ?? new Document();
        var fragment = doc.CreateDocumentFragment();
        if (Collapsed)
        {
            return fragment;
        }

        var sn = StartContainer; var so = StartOffset;
        var en = EndContainer; var eo = EndOffset;

        // §4.6.14 step 4 — same CharacterData container.
        if (ReferenceEquals(sn, en) && sn is CharacterData cd0)
        {
            var clone = (CharacterData)NodeClone.Shallow(cd0);
            clone.Data = SafeSubstring(cd0.Data, so, eo - so);
            fragment.AppendChild(clone);
            cd0.ReplaceData((uint)so, (uint)(eo - so), string.Empty);
            Collapse(true);
            return fragment;
        }

        // §4.6.14 step 5–10 — common ancestor + partials + contained.
        var commonAncestor = sn;
        while (!IsInclusiveAncestor(commonAncestor, en))
        {
            commonAncestor = commonAncestor.ParentNode ?? throw new InvalidOperationException("range nodes have no common ancestor");
        }

        Node? firstPartial = null;
        if (!IsInclusiveAncestor(sn, en))
        {
            firstPartial = FirstChildPartiallyContaining(commonAncestor, sn);
        }

        Node? lastPartial = null;
        if (!IsInclusiveAncestor(en, sn))
        {
            lastPartial = LastChildPartiallyContaining(commonAncestor, en);
        }

        var contained = new List<Node>();
        for (var c = commonAncestor.FirstChild; c is not null; c = c.NextSibling)
        {
            if (IsContainedInRange(c))
            {
                contained.Add(c);
            }
        }

        foreach (var c in contained)
        {
            if (c is DocumentType)
            {
                throw DomRangeException.Create("HierarchyRequestError",
                    "extractContents: doctype in range");
            }
        }

        // §4.6.14 step 12 — compute new boundary post-extraction. With a
        // descendant boundary, the new start is the common ancestor at the
        // index of where the start "fell into" it.
        Node newNode; int newOffset;
        if (IsInclusiveAncestor(sn, en))
        {
            newNode = sn;
            newOffset = so;
        }
        else
        {
            // ancestor of sn in commonAncestor's children that contains sn
            var reference = sn;
            while (reference.ParentNode is { } p && !ReferenceEquals(p, commonAncestor))
            {
                reference = p;
            }

            newNode = commonAncestor;
            newOffset = IndexOf(reference) + 1;
        }

        // §4.6.14 step 13 — first partial is CharacterData.
        if (firstPartial is CharacterData fcd)
        {
            var clone = (CharacterData)NodeClone.Shallow(fcd);
            clone.Data = SafeSubstring(fcd.Data, so, fcd.Data.Length - so);
            fragment.AppendChild(clone);
            fcd.ReplaceData((uint)so, (uint)(fcd.Length - so), string.Empty);
        }
        else if (firstPartial is not null)
        {
            // §4.6.14 step 14.
            var clone = NodeClone.Shallow(firstPartial);
            fragment.AppendChild(clone);
            var subrange = new DomRange(sn, so, firstPartial, NodeLength(firstPartial));
            var sub = subrange.ExtractContents();
            MoveAllChildren(sub, clone);
        }

        // §4.6.14 step 15 — append fully-contained nodes (no cloning).
        foreach (var c in contained)
        {
            fragment.AppendChild(c);
        }

        // §4.6.14 step 16 — last partial is CharacterData.
        if (lastPartial is CharacterData lcd)
        {
            var clone = (CharacterData)NodeClone.Shallow(lcd);
            clone.Data = SafeSubstring(lcd.Data, 0, eo);
            fragment.AppendChild(clone);
            lcd.ReplaceData(0, (uint)eo, string.Empty);
        }
        else if (lastPartial is not null)
        {
            var clone = NodeClone.Shallow(lastPartial);
            fragment.AppendChild(clone);
            var subrange = new DomRange(lastPartial, 0, en, eo);
            var sub = subrange.ExtractContents();
            MoveAllChildren(sub, clone);
        }

        // §4.6.14 step 18 — collapse.
        StartContainer = newNode; StartOffset = newOffset;
        EndContainer = newNode; EndOffset = newOffset;
        return fragment;
    }

    /// <summary>DOM §5.5 insertNode — insert <paramref name="node"/> at
    /// the range's start point, splitting a Text start node. A collapsed range
    /// grows to span the inserted content.
    /// <a href="https://dom.spec.whatwg.org/#concept-range-insert">DOM §5.5 insert</a></summary>
    public void InsertNode(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var start = StartContainer;
        if (start is ProcessingInstruction or Comment
            || (start is Text && start.ParentNode is null)
            || ReferenceEquals(node, start))
        {
            throw DomRangeException.Create("HierarchyRequestError",
                "insertNode: invalid insertion point");
        }

        var referenceNode = start is Text ? start : ChildAt(start, StartOffset);
        var parent = referenceNode is null ? start : referenceNode.ParentNode!;
        parent.EnsurePreInsertValidity(node, referenceNode);

        if (start is Text text)
        {
            referenceNode = text.SplitText((uint)StartOffset);
        }

        if (ReferenceEquals(node, referenceNode))
        {
            referenceNode = node.NextSibling;
        }

        node.RemoveFromParent();

        var newOffset = referenceNode is null ? NodeLength(parent) : IndexOf(referenceNode);
        newOffset += node is DocumentFragment ? NodeLength(node) : 1;

        parent.PreInsert(node, referenceNode);

        if (Collapsed)
        {
            EndContainer = parent;
            EndOffset = newOffset;
        }
    }

    /// <summary>DOM §5.5 surroundContents — extract the range's contents,
    /// insert <paramref name="newParent"/> in their place, append the contents
    /// to it, and select it.
    /// <a href="https://dom.spec.whatwg.org/#dom-range-surroundcontents">DOM §5.5</a></summary>
    public void SurroundContents(Node newParent)
    {
        ArgumentNullException.ThrowIfNull(newParent);

        foreach (var n in PartiallyContainedNodes())
        {
            if (n is not Text)
            {
                throw DomRangeException.Create("InvalidStateError",
                    "surroundContents: range partially contains non-text nodes");
            }
        }

        if (newParent is Document or DocumentType or DocumentFragment)
        {
            throw DomRangeException.Create("InvalidNodeTypeError",
                "surroundContents: newParent is not a valid wrapper");
        }

        var fragment = ExtractContents();
        newParent.ReplaceChildren([]);
        InsertNode(newParent);
        newParent.PreInsert(fragment, null);
        SelectNode(newParent);
    }

    // -----------------------------------------------------------------------
    // Step helpers

    private static string SafeSubstring(string s, int start, int length)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        if (start < 0) { length += start; start = 0; }
        if (start >= s.Length)
        {
            return string.Empty;
        }

        var avail = s.Length - start;
        return s.Substring(start, Math.Min(length, avail));
    }

    private static Node? ChildAt(Node parent, int index)
    {
        var i = 0;
        for (var c = parent.FirstChild; c is not null; c = c.NextSibling)
        {
            if (i == index)
            {
                return c;
            }

            i++;
        }
        return null;
    }

    private static void MoveAllChildren(DocumentFragment source, Node target)
        => target.PreInsert(source, null);

    /// <summary>The first child of <paramref name="ancestor"/> whose subtree
    /// contains <paramref name="boundary"/> (used for "first partially
    /// contained child" in §4.6.13/14).</summary>
    private static Node? FirstChildPartiallyContaining(Node ancestor, Node boundary)
    {
        for (var c = ancestor.FirstChild; c is not null; c = c.NextSibling)
        {
            if (IsInclusiveAncestor(c, boundary))
            {
                return c;
            }
        }

        return null;
    }

    private static Node? LastChildPartiallyContaining(Node ancestor, Node boundary)
    {
        for (var c = ancestor.LastChild; c is not null; c = c.PreviousSibling)
        {
            if (IsInclusiveAncestor(c, boundary))
            {
                return c;
            }
        }

        return null;
    }

    /// <summary>A node is "contained" in this range when both its boundary
    /// points fall inside the range (DOM §5.5 "contained"). Does not check
    /// that <paramref name="n"/> shares the range's root.</summary>
    public bool IsContainedInRange(Node n)
    {
        // start-of-range &lt;= start-of-node AND end-of-node &lt;= end-of-range
        if (ComparePoints(StartContainer, StartOffset,
                n.ParentNode ?? n, n.ParentNode is null ? 0 : IndexOf(n)) > 0)
        {
            return false;
        }

        if (ComparePoints(n.ParentNode ?? n, n.ParentNode is null ? NodeLength(n) : IndexOf(n) + 1,
                EndContainer, EndOffset) > 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>Nodes whose subtree crosses one of the range boundaries
    /// (used by surroundContents to reject partially-selected non-text
    /// nodes).</summary>
    private IEnumerable<Node> PartiallyContainedNodes()
    {
        // A node is partially contained iff it's an inclusive ancestor of
        // start or end but not both. Walk ancestors of start and end up to
        // the common ancestor.
        var seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var commonAncestor = StartContainer;
        while (!IsInclusiveAncestor(commonAncestor, EndContainer))
        {
            commonAncestor = commonAncestor.ParentNode ?? throw new InvalidOperationException("range has no common ancestor");
        }

        for (var n = StartContainer; n is not null && !ReferenceEquals(n, commonAncestor); n = n.ParentNode)
        {
            if (!IsInclusiveAncestor(n, EndContainer) && seen.Add(n))
            {
                yield return n;
            }
        }

        for (var n = EndContainer; n is not null && !ReferenceEquals(n, commonAncestor); n = n.ParentNode)
        {
            if (!IsInclusiveAncestor(n, StartContainer) && seen.Add(n))
            {
                yield return n;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Helpers

    /// <summary>DOM §4.1: node length. For CharacterData it's the number of
    /// code units; for DocumentType it's 0; for others it's childNode count.</summary>
    public static int NodeLength(Node node) => node switch
    {
        DocumentType => 0,
        CharacterData cd => cd.Data.Length,
        _ => ChildCount(node),
    };

    private static int ChildCount(Node node)
    {
        var count = 0;
        for (var c = node.FirstChild; c is not null; c = c.NextSibling)
        {
            count++;
        }

        return count;
    }

    /// <summary>Index of <paramref name="node"/> in its parent's child list (0-based).</summary>
    public static int IndexOf(Node node)
    {
        var index = 0;
        for (var c = node.ParentNode?.FirstChild; c is not null && !ReferenceEquals(c, node); c = c.NextSibling)
        {
            index++;
        }

        return index;
    }

    /// <summary>True when <paramref name="a"/> is an inclusive ancestor of <paramref name="b"/>.</summary>
    private static bool IsInclusiveAncestor(Node a, Node b)
    {
        for (var n = b; n is not null; n = n.ParentNode)
        {
            if (ReferenceEquals(n, a))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="a"/> and <paramref name="b"/> are
    /// in the same tree (have the same root node).</summary>
    private static bool SameRoot(Node a, Node b) =>
        ReferenceEquals(Root(a), Root(b));

    private static Node Root(Node n)
    {
        var cur = n;
        while (cur.ParentNode is not null)
        {
            cur = cur.ParentNode;
        }

        return cur;
    }

    /// <summary>DOM §4.4 tree order comparison of two boundary points.
    /// Returns &lt;0 if (nodeA, offsetA) is before (nodeB, offsetB),
    /// 0 if equal, &gt;0 if after.</summary>
    internal static int ComparePoints(Node nodeA, int offsetA, Node nodeB, int offsetB)
    {
        if (ReferenceEquals(nodeA, nodeB))
        {
            return offsetA.CompareTo(offsetB);
        }

        // Find positions in a pre-order list.
        // Collect ancestors of both from root downward.
        var ancestorsA = AncestorsFromRoot(nodeA);
        var ancestorsB = AncestorsFromRoot(nodeB);

        // Find first divergence in ancestor chains.
        var minLen = Math.Min(ancestorsA.Count, ancestorsB.Count);
        int i;
        for (i = 0; i < minLen; i++)
        {
            if (!ReferenceEquals(ancestorsA[i], ancestorsB[i]))
            {
                break;
            }
        }

        if (i == minLen)
        {
            // One is ancestor of other. Ancestor comes first only when the
            // deeper node is past the offset in the ancestor.
            if (ancestorsA.Count < ancestorsB.Count)
            {
                // nodeA is an ancestor of nodeB. The question: is offsetA
                // before or after the descendant's position?
                var childInA = ancestorsB[i]; // this child of nodeA that contains nodeB
                var childIndex = IndexOf(childInA);
                return offsetA <= childIndex ? -1 : 1;
            }
            else
            {
                // nodeB is ancestor of nodeA.
                var childInB = ancestorsA[i];
                var childIndex = IndexOf(childInB);
                return childIndex < offsetB ? -1 : 1;
            }
        }

        // The two siblings are ancestorsA[i] and ancestorsB[i], siblings in ancestorsA[i-1].
        // Compare their positions.
        var siblingA = ancestorsA[i];
        var siblingB = ancestorsB[i];
        for (var s = siblingA.NextSibling; s is not null; s = s.NextSibling)
        {
            if (ReferenceEquals(s, siblingB))
            {
                return -1; // A is before B
            }
        }

        return 1; // B is before A
    }

    private static List<Node> AncestorsFromRoot(Node node)
    {
        var chain = new List<Node>();
        for (var n = node; n is not null; n = n.ParentNode)
        {
            chain.Add(n);
        }

        chain.Reverse(); // root first
        return chain;
    }

    private static void ValidateNotDocumentType(Node node, string op)
    {
        // setStart/setEnd: if node is a doctype, throw InvalidNodeTypeError.
        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError",
                $"{op}: doctype nodes cannot be boundary points");
        }
    }

    private static void ValidateOffset(Node node, int offset, string op)
    {
        var len = NodeLength(node);
        if (offset < 0 || offset > len)
        {
            throw DomRangeException.Create("IndexSizeError",
                $"{op}: offset {offset} is out of range [0, {len}]");
        }
    }

    /// <summary>Enumerate nodes that are <em>fully</em> between start and end
    /// (i.e. neither the start nor end container, but wholly contained within
    /// the range). Used by Stringify and DeleteContents.</summary>
    private IEnumerable<Node> NodesInRange()
    {
        // Walk the tree in pre-order starting from the root; emit nodes that
        // are after the start and before the end.
        var root = CommonAncestorContainer;

        // Collect all descendants of the common ancestor in pre-order.
        var stack = new Stack<Node>();
        for (var c = root.LastChild; c is not null; c = c.PreviousSibling)
        {
            stack.Push(c);
        }

        while (stack.Count > 0)
        {
            var n = stack.Pop();

            var afterStart = !IsInclusiveAncestor(n, StartContainer)
                && ComparePoints(StartContainer, StartOffset, n, 0) <= 0;
            var beforeEnd = !IsInclusiveAncestor(n, EndContainer)
                && ComparePoints(n, NodeLength(n), EndContainer, EndOffset) <= 0;

            if (afterStart && beforeEnd)
            {
                yield return n;
                // Don't recurse into it — we already yielded it whole.
                continue;
            }

            // Push children for further examination.
            for (var c = n.LastChild; c is not null; c = c.PreviousSibling)
            {
                stack.Push(c);
            }
        }
    }
}

/// <summary>
/// Lightweight exception type used by DomRange internals to signal DOM
/// errors. The binding layer catches these and converts them to JS
/// <c>DOMException</c> objects. Only <see cref="DomRangeException.DomName"/> is used for routing;
/// the message is for debugging.
/// </summary>
public sealed class DomRangeException : Exception
{
    /// <summary>DOMException name, e.g. "IndexSizeError".</summary>
    public string DomName { get; }

    public DomRangeException() : base() { DomName = "Error"; }
    public DomRangeException(string message) : base(message) { DomName = "Error"; }
    public DomRangeException(string message, Exception inner) : base(message, inner) { DomName = "Error"; }

    /// <summary>Create with a DOM error name and detail message.</summary>
    public DomRangeException(string domName, string message, string? _unused) : base(message)
    {
        DomName = domName;
    }

    /// <summary>Factory: create with a DOM error name and detail message.</summary>
    public static DomRangeException Create(string domName, string message) =>
        new(domName, message, null);
}
