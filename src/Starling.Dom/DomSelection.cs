using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>
/// W3C Selection API §3 — Selection. Each Document has at most one Selection
/// (per the spec, exposed via <c>document.getSelection()</c> /
/// <c>window.getSelection()</c>; both return the same instance). The selection
/// has an associated single Range (modern spec; the historical multi-range API
/// from Gecko is no longer in scope — <c>addRange</c> after the first is a no-op).
/// </summary>
/// <remarks>
/// The "direction" tracks which boundary point is the anchor (initial) and which
/// is the focus (movable). <c>collapse</c> creates a directionless caret;
/// <c>addRange</c> sets the direction forwards (anchor=start, focus=end);
/// <c>extend</c> / <c>setBaseAndExtent</c> can produce backwards selections
/// (anchor>focus in tree order), and the underlying Range is then anchored at
/// the lower of the two points.
/// </remarks>
public sealed class DomSelection
{
    public Document Document { get; }

    private DomRange? _range;
    private SelectionDirection _direction = SelectionDirection.Directionless;

    /// <summary>Advances whenever a selection method replaces or clears the range, so that
    /// editor state tied to one caret, such as its affinity, can tell that it moved.</summary>
    internal int Version { get; private set; }

    public DomSelection(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
    }

    /// <summary>The selection's range (the actual live Range — same identity
    /// returned by <c>getRangeAt(0)</c>), or null when the selection is empty.</summary>
    public DomRange? Range => _range;

    // [Selection API] "selectionchange event": dissociating the range, associating a new one and a change to a
    // boundary point of the associated range each schedule the event on the document.
    private void Associate(DomRange? range)
    {
        if (_range is { } old && ReferenceEquals(old.Selection, this))
        {
            old.Selection = null;
        }

        _range = range;
        range?.Selection = this;
        Version++;
        ScheduleSelectionChange();
    }

    /// <summary>A boundary point of the associated range changed.</summary>
    internal void RangeBoundaryChanged() => ScheduleSelectionChange();

    private bool _selectionChangeScheduled;

    // [Selection API] "schedule a selectionchange event" on the document. The flag is the document's "has
    // scheduled selectionchange event"; it stays false when the document has no task queue.
    private void ScheduleSelectionChange()
    {
        if (_selectionChangeScheduled)
        {
            return;
        }

        _selectionChangeScheduled = Document.QueueUserInteractionTask(() =>
        {
            _selectionChangeScheduled = false;
            Document.DispatchEvent(new Event("selectionchange") { IsTrusted = true });
        });
    }

    /// <summary>Selection API "selectstart event": fires the cancelable, bubbling event at
    /// <paramref name="target"/>, the node of the start of the range that a user action is about to associate.
    /// The caller decides whether the action starts a selection. Returns false when a listener cancelled the
    /// event, and the caller must then leave the selection as it is.</summary>
    public bool FireSelectStart(Node target, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(dispatch);
        var selectStart = new Event("selectstart", new EventInit(Bubbles: true, Cancelable: true)) { IsTrusted = true };
        dispatch(target, selectStart);
        return !selectStart.DefaultPrevented;
    }

    /// <summary>Selection API §3 direction: "forward", "backward" or "none".</summary>
    public string Direction => _direction switch
    {
        SelectionDirection.Forwards => "forward",
        SelectionDirection.Backwards => "backward",
        _ => "none",
    };

    public bool IsCollapsed => _range is null || _range.Collapsed;
    public int RangeCount => DocumentRange is null ? 0 : 1;

    // Both boundaries share a root. Script can move the live range out of
    // this document and back without breaking its association (§2).
    private DomRange? DocumentRange => _range is { } range && ReferenceEquals(Root(range.StartContainer), Document)
        ? range
        : null;

    public string Type => DocumentRange switch
    {
        null => "None",
        { Collapsed: true } => "Caret",
        _ => "Range",
    };

    public Node? AnchorNode => _direction == SelectionDirection.Backwards ? DocumentRange?.EndContainer : DocumentRange?.StartContainer;

    public int AnchorOffset => (_direction == SelectionDirection.Backwards ? DocumentRange?.EndOffset : DocumentRange?.StartOffset) ?? 0;

    public Node? FocusNode => _direction == SelectionDirection.Backwards ? DocumentRange?.StartContainer : DocumentRange?.EndContainer;

    public int FocusOffset => (_direction == SelectionDirection.Backwards ? DocumentRange?.StartOffset : DocumentRange?.EndOffset) ?? 0;

    // -----------------------------------------------------------------------
    // Mutation methods

    /// <summary>Selection API §3.2 addRange. Per the modern spec, only the
    /// first range survives — subsequent calls are a no-op.</summary>
    public void AddRange(DomRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        // Spec: if range's root is not the document, abort.
        if (!ReferenceEquals(Root(range.StartContainer), Document))
        {
            return;
        }

        if (RangeCount != 0)
        {
            return;
        }

        Associate(range);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3.2 removeRange. Throws NotFoundError if range
    /// isn't the current range.</summary>
    public void RemoveRange(DomRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (!ReferenceEquals(_range, range))
        {
            throw DomRangeException.Create("NotFoundError", "removeRange: range is not in the selection");
        }

        Associate(null);
        _direction = SelectionDirection.Directionless;
    }

    public void RemoveAllRanges()
    {
        if (_range is null)
        {
            return;
        }

        Associate(null);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3 empty: the legacy name of <see cref="RemoveAllRanges"/>.</summary>
    public void Empty() => RemoveAllRanges();

    /// <summary>Selection API §3.2 getRangeAt. The returned Range is the
    /// SAME live object the selection holds — mutating it mutates the selection.</summary>
    public DomRange GetRangeAt(int index)
    {
        if (index != 0 || DocumentRange is not { } range)
        {
            throw DomRangeException.Create("IndexSizeError", $"getRangeAt: no range at index {index}");
        }

        return range;
    }

    /// <summary>Selection API §3.2 collapse(node, offset). If node is null,
    /// equivalent to removeAllRanges(). Otherwise validates and creates a
    /// new collapsed Range at (node, offset).</summary>
    public void Collapse(Node? node, int offset)
    {
        if (node is null)
        {
            RemoveAllRanges();
            return;
        }
        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "collapse: doctype nodes cannot be boundary points");
        }

        ValidateOffset(node, offset, "collapse");
        if (!ReferenceEquals(Root(node), Document))
        {
            return; // spec: silently abort
        }

        var collapsed = new DomRange(Document);
        collapsed.SetStart(node, offset);
        collapsed.SetEnd(node, offset);
        Associate(collapsed);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3 setPosition: the legacy name of <see cref="Collapse"/>.</summary>
    public void SetPosition(Node? node, int offset) => Collapse(node, offset);

    /// <summary>Selection API §3 modify. An unknown <paramref name="alter"/>,
    /// <paramref name="direction"/> or <paramref name="granularity"/> does nothing.
    /// <c>right</c> means forward where the text direction at the focus is left to right, and <c>left</c>
    /// where it is right to left, which <paramref name="focusIsRightToLeft"/> states.
    /// <paramref name="layout"/> answers line moves; without it a line is the text between
    /// line breaks and blocks.</summary>
    public void Modify(string? alter, string? direction, string? granularity, bool focusIsRightToLeft, Editing.ICaretLayout? layout)
    {
        bool extend;
        if (string.Equals(alter, "extend", StringComparison.OrdinalIgnoreCase))
        {
            extend = true;
        }
        else if (string.Equals(alter, "move", StringComparison.OrdinalIgnoreCase))
        {
            extend = false;
        }
        else
        {
            return;
        }

        Editing.EditDirection? way = direction?.ToLowerInvariant() switch
        {
            "forward" => Editing.EditDirection.Forward,
            "backward" => Editing.EditDirection.Backward,
            "right" => focusIsRightToLeft ? Editing.EditDirection.Backward : Editing.EditDirection.Forward,
            "left" => focusIsRightToLeft ? Editing.EditDirection.Forward : Editing.EditDirection.Backward,
            _ => null,
        };
        Editing.CaretGranularity? unit = granularity?.ToLowerInvariant() switch
        {
            "character" => Editing.CaretGranularity.Character,
            "word" => Editing.CaretGranularity.Word,
            "line" => Editing.CaretGranularity.Line,
            "lineboundary" => Editing.CaretGranularity.LineBoundary,
            "sentence" => Editing.CaretGranularity.Sentence,
            "sentenceboundary" => Editing.CaretGranularity.SentenceBoundary,
            "paragraph" => Editing.CaretGranularity.Paragraph,
            "paragraphboundary" => Editing.CaretGranularity.ParagraphBoundary,
            "documentboundary" => Editing.CaretGranularity.DocumentBoundary,
            _ => null,
        };
        if (way is { } forward && unit is { } step && _range is not null)
        {
            Document.Editor.ModifySelection(extend, forward, step, layout);
        }
    }

    /// <summary>Selection API §3.2 collapseToStart.</summary>
    public void CollapseToStart()
    {
        if (_range is null)
        {
            throw DomRangeException.Create("InvalidStateError", "collapseToStart: no range");
        }

        var n = _range.StartContainer;
        var o = _range.StartOffset;
        var collapsed = new DomRange(Document);
        collapsed.SetStart(n, o);
        collapsed.SetEnd(n, o);
        Associate(collapsed);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3.2 collapseToEnd.</summary>
    public void CollapseToEnd()
    {
        if (_range is null)
        {
            throw DomRangeException.Create("InvalidStateError", "collapseToEnd: no range");
        }

        var n = _range.EndContainer;
        var o = _range.EndOffset;
        var collapsed = new DomRange(Document);
        collapsed.SetStart(n, o);
        collapsed.SetEnd(n, o);
        Associate(collapsed);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3.2 extend(node, offset). Per spec:
    /// 1) If node's root isn't the associated Document, silently abort.
    /// 2) Else if range is null, throw InvalidStateError.
    /// 3) Doctype → InvalidNodeTypeError; offset OOB → IndexSizeError.
    /// 4) If anchor's root differs from node's root, the new range is
    ///    just (node, offset)..(node, offset) and direction follows.
    /// 5) Else the new range is anchor..focus (direction set by the order).</summary>
    public void Extend(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        // Step 1: silent no-op when node isn't in our document.
        if (!ReferenceEquals(Root(node), Document))
        {
            return;
        }
        // Step 2: range required.
        if (_range is null)
        {
            throw DomRangeException.Create("InvalidStateError", "extend: no range");
        }
        // Step 3: validate the new focus.
        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "extend: doctype nodes cannot be boundary points");
        }

        ValidateOffset(node, offset, "extend");

        var newRange = new DomRange(Document);
        if (AnchorNode is not { } anchorNode)
        {
            // Anchor is in a different tree (anchor was detached after selection was set).
            newRange.SetStart(node, offset);
            newRange.SetEnd(node, offset);
            _direction = SelectionDirection.Forwards;
        }
        else
        {
            var anchorOffset = AnchorOffset;
            var cmp = ComparePoints(anchorNode, anchorOffset, node, offset);
            if (cmp <= 0)
            {
                newRange.SetStart(anchorNode, anchorOffset);
                newRange.SetEnd(node, offset);
                _direction = SelectionDirection.Forwards;
            }
            else
            {
                newRange.SetStart(node, offset);
                newRange.SetEnd(anchorNode, anchorOffset);
                _direction = SelectionDirection.Backwards;
            }
        }
        Associate(newRange);
    }

    /// <summary>Selection API §3.2 setBaseAndExtent(anchorNode, anchorOffset,
    /// focusNode, focusOffset).</summary>
    public void SetBaseAndExtent(Node anchorNode, int anchorOffset, Node focusNode, int focusOffset)
    {
        ArgumentNullException.ThrowIfNull(anchorNode);
        ArgumentNullException.ThrowIfNull(focusNode);
        ValidateOffset(anchorNode, anchorOffset, "setBaseAndExtent");
        ValidateOffset(focusNode, focusOffset, "setBaseAndExtent");
        if (!ReferenceEquals(Root(anchorNode), Document) || !ReferenceEquals(Root(focusNode), Document))
        {
            return;
        }

        var newRange = new DomRange(Document);
        var cmp = ComparePoints(anchorNode, anchorOffset, focusNode, focusOffset);
        if (cmp <= 0)
        {
            newRange.SetStart(anchorNode, anchorOffset);
            newRange.SetEnd(focusNode, focusOffset);
            _direction = cmp == 0 ? SelectionDirection.Directionless : SelectionDirection.Forwards;
        }
        else
        {
            newRange.SetStart(focusNode, focusOffset);
            newRange.SetEnd(anchorNode, anchorOffset);
            _direction = SelectionDirection.Backwards;
        }
        Associate(newRange);
    }

    /// <summary>Selection API §3.2 selectAllChildren. Replaces selection with
    /// a range covering all children of node.</summary>
    public void SelectAllChildren(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node is DocumentType)
        {
            throw DomRangeException.Create("InvalidNodeTypeError", "selectAllChildren: doctype nodes cannot be boundary points");
        }

        if (!ReferenceEquals(Root(node), Document))
        {
            return;
        }

        var newRange = new DomRange(Document);
        newRange.SetStart(node, 0);
        newRange.SetEnd(node, node.ChildNodeList.Length);
        Associate(newRange);
        _direction = SelectionDirection.Forwards;
    }

    /// <summary>Selection API §3.2 containsNode. Returns true if the selection
    /// contains node (fully, or partially if allowPartialContainment).</summary>
    public bool ContainsNode(Node node, bool allowPartialContainment)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_range is null)
        {
            return false;
        }

        if (!ReferenceEquals(Root(node), Document))
        {
            return false;
        }

        var len = DomRange.NodeLength(node);
        var parent = node.ParentNode;
        if (parent is null)
        {
            // Not in any tree — only contained if root is the selection's root and range covers everything.
            return false;
        }
        var idx = DomRange.IndexOf(node);

        if (allowPartialContainment)
        {
            // Spec: node is partially contained if either endpoint is inside it OR
            // it's strictly between the endpoints.
            // Equivalent: range_start < (node, len) AND range_end > (node, 0).
            // i.e. start comes before node-end AND end comes after node-start.
            var startBeforeNodeEnd = ComparePoints(_range.StartContainer, _range.StartOffset, parent, idx + 1) < 0;
            var endAfterNodeStart = ComparePoints(_range.EndContainer, _range.EndOffset, parent, idx) > 0;
            return startBeforeNodeEnd && endAfterNodeStart;
        }
        else
        {
            // Fully contained: range_start <= (parent, idx) AND range_end >= (parent, idx+1).
            var startBeforeNodeStart = ComparePoints(_range.StartContainer, _range.StartOffset, parent, idx) <= 0;
            var endAfterNodeEnd = ComparePoints(_range.EndContainer, _range.EndOffset, parent, idx + 1) >= 0;
            return startBeforeNodeStart && endAfterNodeEnd;
        }
    }

    /// <summary>Selection API §3.2 deleteFromDocument. Equivalent to calling
    /// deleteContents() on the selection's range.</summary>
    public void DeleteFromDocument()
    {
        _range?.DeleteContents();
    }

    /// <summary>Selection API §3.2 stringify: returns the text of the
    /// selection's range, or empty string when no range.</summary>
    public string Stringify() => _range?.Stringify() ?? string.Empty;

    // -----------------------------------------------------------------------
    // Helpers (duplicated from DomRange — they're private there).

    private static Node Root(Node n)
    {
        var cur = n;
        while (cur.ParentNode is not null)
        {
            cur = cur.ParentNode;
        }

        return cur;
    }

    private static void ValidateOffset(Node node, int offset, string op)
    {
        var len = DomRange.NodeLength(node);
        if (offset < 0 || offset > len)
        {
            throw DomRangeException.Create("IndexSizeError",
                $"{op}: offset {offset} is out of range [0, {len}]");
        }
    }

    private static int ComparePoints(Node nodeA, int offsetA, Node nodeB, int offsetB)
    {
        if (ReferenceEquals(nodeA, nodeB))
        {
            return offsetA.CompareTo(offsetB);
        }

        var ancestorsA = AncestorsFromRoot(nodeA);
        var ancestorsB = AncestorsFromRoot(nodeB);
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
            if (ancestorsA.Count < ancestorsB.Count)
            {
                var childInA = ancestorsB[i];
                var childIndex = DomRange.IndexOf(childInA);
                return offsetA <= childIndex ? -1 : 1;
            }
            else
            {
                var childInB = ancestorsA[i];
                var childIndex = DomRange.IndexOf(childInB);
                return childIndex < offsetB ? -1 : 1;
            }
        }

        var siblingA = ancestorsA[i];
        var siblingB = ancestorsB[i];
        for (var s = siblingA.NextSibling; s is not null; s = s.NextSibling)
        {
            if (ReferenceEquals(s, siblingB))
            {
                return -1;
            }
        }

        return 1;
    }

    private static List<Node> AncestorsFromRoot(Node node)
    {
        var chain = new List<Node>();
        for (var n = node; n is not null; n = n.ParentNode)
        {
            chain.Add(n);
        }

        chain.Reverse();
        return chain;
    }
}

internal enum SelectionDirection
{
    Directionless,
    Forwards,
    Backwards,
}
