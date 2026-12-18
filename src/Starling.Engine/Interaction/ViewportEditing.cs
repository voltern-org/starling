// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

/// <summary>
/// The selection paint of one page's still frames, for a host that shows pictures instead of a frame loop. The caret
/// does not blink. It keeps how far the focused text control's value is scrolled from one frame to the next, so the
/// caret stays inside the control and a press lands on the character the picture shows.
/// </summary>
public sealed class ViewportEditing
{
    private (Element Control, double ScrollX)? _controlScroll;

    /// <summary>How far the last frame scrolled <paramref name="control"/>'s value to the left, in CSS pixels; 0 for a
    /// control that was not focused then. Pass it as the <c>controlScrollX</c> of <see cref="PageInput"/>.</summary>
    public double ControlScrollX(Element control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return _controlScroll is { } kept && ReferenceEquals(kept.Control, control) ? kept.ScrollX : 0;
    }

    internal EditingPaint? Resolve(LaidOutPage page)
    {
        var focused = page.Document.FocusedElement;
        var previous = focused is null ? 0 : ControlScrollX(focused);
        var editing = EditingPaintResolver.Resolve(page.Root, page.Document, page.Style, page.ScrollState, caretVisible: true,
            previous, CaretGeometry.BoxLookup.Of(page));
        _controlScroll = focused is not null && editing?.ControlScroll is { } scroll ? (focused, scroll.ScrollX) : null;
        if (page.Scripting?.LayoutHost is { } host)
        {
            host.ControlScroll = _controlScroll;
        }

        return editing;
    }
}
