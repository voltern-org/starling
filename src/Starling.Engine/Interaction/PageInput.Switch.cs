// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;

namespace Starling.Engine;

public sealed partial class PageInput
{
    private bool PressSwitch(Element target, PointerInput pointer)
    {
        if (target is not { Namespace: Element.HtmlNamespace, LocalName: "input" } || !target.HasAttribute("switch")
            || HtmlFormControls.InputType(target) != "checkbox" || !HtmlFormControls.IsMutable(target))
        {
            return false;
        }

        var page = _laidOut();
        var scroll = page.ScrollState.Root;
        if (BoxOfNearest(page, target)?.Style is not { } style
            || style.Get(PropertyId.Appearance) is not CssKeyword { Name: "auto" }
            || BoxHitTester.Locate(page.Root, target, scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup,
                page.StickyShiftLookup, static box => box.Style) is not { BorderBox: var rect }
            || rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        var layout = SwitchControlLayout.For(style, rect.Width, rect.Height);
        var on = HtmlFormControls.Checked(target);
        var start = layout.Vertical ? rect.Y - scroll.OffsetY : rect.X - scroll.OffsetX;
        var offset = (layout.Vertical ? pointer.Y : pointer.X) - start;
        var thumb = layout.Thumb(target);
        var edge = layout.Vertical ? thumb.Y : thumb.X;
        if (offset < edge || offset > edge + thumb.Width)
        {
            return false;
        }

        target.FormState.SwitchPosition = on ? 1 : 0;
        _drag = new DragSelection.Switch(target, layout, start, on);
        return true;
    }

    private void CancelSwitchDrag()
    {
        if (_drag is DragSelection.Switch thumb)
        {
            HtmlFormControls.CancelSwitchDrag(thumb.Control);
            _drag = null;
        }
    }

    private static bool IsDraggingSwitch(DragSelection.Switch thumb) =>
        thumb.Control.IsConnectedToDocument && thumb.Control.FormStateIfAny?.SwitchPosition is not null
        && HtmlFormControls.IsMutable(thumb.Control);

    private static void ExtendSwitchDrag(DragSelection.Switch thumb, double x, double y)
    {
        var control = thumb.Control;
        if (!IsDraggingSwitch(thumb))
        {
            HtmlFormControls.CancelSwitchDrag(control);
            return;
        }

        var offset = (thumb.Layout.Vertical ? y : x) - thumb.Start;
        var motion = thumb.Layout.Move(offset, thumb.On, thumb.Crossed);
        thumb.Crossed = motion.Crossed;
        thumb.Click = motion.Click;
        if (control.FormState.SwitchPosition != motion.Position)
        {
            control.FormState.SwitchPosition = motion.Position;
            control.NoteFormStateChanged();
        }
    }

    private static Element? ReleaseSwitch(DragSelection.Switch thumb, Element? clickTarget, Element? captured)
    {
        bool valid = IsDraggingSwitch(thumb);
        HtmlFormControls.CancelSwitchDrag(thumb.Control);
        if (captured is not null && !ReferenceEquals(captured, thumb.Control))
        {
            return clickTarget;
        }

        // HTML §4.10.5.1.17. Crossing the track activates even after leaving
        // the element. Returning or a script mutation cancels the gesture.
        if (!valid || thumb.Click == SwitchClick.Suppress)
        {
            return null;
        }

        return thumb.Click == SwitchClick.Toggle ? thumb.Control : clickTarget;
    }
}
