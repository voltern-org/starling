// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Engine;

public sealed partial class PageInput
{
    // HTML §4.8.11.13: a primary press on the controls of a media element plays or pauses it, seeks along the
    // timeline or mutes it. A press on the timeline starts a scrub that seeks with each move until the release. A
    // press on a video's picture above the bar plays or pauses it, as in Chrome and Firefox. Returns true when the
    // press was on a media element that shows controls, so it selects no text.
    private bool PressMediaControls(Element target, PointerInput pointer)
    {
        if (!HtmlMediaControls.Shows(target))
        {
            return false;
        }

        if (MediaControlsAt(target, pointer.X, pointer.Y) is not { } at)
        {
            return true;
        }

        switch (at.Layout.PartAt(at.X, at.Y))
        {
            case (MediaControlPart.Play, _):
                HtmlMediaControls.TogglePlayback(target);
                break;
            case (MediaControlPart.Timeline, var fraction):
                HtmlMediaControls.SeekToFraction(target, fraction);
                _drag = new DragSelection.Scrub(target);
                break;
            case (MediaControlPart.Mute, _):
                HtmlMediaControls.ToggleMuted(target);
                break;
            case (MediaControlPart.None, _) when target.LocalName == "video" && !at.Layout.IsOnBar(at.X, at.Y):
                HtmlMediaControls.TogglePlayback(target);
                break;
        }

        return true;
    }

    // A move during a scrub seeks to the track fraction under the pointer, wherever the pointer is.
    private void ExtendScrub(DragSelection.Scrub scrub, double x, double y)
    {
        if (!scrub.Media.IsConnectedToDocument || !HtmlMediaControls.Shows(scrub.Media))
        {
            _drag = null;
            return;
        }

        if (MediaControlsAt(scrub.Media, x, y) is { } at)
        {
            HtmlMediaControls.SeekToFraction(scrub.Media, at.Layout.FractionAt(at.X));
        }
    }

    // The controls of a media element and the viewport point (x, y) in its content box. The page's document reads
    // the page's boxes; a frame's document maps the point through the frames on the way.
    private (MediaControlsLayout Layout, double X, double Y)? MediaControlsAt(Element media, double x, double y)
    {
        if (!ReferenceEquals(media.OwnerDocument, _page().Document))
        {
            return _frameContentPoint(media, x, y) is { } point
                && MediaControlsLayout.For(new LayoutRect(0, 0, point.Width, point.Height)) is { } framed
                ? (framed, point.X, point.Y)
                : null;
        }

        var page = _laidOut();
        var scroll = page.ScrollState.Root;
        if (BoxHitTester.Locate(page.Root, media, scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup,
                page.StickyShiftLookup, static box => box.Style) is not { } placement)
        {
            return null;
        }

        var box = placement.BorderBox;
        var left = box.X + placement.Border.Left + placement.Padding.Left;
        var top = box.Y + placement.Border.Top + placement.Padding.Top;
        var content = new LayoutRect(0, 0,
            box.Width - placement.Border.Left - placement.Border.Right - placement.Padding.Left - placement.Padding.Right,
            box.Height - placement.Border.Top - placement.Border.Bottom - placement.Padding.Top - placement.Padding.Bottom);
        return MediaControlsLayout.For(content) is { } layout
            ? (layout, x + scroll.OffsetX - left, y + scroll.OffsetY - top)
            : null;
    }
}
