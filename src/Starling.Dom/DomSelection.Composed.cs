// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public sealed partial class DomSelection
{
    // The control keeps the editing offsets. A script-visible live range
    // collapses just before its host, outside any private editor tree.
    private bool _insideControl;

    internal Element? SelectedControl => _insideControl && Document.FocusedElement is { } control
        && control.IsConnected && HtmlFormControls.IsTextControl(control) ? control : null;

    internal void ControlLostFocus() => _insideControl = false;

    internal void SelectControl(Element control)
    {
        if (SelectedControl is not null
            || ShadowIncluding.Retarget(control, Document) is not Element { ParentNode: not null } host)
        {
            return;
        }

        var range = new DomRange(Document);
        range.SetStartBefore(host);
        range.Collapse(true);
        Associate(range, notify: false);
        _insideControl = true;
        _direction = SelectionDirection.Directionless;
    }

    // A live DOM Range cannot span roots. Keep a collapsed range for
    // each boundary so DOM insertions and character edits update both.
    private DomRange? _otherTree;

    private bool IsInDocument(Node node) =>
        node.IsConnectedToDocument && ReferenceEquals(node.OwnerDocument, Document);

    private void SetAcrossTrees(Node anchor, int anchorOffset, Node focus, int focusOffset)
    {
        var a = new DomRange(Document);
        var b = new DomRange(Document);
        a.SetStart(anchor, anchorOffset);
        b.SetStart(focus, focusOffset);
        var order = BoundaryOrder(Path(anchor, anchorOffset), Path(focus, focusOffset));
        Associate(order < 0 ? a : b);
        _otherTree = order < 0 ? b : a;
        _otherTree.Selection = this;
        _direction = order < 0 ? SelectionDirection.Forwards : SelectionDirection.Backwards;
    }

    internal void BeforeRangeEdit(DomRange range)
    {
        if (_otherTree is not null)
        {
            Associate(range);
            _direction = SelectionDirection.Directionless;
        }
    }

    private static int[] Path(Node node, int offset)
    {
        int length = 1;
        for (var p = ShadowIncluding.Parent(node); p is not null; p = ShadowIncluding.Parent(p))
        {
            length++;
        }

        var path = new int[length];
        path[0] = offset;
        for (int i = 1; i < path.Length; i++)
        {
            path[i] = node is ShadowRoot ? -1 : DomRange.IndexOf(node);
            node = ShadowIncluding.Parent(node)!;
        }
        return path;
    }

    private static int BoundaryOrder(ReadOnlySpan<int> left, ReadOnlySpan<int> right)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.SelectionOrder(left, right) is { } order)
        {
            return order;
        }
#endif
        int a = left.Length - 1;
        int b = right.Length - 1;
        while (a > 0 && b > 0 && left[a] == right[b])
        {
            a--;
            b--;
        }
        int difference = left[a].CompareTo(right[b]);
        return difference != 0 ? difference : a.CompareTo(b);
    }

    // A host removal does not move ordinary live ranges in its shadow
    // tree. The document selection moves to the former host position.
    internal void RemovingShadowAncestor(Node removed, Node parent, int index)
    {
        if (_range is null)
        {
            return;
        }

        var start = _range.StartContainer;
        var end = (_otherTree ?? _range).EndContainer;
        var moveStart = start.IsInShadowTree && ShadowIncluding.IsInclusiveAncestor(removed, start);
        var moveEnd = end.IsInShadowTree && ShadowIncluding.IsInclusiveAncestor(removed, end);
        if (moveStart || moveEnd)
        {
            var direction = _direction;
            SetBaseAndExtent(moveStart ? parent : start, moveStart ? index : _range.StartOffset,
                moveEnd ? parent : end, moveEnd ? index : (_otherTree ?? _range).EndOffset);
            if (_otherTree is not null || !IsCollapsed)
            {
                _direction = direction;
            }
        }
    }

    // Rescope before exposing anchor and focus. A slotted light DOM
    // child keeps its own boundary irrespective of its rendered position.
    private (Node? Node, int Offset) ExposedPoint(bool end)
    {
        if (_range is null)
        {
            return default;
        }
        var boundary = end ? _otherTree ?? _range : _range;
        var node = end ? boundary.EndContainer : boundary.StartContainer;
        var offset = end ? boundary.EndOffset : boundary.StartOffset;
        if (!IsInDocument(node))
        {
            return default;
        }
        Rescope(ref node, ref offset, null, after: end);
        return (node, offset);
    }

    // Selection API §3. Each call returns a snapshot. A caller may expose
    // a shadow tree by supplying its root or the root of a nested shadow.
    internal StaticRange? GetComposedRange(IReadOnlyList<ShadowRoot>? roots)
    {
        if (_range is null)
        {
            return null;
        }

        Node start = _range.StartContainer;
        int first = _range.StartOffset;
        Node end = (_otherTree ?? _range).EndContainer;
        int last = (_otherTree ?? _range).EndOffset;
        if (!IsInDocument(start) || !IsInDocument(end))
        {
            return null;
        }
        if (SelectedControl is { ParentNode: { } parent } control)
        {
            start = end = parent;
            first = DomRange.IndexOf(control);
            last = first + 1;
        }

        Rescope(ref start, ref first, roots, after: false);
        Rescope(ref end, ref last, roots, after: true);
        return new StaticRange(new StaticRangeInit(start, first, end, last));
    }

    private static void Rescope(ref Node node, ref int offset, IReadOnlyList<ShadowRoot>? roots, bool after)
    {
        while (node.IsInShadowTree && Root(node) is ShadowRoot root && root.Host.ParentNode is { } parent)
        {
            if (roots is not null)
            {
                for (var index = 0; index < roots.Count; index++)
                {
                    if (ShadowIncluding.IsInclusiveAncestor(root, roots[index]))
                    {
                        return;
                    }
                }
            }

            node = parent;
            offset = DomRange.IndexOf(root.Host) + (after ? 1 : 0);
        }
    }
}
