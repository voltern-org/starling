// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Layout;

namespace Starling.Engine;

public sealed partial class PageInput
{
    private bool PressSlider(Element target, PointerInput pointer)
    {
        if (target is not { Namespace: Element.HtmlNamespace, LocalName: "input" }
            || !MutableRange(target) || LocateSlider(target, pointer.X, pointer.Y) is not { } hit)
        {
            return false;
        }

        var slider = new DragSelection.Slider(target, HtmlFormControls.ValueAsNumber(target));
        _drag = slider;
        // A press on the track jumps immediately. Grabbing the thumb leaves
        // its value alone until the pointer moves.
        if (Math.Abs(hit.Offset - hit.Track.ThumbCenter(target)) > hit.Track.Diameter / 2)
        {
            MoveSlider(slider, hit.Track, hit.Offset);
        }

        return true;
    }

    private static bool MutableRange(Element input) => input.IsConnectedToDocument
        && HtmlFormControls.InputType(input) == "range" && HtmlFormControls.IsMutable(input);

    private (RangeControlLayout Track, double Offset)? LocateSlider(Element target, double x, double y)
    {
        var page = _laidOut();
        if (BoxOfNearest(page, target) is not { Style: { } style } box || !ReferenceEquals(box.Element, target)
            || box.Frame.Width <= 0 || box.Frame.Height <= 0
            || !new BoxGeometry(page.ScrollState, false).ToViewport(box).TryMapBack(x, y, out var localX, out var localY))
        {
            return null;
        }

        var track = RangeControlLayout.For(target, style, box.Frame.Width, box.Frame.Height);
        return (track, track.Axis.Vertical ? localY : localX);
    }

    private void ExtendSliderDrag(DragSelection.Slider slider, double x, double y)
    {
        if (!MutableRange(slider.Control) || LocateSlider(slider.Control, x, y) is not { } hit)
        {
            _drag = null;
            return;
        }

        MoveSlider(slider, hit.Track, hit.Offset);
    }

    private void MoveSlider(DragSelection.Slider slider, RangeControlLayout track, double offset)
    {
        if (track.Extent > track.Diameter && HtmlFormControls.SetRangeValueFromUser(slider.Control, track.ValueAt(slider.Control, offset)))
        {
            slider.Changed = true;
            Dispatch(slider.Control, HtmlActivation.InputEvent());
        }
    }

    private void ReleaseSlider(DragSelection.Slider slider)
    {
        if (slider.Changed && MutableRange(slider.Control) && HtmlFormControls.ValueAsNumber(slider.Control) != slider.Initial)
        {
            HtmlFormControls.SetUserValidityOf(slider.Control, value: true);
            Dispatch(slider.Control, HtmlActivation.ChangeEvent());
        }
    }
}
