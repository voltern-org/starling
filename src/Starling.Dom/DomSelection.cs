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
public sealed partial class DomSelection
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
    public DomRange? Range => _otherTree ?? _range;

    // [Selection API] "selectionchange event": dissociating the range, associating a new one and a change to a
    // boundary point of the associated range each schedule the event on the document.
    private void Associate(DomRange? range, bool notify = true)
    {
        if (_range is { } old && ReferenceEquals(old.Selection, this))
        {
            old.Selection = null;
        }

        if (_otherTree is { } other)
        {
            other.Selection = null;
            _otherTree = null;
        }

        _insideControl = false;
        _range = range;
        range?.Selection = this;
        Version++;
        if (notify)
        {
            ScheduleSelectionChange();
        }
    }

    /// <summary>A boundary point of the associated range changed.</summary>
    internal void RangeBoundaryChanged()
    {
        _insideControl = false;
        ScheduleSelectionChange();
    }

    private bool _selectionChangeScheduled;

    // [Selection API] "schedule a selectionchange event" on the document. The flag is the document's "has
    // scheduled selectionchange event"; it stays false when the document has no task queue.
    internal void ScheduleSelectionChange()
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
    public string Direction => SelectedControl?.SelectionDirection ?? _direction switch
    {
        SelectionDirection.Forwards => "forward",
        SelectionDirection.Backwards => "backward",
        _ => "none",
    };

    public bool IsCollapsed => Range is null || Range.Collapsed;
    public int RangeCount => DocumentRange is null ? 0 : 1;

    // The legacy live range stays within one tree. A selection across
    // roots exposes a caret at its end. Never expose a closed tree.
    private DomRange? DocumentRange
    {
        get
        {
            if (Range is not { } range || !IsInDocument(range.StartContainer))
            {
                return null;
            }
            var node = range.StartContainer;
            while (node.IsInShadowTree && Root(node) is ShadowRoot shadow)
            {
                if (shadow.Mode == ShadowRootMode.Closed)
                {
                    return null;
                }
                node = shadow.Host;
            }
            return range;
        }
    }

    public string Type => DocumentRange switch
    {
        null => "None",
        _ when SelectedControl is { } control => control.SelectionStart == control.SelectionEnd ? "Caret" : "Range",
        { Collapsed: true } => "Caret",
        _ => "Range",
    };

    public Node? AnchorNode => ExposedPoint(end: _direction == SelectionDirection.Backwards).Node;

    public int AnchorOffset => ExposedPoint(end: _direction == SelectionDirection.Backwards).Offset;

    public Node? FocusNode => ExposedPoint(end: _direction != SelectionDirection.Backwards).Node;

    public int FocusOffset => ExposedPoint(end: _direction != SelectionDirection.Backwards).Offset;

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
        if (!ReferenceEquals(Range, range))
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
        if (!IsInDocument(node))
        {
            return;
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

        var n = (_otherTree ?? _range).EndContainer;
        var o = (_otherTree ?? _range).EndOffset;
        var collapsed = new DomRange(Document);
        collapsed.SetStart(n, o);
        collapsed.SetEnd(n, o);
        Associate(collapsed);
        _direction = SelectionDirection.Directionless;
    }

    /// <summary>Selection API §3.2 extend(node, offset). Per spec:
    /// 1) If node is not in the shadow-including document, silently abort.
    /// 2) Else if range is null, throw InvalidStateError.
    /// 3) Doctype → InvalidNodeTypeError; offset OOB → IndexSizeError.
    /// 4) If anchor's root differs from node's root, the new range is
    ///    just (node, offset)..(node, offset) and direction follows.
    /// 5) Else the new range is anchor..focus (direction set by the order).</summary>
    public void Extend(Node node, int offset)
    {
        ArgumentNullException.ThrowIfNull(node);
        // Step 1: silent no-op when node isn't in our document.
        if (!IsInDocument(node))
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
        var backwards = _direction == SelectionDirection.Backwards;
        var anchorNode = backwards ? (_otherTree ?? _range).EndContainer : _range.StartContainer;
        if (!ReferenceEquals(Root(node), Root(anchorNode)))
        {
            newRange.SetStart(node, offset);
            newRange.SetEnd(node, offset);
            _direction = SelectionDirection.Forwards;
        }
        else
        {
            var anchorOffset = backwards ? (_otherTree ?? _range).EndOffset : _range.StartOffset;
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
        if (!IsInDocument(anchorNode) || !IsInDocument(focusNode))
        {
            return;
        }

        if (!ReferenceEquals(Root(anchorNode), Root(focusNode)))
        {
            SetAcrossTrees(anchorNode, anchorOffset, focusNode, focusOffset);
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

        if (!IsInDocument(node))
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

        if (_otherTree is not null || !ReferenceEquals(Root(node), Root(_range.StartContainer))
            || !IsInDocument(node) || !FlatTree.ContainsNode(node))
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
        if (_otherTree is null && _range is { } range && ReferenceEquals(Root(range.StartContainer), Document))
        {
            range.DeleteContents();
        }
    }

    /// <summary>Selection API §3.2 stringify: returns the text of the
    /// selection's range, or empty string when no range.</summary>
    public string Stringify() => SelectedControl is { } control
        ? HtmlFormControls.SelectedText(control) : _range?.Stringify() ?? string.Empty;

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
        => DomRange.ComparePoints(nodeA, offsetA, nodeB, offsetB);
}

internal enum SelectionDirection
{
    Directionless,
    Forwards,
    Backwards,
}
