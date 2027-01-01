// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Js.Hosting;

namespace Starling.Engine;

// Pointer and caret scrolling for text controls, from the lines layout gave the control.
public sealed partial class PageInput
{
    // The text control offset under a viewport point, from the lines layout gave it and its scroll, or
    // null for a control without lines.
    private (int Offset, CaretAffinity Affinity)? TextControlPositionAt(Element control, double x, double y)
        => FindTextControl(control)?.PositionAtViewportPoint(x, y);

    private TextControlGeometry? FindTextControl(Element control)
    {
        var page = _laidOut();
        return TextControlGeometry.Find(page.Root, control, page.ScrollState, _controlScrollX(control));
    }

    // The caret and value of the focused text control, to tell whether a key moved or edited it.
    private static (Element Control, int Start, int End, string Value)? TextControlCaretState(Document document)
        => document.FocusedElement is { } focused && HtmlFormControls.IsTextControl(focused)
            ? (focused, focused.SelectionStart, focused.SelectionEnd, HtmlFormControls.EditText(focused))
            : null;

    // Browsers scroll a text control to keep its caret in view when typing or a caret key moves it.
    private void RevealTextControlCaretAfter((Element Control, int Start, int End, string Value)? before)
    {
        if (TextControlCaretState(_page().Document) is { } after && before is { } previous
            && ReferenceEquals(previous.Control, after.Control)
            && (previous.Start != after.Start || previous.End != after.End || !ReferenceEquals(previous.Value, after.Value)))
        {
            RevealTextControlCaret(after.Control);
        }
    }

    private void RevealTextControlCaret(Element control)
    {
        FindTextControl(control)?.RevealCaret();
        if (_laidOut().Scripting?.LayoutHost is { } host)
        {
            ElementScrolling.IntoView(host, control, ScrollAlign.Nearest, ScrollAlign.Nearest);
        }
    }
}
