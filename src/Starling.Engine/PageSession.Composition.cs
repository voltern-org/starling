// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Dom.Events;

namespace Starling.Engine;

// Input-method compositions, as a native text-input driver reports them. The event order
// follows UI Events §4.7 and Input Events §4: the IME's key presses report "Process" with
// keyCode 229, and each change fires compositionupdate, beforeinput and input with
// insertCompositionText.
public sealed partial class PageSession
{
    private const int ProcessKeyCode = 229;

    private ImeComposition? _composition;

    /// <summary>
    /// Starts a composition in the focused text control or editing host. Fires <c>keydown</c> with key
    /// <c>Process</c>, <c>compositionstart</c> with the selected text, then <c>keyup</c>. The selection
    /// becomes the composed text.
    /// </summary>
    /// <exception cref="NoTextControlFocusedException">No text control or editing host takes input.</exception>
    /// <exception cref="InvalidOperationException">A composition is already in progress.</exception>
    public Task<PageState> StartCompositionAsync(CancellationToken ct = default)
        => StateAsync(() =>
        {
            if (ActiveComposition() is not null)
            {
                throw new InvalidOperationException("A composition is already in progress.");
            }

            var document = RequirePage().Document;
            ProcessKey("keydown", isComposing: false);
            BeginComposition(document);
            ProcessKey("keyup", isComposing: true);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Replaces the composed text with <paramref name="text"/>, starting a composition first when none is
    /// in progress. Fires <c>keydown</c> with key <c>Process</c>, <c>compositionupdate</c>, a
    /// <c>beforeinput</c> that cannot be cancelled and <c>input</c>, both <c>insertCompositionText</c> with
    /// <c>isComposing</c> set, then <c>keyup</c>.
    /// </summary>
    /// <exception cref="NoTextControlFocusedException">No composition is in progress and no text control or
    /// editing host takes input.</exception>
    public Task<PageState> UpdateCompositionAsync(string text, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(text);
            var document = RequirePage().Document;
            var active = ActiveComposition();
            ProcessKey("keydown", isComposing: active is not null);
            var composition = active ?? BeginComposition(document);
            Compose(composition, text);
            ProcessKey("keyup", isComposing: _composition is not null);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Ends the composition with <paramref name="text"/> as the final text. Fires the events of
    /// <see cref="UpdateCompositionAsync"/>, with <c>compositionend</c> before <c>keyup</c>. The composed
    /// text becomes one step in the undo history.
    /// </summary>
    /// <exception cref="InvalidOperationException">No composition is in progress.</exception>
    public Task<PageState> CommitCompositionAsync(string text, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(text);
            var composition = ActiveComposition() ?? throw new InvalidOperationException("No composition is in progress.");
            ProcessKey("keydown", isComposing: true);
            Compose(composition, text);
            EndComposition(composition, text);
            ProcessKey("keyup", isComposing: false);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Ends the composition and removes the composed text. Fires <c>compositionupdate</c>,
    /// <c>beforeinput</c> and <c>input</c> with empty data, then <c>compositionend</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No composition is in progress.</exception>
    public Task<PageState> CancelCompositionAsync(CancellationToken ct = default)
        => StateAsync(() =>
        {
            var composition = ActiveComposition() ?? throw new InvalidOperationException("No composition is in progress.");
            Compose(composition, string.Empty);
            EndComposition(composition, string.Empty);
            RelayoutIfNeeded();
            return State();
        }, ct);

    // A composition ends with its document, or when its target leaves the document.
    private ImeComposition? ActiveComposition()
    {
        if (_composition is { } composition
            && (!composition.Target.IsConnectedToDocument || !ReferenceEquals(composition.Target.OwnerDocument, RequirePage().Document)))
        {
            _composition = null;
        }

        return _composition;
    }

    private ImeComposition BeginComposition(Document document)
    {
        ImeComposition composition;
        string selected;
        if (document.FocusedElement is { } control && HtmlFormControls.IsTextControl(control))
        {
            var value = HtmlFormControls.Value(control);
            var start = Math.Clamp(control.SelectionStart, 0, value.Length);
            var end = Math.Clamp(control.SelectionEnd, start, value.Length);
            composition = new ImeComposition.InTextControl(control, ControlState.Of(control), start, end - start);
            selected = value[start..end];
        }
        else if (EditingHost.ForInput(document) is { } host)
        {
            composition = new ImeComposition.InEditingHost(host);
            selected = document.Selection.Range?.Stringify() ?? string.Empty;
        }
        else
        {
            throw NoTextControl(document, document.FocusedElement) ?? new NoTextControlFocusedException("No text control or editing host takes input.");
        }

        _composition = composition;
        Dispatch(composition.Target, new CompositionEvent("compositionstart", ComposedEvent) { Data = selected, View = document.WindowTarget });
        return composition;
    }

    private void Compose(ImeComposition composition, string text)
    {
        var document = RequirePage().Document;
        Dispatch(composition.Target, new CompositionEvent("compositionupdate", ComposedEvent) { Data = text, View = document.WindowTarget });
        switch (composition)
        {
            case ImeComposition.InTextControl control:
                _composition = ComposeInTextControl(control, text);
                break;
            case ImeComposition.InEditingHost host:
                document.Editor.Compose(host.Host, text, Dispatch);
                break;
        }
    }

    private ImeComposition.InTextControl ComposeInTextControl(ImeComposition.InTextControl composition, string text)
    {
        var control = composition.Control;
        var start = Math.Clamp(composition.Start, 0, HtmlFormControls.Value(control).Length);
        Dispatch(control, CompositionInput("beforeinput", text));
        if (control.HasAttribute("readonly") || control.HasAttribute("disabled"))
        {
            return composition;
        }

        var value = HtmlFormControls.Value(control);
        start = Math.Min(start, value.Length);
        var end = Math.Min(start + composition.Length, value.Length);
        HtmlFormControls.ReplaceFromUser(control, string.Concat(value.AsSpan(0, start), text, value.AsSpan(end)), start, end - start);
        HtmlFormControls.SetSelectionRange(control, start + text.Length, start + text.Length, "none");
        Dispatch(control, CompositionInput("input", text));
        return composition with { Start = start, Length = text.Length };
    }

    // Input Events §3.1: target ranges are empty in text controls.
    private InputEvent CompositionInput(string type, string text) =>
        new(type, ComposedEvent)
        {
            Data = text,
            InputType = "insertCompositionText",
            IsComposing = true,
            View = RequirePage().Document.WindowTarget,
        };

    private void EndComposition(ImeComposition composition, string text)
    {
        _composition = null;
        var document = RequirePage().Document;
        if (composition is ImeComposition.InEditingHost)
        {
            document.Editor.EndComposition();
        }
        else if (composition is ImeComposition.InTextControl { Control: var control, Before: var before }
            && ControlState.Of(control) is var after && after != before)
        {
            document.Editor.RecordControlEdit(control, before, after, "insertCompositionText");
        }

        Dispatch(composition.Target, new CompositionEvent("compositionend", ComposedEvent) { Data = text, View = document.WindowTarget });
    }

    private static EventInit ComposedEvent => new(Bubbles: true, Cancelable: false, Composed: true);

    // UI Events §4.7.5: key events an input method handles report key "Process" and keyCode 229. They
    // have no default action.
    private void ProcessKey(string type, bool isComposing)
    {
        var document = RequirePage().Document;
        Dispatch(HtmlKeyboard.KeyTarget(document), new KeyboardEvent(type, new EventInit(Bubbles: true, Cancelable: true, Composed: true))
        {
            Key = "Process",
            KeyCode = ProcessKeyCode,
            Which = ProcessKeyCode,
            IsComposing = isComposing,
            View = document.WindowTarget,
        });
    }
}
