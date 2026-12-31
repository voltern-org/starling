// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Dom.Events;

namespace Starling.Dom.Editing;

/// <summary>The editing state of one document and the single implementation of its editing
/// operations. Host input and <c>execCommand</c> both run here. Every DOM change uses ordinary
/// DOM methods, so mutation observers and live ranges see it.</summary>
public sealed class Editor
{
    private const int HistoryLimit = 100;

    private static readonly FrozenDictionary<string, string> Commands = new[]
    {
        "bold", "delete", "forwardDelete", "insertHTML", "insertLineBreak", "insertParagraph", "insertText",
        "italic", "redo", "selectAll", "underline", "undo",
    }.ToFrozenDictionary(name => name, StringComparer.OrdinalIgnoreCase);

    private readonly Document _document;
    private readonly List<UndoStep> _undo = [];
    private readonly List<UndoStep> _redo = [];
    private TypingStyle? _typingStyle;
    private Composition? _composition;
    private (DomPoint Point, double X)? _goal;
    private (int SelectionVersion, DomPoint Point)? _upstream;

    internal Editor(Document document) => _document = document;

    /// <summary>True when the undo history holds an operation.</summary>
    public bool CanUndo => _undo.Count > 0;

    /// <summary>True when an undone operation can be applied again.</summary>
    public bool CanRedo => _redo.Count > 0;

    /// <summary>True while an input-method composition is active in an editing host.</summary>
    public bool IsComposing => _composition is not null;

    /// <summary>The affinity of the selection's focus. A caret move that ends a line at a soft
    /// wrap sets <see cref="CaretAffinity.Upstream"/>; any later selection change resets it.</summary>
    public CaretAffinity FocusAffinity
    {
        get
        {
            var selection = _document.Selection;
            return _upstream is { } upstream && upstream.SelectionVersion == selection.Version
                && selection.FocusNode is { } node && upstream.Point == new DomPoint(node, selection.FocusOffset)
                ? CaretAffinity.Upstream
                : CaretAffinity.Downstream;
        }
    }

    /// <summary>The range of the active composition in an editing host, or null.</summary>
    public StaticRange? CompositionRange => _composition is { } composition
        ? Static(new DomPoint(composition.Range.StartContainer, composition.Range.StartOffset),
            new DomPoint(composition.Range.EndContainer, composition.Range.EndOffset))
        : null;

    // ---- Operations -------------------------------------------------------------

    /// <summary>Runs <paramref name="action"/> on the selection inside <paramref name="host"/>.
    /// Input from the user first fires a cancelable <c>beforeinput</c> at the host with the
    /// target ranges. When the operation changes the DOM, <c>input</c> follows. Returns false
    /// when the selection is outside the host, the history is empty, or <c>beforeinput</c>
    /// was cancelled.</summary>
    public bool Perform(Element host, EditAction action, EditOrigin origin, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!IsUsable(host, action))
        {
            return false;
        }

        if (origin == EditOrigin.User)
        {
            var before = Fire(dispatch, host, "beforeinput", action.InputType, action.Data, isComposing: false,
                cancelable: true, TargetRanges(host, action), action.Transfer);
            if (before.DefaultPrevented || !IsUsable(host, action))
            {
                return false;
            }
        }

        if (action is EditAction.Undo or EditAction.Redo)
        {
            if (StepHistory(undo: action is EditAction.Undo) is { } changed)
            {
                Fire(dispatch, changed, "input", action.InputType, null, isComposing: false, cancelable: false, [], null);
            }

            return true;
        }

        if (Apply(host, action))
        {
            Fire(dispatch, host, "input", action.InputType, action.Data, isComposing: false, cancelable: false, [], action.Transfer);
        }

        return true;
    }

    private bool IsUsable(Element host, EditAction action) => action switch
    {
        EditAction.Undo => CanUndo,
        EditAction.Redo => CanRedo,
        _ => host.IsConnectedToDocument && ReferenceEquals(EditingHost.Of(host), host) && SelectionIn(host),
    };

    private bool SelectionIn(Element host)
    {
        var selection = _document.Selection;
        return selection.AnchorNode is { } anchor && selection.FocusNode is { } focus
            && host.Contains(anchor) && host.Contains(focus);
    }

    private bool Apply(Element host, EditAction action)
    {
        var selection = _document.Selection;
        var map = CaretMap.For(host);
        var (start, end) = SelectedRange(map);
        var transaction = new EditTransaction(action.InputType, SelectionSnapshot.Of(selection) ?? SelectionSnapshot.Collapsed(start));
        var operations = new EditOperations(host, transaction);
        var collapsed = start == end;
        DomPoint caret;
        switch (action)
        {
            case EditAction.InsertText insert:
                caret = operations.InsertText(operations.DeleteRange(start, end), insert.Text, TakeTypingStyle(start, collapsed));
                break;
            case EditAction.InsertParagraph:
                caret = operations.InsertParagraph(operations.DeleteRange(start, end));
                break;
            case EditAction.InsertLineBreak:
                caret = operations.InsertLineBreak(operations.DeleteRange(start, end));
                break;
            case EditAction.InsertFragment fragment:
                caret = operations.InsertFragment(operations.DeleteRange(start, end), fragment.Fragment);
                break;
            case EditAction.PasteText paste:
                caret = operations.InsertText(operations.DeleteRange(start, end), paste.Text, TakeTypingStyle(start, collapsed));
                break;
            case EditAction.PasteFragment paste:
                caret = operations.InsertFragment(operations.DeleteRange(start, end), paste.Fragment);
                break;
            case EditAction.Cut when !collapsed:
                caret = operations.DeleteRange(start, end);
                break;
            case EditAction.Delete when !collapsed:
                caret = operations.DeleteRange(start, end);
                break;
            case EditAction.Delete { Unit: DeletionUnit.Word } delete:
                caret = EditOperations.DeletionRange(map, map.Locate(start), delete.Direction, DeletionUnit.Word) is { } word
                    ? operations.DeleteRange(word.Start, word.End)
                    : start;
                break;
            case EditAction.Delete delete:
                caret = operations.DeleteUnit(map, map.Locate(start), delete.Direction, out _);
                break;
            case EditAction.ToggleFormat format when collapsed:
                ToggleTypingStyle(host, start, format.Format);
                return false;
            case EditAction.ToggleFormat format:
                {
                    var backward = selection.Direction == "backward";
                    var (formattedStart, formattedEnd) = operations.ToggleFormat(start, end, format.Format);
                    if (backward)
                    {
                        selection.SetBaseAndExtent(formattedEnd.Node, formattedEnd.Offset, formattedStart.Node, formattedStart.Offset);
                    }
                    else
                    {
                        selection.SetBaseAndExtent(formattedStart.Node, formattedStart.Offset, formattedEnd.Node, formattedEnd.Offset);
                    }

                    return Record(transaction, SelectionSnapshot.Of(selection)!.Value, coalesce: false);
                }
            default:
                return false;
        }

        selection.Collapse(caret.Node, Math.Min(caret.Offset, DomRange.NodeLength(caret.Node)));
        var coalesce = action is EditAction.InsertText && _undo.Count > 0
            && _undo[^1] is UndoStep.Host { Transaction: { InputType: "insertText" } last } && last.After == transaction.Before;
        return Record(transaction, SelectionSnapshot.Of(selection)!.Value, coalesce);
    }

    // The selection's range, snapped onto caret stops and kept inside the host.
    private (DomPoint Start, DomPoint End) SelectedRange(CaretMap map)
    {
        var range = _document.Selection.Range!;
        var start = new DomPoint(range.StartContainer, range.StartOffset);
        var end = new DomPoint(range.EndContainer, range.EndOffset);
        if (range.Collapsed)
        {
            var caret = map.Snap(start);
            return (caret, caret);
        }

        return (map.Snap(start), map.Snap(end));
    }

    private bool Record(EditTransaction transaction, SelectionSnapshot after, bool coalesce)
    {
        transaction.After = after;
        if (transaction.IsEmpty)
        {
            return false;
        }

        if (coalesce)
        {
            ((UndoStep.Host)_undo[^1]).Transaction.Append(transaction);
        }
        else
        {
            Push(new UndoStep.Host(transaction));
        }

        return true;
    }

    private void Push(UndoStep step)
    {
        _undo.Add(step);
        if (_undo.Count > HistoryLimit)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
    }

    /// <summary>Undo or redo from a key in a focused text control. With history to step, fires a
    /// cancelable <c>beforeinput</c> at <paramref name="control"/>, then steps the shared history and
    /// fires <c>input</c> at the element that changed.</summary>
    internal void StepHistoryFromUser(Element control, bool undo, Action<EventTarget, Event> dispatch)
    {
        if (!(undo ? CanUndo : CanRedo))
        {
            return;
        }

        var inputType = undo ? "historyUndo" : "historyRedo";
        var before = Fire(dispatch, control, "beforeinput", inputType, null, isComposing: false, cancelable: true, [], null);
        if (!before.DefaultPrevented && StepHistory(undo) is { } changed)
        {
            Fire(dispatch, changed, "input", inputType, null, isComposing: false, cancelable: false, [], null);
        }
    }

    /// <summary>Records a user or script edit of a text control's value in the document's undo
    /// history, merging consecutive typing in one control into one step.</summary>
    internal void RecordControlEdit(Element control, ControlState before, ControlState after, string inputType)
    {
        if (inputType == "insertText" && _undo.Count > 0
            && _undo[^1] is UndoStep.Control { InputType: "insertText" } last
            && ReferenceEquals(last.Element, control) && last.After == before)
        {
            _undo[^1] = last with { After = after };
            _redo.Clear();
            return;
        }

        Push(new UndoStep.Control(control, before, after, inputType));
    }

    // Undoes or redoes one step. Returns the editing host or text control it changed, or null when
    // the history was empty or the step no longer applies, which clears the history.
    private Element? StepHistory(bool undo)
    {
        var from = undo ? _undo : _redo;
        if (from.Count == 0)
        {
            return null;
        }

        var step = from[^1];
        from.RemoveAt(from.Count - 1);
        Element? changed;
        switch (step)
        {
            case UndoStep.Host { Transaction: var transaction }:
                if (!(undo ? transaction.Revert() : transaction.Reapply()))
                {
                    ClearHistory();
                    return null;
                }

                var restored = undo ? transaction.Before : transaction.After;
                restored.Restore(_document.Selection);
                changed = restored.Focus.Node.IsConnectedToDocument ? EditingHost.Of(restored.Focus.Node) : null;
                break;
            case UndoStep.Control control:
                if (!control.Element.IsConnectedToDocument)
                {
                    ClearHistory();
                    return null;
                }

                (undo ? control.Before : control.After).Restore(control.Element);
                changed = control.Element;
                break;
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        (undo ? _redo : _undo).Add(step);
        return changed;
    }

    private void ClearHistory()
    {
        _undo.Clear();
        _redo.Clear();
    }

    private IReadOnlyList<StaticRange> TargetRanges(Element host, EditAction action)
    {
        if (action is EditAction.Undo or EditAction.Redo)
        {
            return [];
        }

        var map = CaretMap.For(host);
        var (start, end) = SelectedRange(map);
        if (action is EditAction.Delete delete && start == end)
        {
            return EditOperations.DeletionRange(map, map.Locate(start), delete.Direction, delete.Unit) is { } range
                ? [Static(range.Start, range.End)]
                : [];
        }

        return [Static(start, end)];
    }

    private static StaticRange Static(DomPoint start, DomPoint end) =>
        new(new StaticRangeInit(start.Node, start.Offset, end.Node, end.Offset));

    private InputEvent Fire(Action<EventTarget, Event> dispatch, Element host, string type, string inputType, string? data,
        bool isComposing, bool cancelable, IReadOnlyList<StaticRange> targetRanges, DataTransferStore? dataTransfer)
    {
        var @event = new InputEvent(type, new EventInit(Bubbles: true, Cancelable: cancelable, Composed: true))
        {
            Data = data,
            InputType = inputType,
            IsComposing = isComposing,
            TargetRanges = targetRanges,
            DataTransfer = dataTransfer,
            View = _document.WindowTarget,
            IsTrusted = true,
        };
        dispatch(host, @event);
        return @event;
    }

    // ---- Typing style -----------------------------------------------------------

    private void ToggleTypingStyle(Element host, DomPoint caret, InlineFormat format)
    {
        var styles = _typingStyle is { } current && current.Caret == caret ? [.. current.Formats] : new List<(InlineFormat Format, bool On)>();
        var index = styles.FindIndex(entry => entry.Format == format);
        if (index >= 0)
        {
            styles.RemoveAt(index);
        }
        else
        {
            styles.Add((format, EditOperations.FormatState(host, caret, caret, format) != true));
        }

        _typingStyle = styles.Count == 0 ? null : new TypingStyle(caret, styles);
    }

    // A pending format applies to text typed at the caret where it was set. Moving the caret
    // drops it.
    private List<(InlineFormat Format, bool On)> TakeTypingStyle(DomPoint caret, bool collapsed)
    {
        var style = _typingStyle;
        _typingStyle = null;
        return collapsed && style is { } current && current.Caret == caret ? current.Formats : [];
    }

    private sealed record TypingStyle(DomPoint Caret, List<(InlineFormat Format, bool On)> Formats);

    // ---- Composition ------------------------------------------------------------

    /// <summary>Replaces the active composition's text in <paramref name="host"/>, or the
    /// selection when no composition is active, with <paramref name="text"/>. Fires
    /// <c>beforeinput</c>, which cannot be cancelled, and <c>input</c>, both with
    /// <c>insertCompositionText</c> and <c>isComposing</c> set. Returns false when the selection
    /// is outside the host.</summary>
    public bool Compose(Element host, string text, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (_composition is { } active && !ReferenceEquals(active.Host, host))
        {
            EndComposition();
        }

        if (_composition is null)
        {
            if (!IsUsable(host, new EditAction.InsertText(text)))
            {
                return false;
            }

            var map = CaretMap.For(host);
            var (selectedStart, selectedEnd) = SelectedRange(map);
            var range = _document.CreateRange();
            range.SetStart(selectedStart.Node, selectedStart.Offset);
            range.SetEnd(selectedEnd.Node, selectedEnd.Offset);
            _composition = new Composition(host, range, null);
        }

        var composition = _composition;
        var target = Static(new DomPoint(composition.Range.StartContainer, composition.Range.StartOffset),
            new DomPoint(composition.Range.EndContainer, composition.Range.EndOffset));
        Fire(dispatch, host, "beforeinput", "insertCompositionText", text, isComposing: true, cancelable: false, [target], null);
        if (!host.IsConnectedToDocument)
        {
            return false;
        }

        var selection = _document.Selection;
        var transaction = new EditTransaction("insertCompositionText", SelectionSnapshot.Of(selection)
            ?? SelectionSnapshot.Collapsed(new DomPoint(composition.Range.StartContainer, composition.Range.StartOffset)));
        var operations = new EditOperations(host, transaction);
        var start = operations.DeleteRange(new DomPoint(composition.Range.StartContainer, composition.Range.StartOffset),
            new DomPoint(composition.Range.EndContainer, composition.Range.EndOffset));
        var caret = operations.InsertText(start, text, []);
        var composedStart = caret.Node is Text && caret.Offset >= text.Length ? new DomPoint(caret.Node, caret.Offset - text.Length) : caret;
        composition.Range.SetStart(composedStart.Node, composedStart.Offset);
        composition.Range.SetEnd(caret.Node, caret.Offset);
        selection.Collapse(caret.Node, caret.Offset);
        transaction.After = SelectionSnapshot.Of(selection)!.Value;
        if (composition.Transaction is { } open)
        {
            open.Append(transaction);
        }
        else
        {
            _composition = composition with { Transaction = transaction };
        }

        Fire(dispatch, host, "input", "insertCompositionText", text, isComposing: true, cancelable: false, [], null);
        return true;
    }

    /// <summary>Ends the active composition, keeping its text, and records it as one operation in
    /// the undo history.</summary>
    public void EndComposition()
    {
        if (_composition is { Transaction: { IsEmpty: false } transaction })
        {
            Push(new UndoStep.Host(transaction));
        }

        _composition = null;
    }

    private sealed record Composition(Element Host, DomRange Range, EditTransaction? Transaction);

    // ---- Selection movement -------------------------------------------------------

    /// <summary>Runs the default action of a key pressed in <paramref name="host"/>: an edit
    /// from the user, a caret move or select-all.</summary>
    public void HandleKey(Element host, EditingKey key, ICaretLayout? layout, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(key);
        switch (key)
        {
            case EditingKey.Edit edit:
                Perform(host, edit.Action, EditOrigin.User, dispatch);
                break;
            case EditingKey.Move move:
                MoveFromUser(move, layout, dispatch);
                break;
            case EditingKey.SelectAll:
                SelectAll(dispatch);
                break;
        }
    }

    // [Selection API] "selectstart event": a user move that extends a collapsed selection is about to
    // associate a range that is not collapsed, so selectstart fires first at the node of that range's start.
    // A cancelled event leaves the selection as it is.
    private void MoveFromUser(EditingKey.Move move, ICaretLayout? layout, Action<EventTarget, Event> dispatch)
    {
        var selection = _document.Selection;
        if (Destination(move.Extend, move.Direction, move.Granularity, layout) is not { } destination)
        {
            return;
        }

        if (move.Extend && selection.IsCollapsed && selection.FocusNode is { } focusNode)
        {
            var focus = new DomPoint(focusNode, selection.FocusOffset);
            if (destination.Target != focus)
            {
                var start = DomPoint.Compare(destination.Target, focus) < 0 ? destination.Target : focus;
                if (!selection.FireSelectStart(start.Node, dispatch))
                {
                    return;
                }

                // Listeners may have changed the document or the selection, so the move is worked out again.
                if (Destination(move.Extend, move.Direction, move.Granularity, layout) is not { } after)
                {
                    return;
                }

                destination = after;
            }
        }

        Apply(move.Extend, destination);
    }

    /// <summary>Selection API §3 <c>modify()</c>: moves the focus by <paramref name="granularity"/>
    /// inside the focus's editing host, or the body when it is not editable, then collapses the
    /// selection there or extends it. Line moves need <paramref name="layout"/>; without it a
    /// line is the text between line breaks and blocks.</summary>
    public void ModifySelection(bool extend, EditDirection direction, CaretGranularity granularity, ICaretLayout? layout)
    {
        if (Destination(extend, direction, granularity, layout) is { } destination)
        {
            Apply(extend, destination);
        }
    }

    // Where a move puts the focus. A character move that collapses a selection drops the goal column and the
    // affinity that the other moves set.
    private readonly record struct MoveDestination(DomPoint Target, CaretAffinity Affinity, double? GoalX, bool CollapsesToEdge);

    private void Apply(bool extend, MoveDestination destination)
    {
        var selection = _document.Selection;
        var target = destination.Target;
        if (extend)
        {
            selection.Extend(target.Node, target.Offset);
        }
        else
        {
            selection.Collapse(target.Node, target.Offset);
        }

        if (destination.CollapsesToEdge)
        {
            return;
        }

        _goal = destination.GoalX is { } x ? (target, x) : null;
        SetFocusAffinity(destination.Affinity);
    }

    private MoveDestination? Destination(bool extend, EditDirection direction, CaretGranularity granularity, ICaretLayout? layout)
    {
        var selection = _document.Selection;
        if (selection.FocusNode is not { } focusNode)
        {
            return null;
        }

        var root = EditingHost.Of(focusNode) ?? _document.Body ?? _document.DocumentElement;
        if (root is null || !root.Contains(focusNode))
        {
            return null;
        }

        var forward = direction == EditDirection.Forward;
        if (!extend && !selection.IsCollapsed && granularity == CaretGranularity.Character)
        {
            var range = selection.Range!;
            var edge = forward ? new DomPoint(range.EndContainer, range.EndOffset) : new DomPoint(range.StartContainer, range.StartOffset);
            return new MoveDestination(edge, CaretAffinity.Downstream, null, CollapsesToEdge: true);
        }

        var map = CaretMap.For(root);
        var focus = new DomPoint(focusNode, selection.FocusOffset);
        var affinity = FocusAffinity;
        var stop = map.Locate(focus);
        DomPoint target;
        var targetAffinity = CaretAffinity.Downstream;
        double? goalX = null;
        switch (granularity)
        {
            case CaretGranularity.Character:
                target = map.Point((forward ? map.Next(stop, out _) : map.Previous(stop, out _)) ?? stop);
                break;
            case CaretGranularity.Word:
                // A backward move ends at the start of a word, which is in the node that holds the word.
                target = forward ? map.Point(map.WordBoundary(stop, forward)) : map.PointBeforeContent(map.WordBoundary(stop, forward));
                break;
            case CaretGranularity.Sentence or CaretGranularity.SentenceBoundary:
                target = map.Point(map.SentenceBoundary(stop, forward, toBoundary: granularity == CaretGranularity.SentenceBoundary));
                break;
            case CaretGranularity.Line when layout is not null && layout.GetCaretRect(map.Point(stop), affinity) is { } rect:
                (target, targetAffinity, goalX) = MoveLine(map, root, focus, rect, forward, layout);
                break;
            case CaretGranularity.Line or CaretGranularity.Paragraph:
                {
                    var edge = map.ParagraphBoundary(stop, forward);
                    var beyond = forward ? map.Next(edge, out _) : map.Previous(edge, out _);
                    target = map.Point(beyond is { } next ? (forward ? next : map.ParagraphBoundary(next, forward: false)) : edge);
                    break;
                }
            case CaretGranularity.LineBoundary when layout is not null && layout.GetCaretRect(map.Point(stop), affinity) is { } rect:
                (target, targetAffinity) = LineEdge(map, stop, affinity, rect, forward, layout);
                break;
            case CaretGranularity.LineBoundary or CaretGranularity.ParagraphBoundary:
                target = map.Point(map.ParagraphBoundary(stop, forward));
                break;
            default:
                target = map.Point(forward ? map.Last : map.First);
                break;
        }

        return new MoveDestination(target, targetAffinity, goalX, CollapsesToEdge: false);
    }

    // The last caret stop, in DOM order along the move, that layout draws on the line of the caret. The edge
    // is a DOM position and not a side of the line box: right-to-left text ends at the left of its line. A stop
    // without a caret rectangle, such as one beside an atomic inline, counts as on the line.
    private static (DomPoint Target, CaretAffinity Affinity) LineEdge(CaretMap map, CaretMap.Stop stop, CaretAffinity affinity, CaretRect line,
        bool forward, ICaretLayout layout)
    {
        var edge = stop;
        var edgeAffinity = affinity;
        while ((forward ? map.Next(edge, out var unit) : map.Previous(edge, out unit)) is { } next
            && unit.Kind is not (CaretMap.UnitKind.Break or CaretMap.UnitKind.BlockBoundary))
        {
            var point = map.Point(next);
            if (layout.GetCaretRect(point, CaretAffinity.Downstream) is not { } rect || IsOnLine(rect, line))
            {
                edge = next;
                edgeAffinity = CaretAffinity.Downstream;
                continue;
            }

            // At a soft wrap the end of this line is also the start of the next, where it draws downstream.
            if (forward && layout.GetCaretRect(point, CaretAffinity.Upstream) is { } wrapped && IsOnLine(wrapped, line))
            {
                edge = next;
                edgeAffinity = CaretAffinity.Upstream;
            }

            break;
        }

        return (map.Point(edge), edgeAffinity);
    }

    private static bool IsOnLine(CaretRect rect, CaretRect line)
        => Math.Min(rect.Bottom, line.Bottom) - Math.Max(rect.Y, line.Y) > Math.Min(rect.Height, line.Height) / 2;

    private void SetFocusAffinity(CaretAffinity affinity)
    {
        var selection = _document.Selection;
        _upstream = affinity == CaretAffinity.Upstream && selection.FocusNode is { } node
            ? (selection.Version, new DomPoint(node, selection.FocusOffset))
            : null;
    }

    // A position snapped onto a caret stop keeps its affinity only when snapping left it in place.
    private static (DomPoint Point, CaretAffinity Affinity) Snapped(CaretMap map, CaretPosition position)
    {
        var point = map.Snap(position.Point);
        return (point, point == position.Point ? position.Affinity : CaretAffinity.Downstream);
    }

    private (DomPoint Target, CaretAffinity Affinity, double? GoalX) MoveLine(CaretMap map, Element root, DomPoint focus, CaretRect rect,
        bool forward, ICaretLayout layout)
    {
        var x = _goal is { } goal && goal.Point == focus ? goal.X : rect.X;
        var y = forward ? rect.Bottom + 1 : rect.Y - 1;
        if (layout.GetPositionFromPoint(root, x, y) is { } position
            && layout.GetCaretRect(position.Point, position.Affinity) is { } landed && Math.Abs(landed.Y - rect.Y) > 0.5)
        {
            var (target, affinity) = Snapped(map, position);
            return (target, affinity, x);
        }

        return (map.Point(forward ? map.Last : map.First), CaretAffinity.Downstream, null);
    }

    /// <summary>Collapses the selection at the caret stop of <paramref name="root"/> nearest to
    /// <paramref name="position"/>, as a click does.</summary>
    public void CollapseTo(Element root, CaretPosition position)
    {
        ArgumentNullException.ThrowIfNull(root);
        var (caret, affinity) = Snapped(CaretMap.For(root), position);
        _document.Selection.Collapse(caret.Node, caret.Offset);
        SetFocusAffinity(affinity);
    }

    /// <summary>The select-all command of the user: selects the contents of the editing host that holds the
    /// selection, or of the body when the selection is not in one. [Selection API] "selectstart event": when
    /// the selection is empty or collapsed, selectstart fires first at the node of the new range's start, and
    /// a cancelled event leaves the selection as it is.</summary>
    public void SelectAll(Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        var selection = _document.Selection;
        if (selection.IsCollapsed && SelectAllRange() is { } before && !selection.FireSelectStart(before.Start.Node, dispatch))
        {
            return;
        }

        // Listeners may have changed the document or the selection, so the range is worked out again.
        if (SelectAllRange() is not { } all)
        {
            return;
        }

        if (all.InHost)
        {
            selection.SetBaseAndExtent(all.Start.Node, all.Start.Offset, all.End.Node, all.End.Offset);
        }
        else
        {
            selection.SelectAllChildren(all.Start.Node);
        }
    }

    private (DomPoint Start, DomPoint End, bool InHost)? SelectAllRange()
    {
        var host = _document.Selection.FocusNode is { } focus ? EditingHost.Of(focus) : null;
        if (host is not null)
        {
            var map = CaretMap.For(host);
            return (map.Start, map.End, InHost: true);
        }

        return (_document.Body ?? _document.DocumentElement) is { } root
            ? (new DomPoint(root, 0), new DomPoint(root, root.ChildNodeList.Length), InHost: false)
            : null;
    }

    // ---- execCommand ------------------------------------------------------------

    /// <summary>execCommand draft §"execCommand()": runs a supported, enabled command on the
    /// selection and returns true, firing <c>input</c> at the editing host when the DOM changed.
    /// <paramref name="parseHtml"/> parses <c>insertHTML</c> markup in the context of an element.
    /// Unsupported and disabled commands return false.</summary>
    public bool ExecCommand(string command, string value, Func<Element, string, DocumentFragment> parseHtml, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(parseHtml);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!Commands.TryGetValue(command, out var name) || !QueryCommandEnabled(name))
        {
            return false;
        }

        if (name == "selectAll")
        {
            if (FocusedTextControl() is { } focused)
            {
                HtmlFormControls.SelectAll(focused);
            }
            else
            {
                SelectAll(dispatch);
            }

            return true;
        }

        if (name is "undo" or "redo")
        {
            EditAction history = name == "undo" ? new EditAction.Undo() : new EditAction.Redo();
            if (StepHistory(undo: name == "undo") is { } changed)
            {
                Fire(dispatch, changed, "input", history.InputType, null, isComposing: false, cancelable: false, [], null);
            }

            return true;
        }

        if (FocusedTextControl() is { } control)
        {
            var edit = name switch
            {
                "insertText" or "insertHTML" => TextEdit.InsertText,
                "delete" => TextEdit.DeleteContentBackward,
                "forwardDelete" => TextEdit.DeleteContentForward,
                _ => throw new System.Diagnostics.UnreachableException(),
            };
            var text = name switch
            {
                "insertHTML" => parseHtml(control, value).TextContent,
                "insertText" => value,
                _ => string.Empty,
            };
            HtmlTextEditing.Edit(control, edit, text, EditOrigin.Script, dispatch);
            return true;
        }

        var host = SelectionHost()!;
        EditAction action = name switch
        {
            "bold" => new EditAction.ToggleFormat(InlineFormat.Bold),
            "italic" => new EditAction.ToggleFormat(InlineFormat.Italic),
            "underline" => new EditAction.ToggleFormat(InlineFormat.Underline),
            "delete" => new EditAction.Delete(EditDirection.Backward, DeletionUnit.Character),
            "forwardDelete" => new EditAction.Delete(EditDirection.Forward, DeletionUnit.Character),
            "insertParagraph" => new EditAction.InsertParagraph(),
            "insertLineBreak" => new EditAction.InsertLineBreak(),
            "insertText" => new EditAction.InsertText(value),
            "insertHTML" when EditingHost.IsPlaintextOnly(host) => new EditAction.InsertText(parseHtml(host, value).TextContent),
            "insertHTML" => new EditAction.InsertFragment(parseHtml(host, value)),
            _ => throw new System.Diagnostics.UnreachableException(),
        };
        Perform(host, action, EditOrigin.Script, dispatch);
        return true;
    }

    private Element? SelectionHost()
    {
        var range = _document.Selection.Range;
        if (range is null)
        {
            return null;
        }

        var host = EditingHost.Of(range.StartContainer);
        return host is not null && ReferenceEquals(host, EditingHost.Of(range.EndContainer)) ? host : null;
    }

    // [execCommand] Commands act on a focused text control's value and selection instead of the
    // document selection.
    private Element? FocusedTextControl()
        => _document.FocusedElement is { } focused && HtmlFormControls.IsTextControl(focused) ? focused : null;

    /// <summary>True for a command <see cref="ExecCommand"/> implements.</summary>
    public static bool QueryCommandSupported(string command) => Commands.ContainsKey(command);

    /// <summary>execCommand draft: <c>selectAll</c> is always enabled, <c>undo</c> and <c>redo</c>
    /// when the history allows, and the others when the selection lies in one editing host.</summary>
    public bool QueryCommandEnabled(string command)
    {
        if (!Commands.TryGetValue(command, out var name))
        {
            return false;
        }

        return name switch
        {
            "selectAll" => true,
            "undo" => CanUndo,
            "redo" => CanRedo,
            "insertText" or "insertHTML" or "delete" or "forwardDelete" when FocusedTextControl() is { } control => HtmlTextEditing.IsEditable(control),
            _ => FocusedTextControl() is null && SelectionHost() is not null,
        };
    }

    /// <summary>True when the whole selection has the inline format of <c>bold</c>,
    /// <c>italic</c> or <c>underline</c>, counting a pending format for the next typed text.</summary>
    public bool QueryCommandState(string command) => FormatState(command) == true;

    /// <summary>True when only part of the selection has the inline format.</summary>
    public bool QueryCommandIndeterm(string command) => Format(command) is not null && SelectionHost() is not null && FormatState(command) is null;

    /// <summary><c>"true"</c> or <c>"false"</c> for the inline format commands, else empty.</summary>
    public string QueryCommandValue(string command) => Format(command) is null || SelectionHost() is null
        ? string.Empty
        : FormatState(command) == true ? "true" : "false";

    private bool? FormatState(string command)
    {
        if (Format(command) is not { } format || SelectionHost() is not { } host)
        {
            return false;
        }

        var map = CaretMap.For(host);
        var (start, end) = SelectedRange(map);
        if (start == end && _typingStyle is { } style && style.Caret == start
            && style.Formats.FindIndex(entry => entry.Format == format) is var index and >= 0)
        {
            return style.Formats[index].On;
        }

        return EditOperations.FormatState(host, start, end, format);
    }

    private static InlineFormat? Format(string command) => Commands.TryGetValue(command, out var name)
        ? name switch
        {
            "bold" => InlineFormat.Bold,
            "italic" => InlineFormat.Italic,
            "underline" => InlineFormat.Underline,
            _ => null,
        }
        : null;
}
