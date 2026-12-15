// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    private static readonly CssColor VideoBarColor = new(0, 0, 0, 140);
    private static readonly CssColor VideoIconColor = new(255, 255, 255, 255);
    private static readonly CssColor VideoTrackColor = new(255, 255, 255, 80);
    private static readonly CssColor VideoBufferedColor = new(255, 255, 255, 150);
    private static readonly CssColor AudioBarColor = new(241, 243, 244, 255);
    private static readonly CssColor AudioIconColor = new(32, 33, 36, 255);
    private static readonly CssColor AudioTrackColor = new(0, 0, 0, 40);
    private static readonly CssColor AudioBufferedColor = new(0, 0, 0, 90);

    /// <summary>
    /// HTML §4.8.11.13: a media element with a <c>controls</c> attribute shows the user agent's controls. They are a
    /// bar along the bottom of the content box, over the video frame or poster: a play or pause button, a timeline
    /// with the buffered and played parts and a thumb at the position, and a mute button. The geometry comes from
    /// <see cref="MediaControlsLayout"/>, which pointer input uses too.
    /// </summary>
    private void EmitMediaControls(ImageBox box, double frameX, double frameY, DisplayList list, Matrix2D current, Rect? cull)
    {
        if (box.Element is not { } element || !HtmlMediaControls.Shows(element))
        {
            return;
        }

        var content = new Rect(
            frameX + box.Border.Left + box.Padding.Left,
            frameY + box.Border.Top + box.Padding.Top,
            box.Frame.Width - box.Border.Left - box.Border.Right - box.Padding.Left - box.Padding.Right,
            box.Frame.Height - box.Border.Top - box.Border.Bottom - box.Padding.Top - box.Padding.Bottom);
        if (MediaControlsLayout.For(content) is not { } layout
            || (cull is { } c && !Intersects(TransformedAabb(layout.Bar, current), c)))
        {
            return;
        }

        var audio = element.LocalName == "audio";
        var icon = audio ? AudioIconColor : VideoIconColor;
        var barRadius = audio ? layout.Bar.Height / 2 : 0;
        Emit(list, new FillRoundedRect(layout.Bar, CornerRadii.Uniform(barRadius, barRadius, barRadius, barRadius),
            audio ? AudioBarColor : VideoBarColor), layout.Bar, current, cull);

        EmitPlayIcon(layout.Play, !HtmlMediaElements.IsPaused(element), icon, list, current, cull);
        EmitTimeline(element, layout.Track, audio, list, current, cull);
        EmitMuteIcon(layout.Mute, HtmlMediaElements.OutputVolume(element) == 0, icon, list, current, cull);
        if (layout.Readout is { } readout)
        {
            EmitReadout(readout, HtmlMediaControls.Readout(element), icon, list, current, cull);
        }
    }

    // The elapsed time and duration, from the readout's left edge and centred on the bar. Text that does not fit,
    // such as times past an hour, is cut at the readout's edge.
    private static void EmitReadout(Rect readout, string text, CssColor color, DisplayList list, Matrix2D current, Rect? cull)
    {
        const double size = MediaControlsLayout.ReadoutFontSize;
        list.Add(new PushClip(readout, CornerRadii.None));
        Emit(list, new DrawText
        {
            Text = text,
            X = readout.X,
            BaselineY = Math.Round(readout.Y + (readout.Height / 2) + (size * 0.35)),
            FontSize = size,
            Color = color,
            Font = FontSpec.Default,
        }, readout, current, cull);
        list.Add(PopClip.Instance);
    }

    // A pause sign while playing, else a play triangle, centred in the button.
    private static void EmitPlayIcon(Rect button, bool playing, CssColor color, DisplayList list, Matrix2D current, Rect? cull)
    {
        if (playing)
        {
            foreach (var left in (ReadOnlySpan<double>)[0.32, 0.56])
            {
                var bar = new Rect(button.X + (button.Width * left), button.Y + (button.Height * 0.28), button.Width * 0.12, button.Height * 0.44);
                Emit(list, new FillRect(bar, color, FillRectPixelAlignment.Preserve), bar, current, cull);
            }

            return;
        }

        FillPolygon(button, [(0.36, 0.26), (0.74, 0.5), (0.36, 0.74)], color, list, current, cull);
    }

    // A speaker, with a sound wave while audible and a cross while muted or at volume 0.
    private static void EmitMuteIcon(Rect button, bool silent, CssColor color, DisplayList list, Matrix2D current, Rect? cull)
    {
        FillPolygon(button, [(0.22, 0.4), (0.36, 0.4), (0.54, 0.24), (0.54, 0.76), (0.36, 0.6), (0.22, 0.6)], color, list, current, cull);
        var stroke = Math.Max(1.5, button.Width * 0.06);
        if (silent)
        {
            Line(button, 0.64, 0.38, 0.84, 0.62, color, stroke, list, current, cull);
            Line(button, 0.84, 0.38, 0.64, 0.62, color, stroke, list, current, cull);
            return;
        }

        var wave = new StrokeSegments(
            button.X + (button.Width * 0.66), button.Y + (button.Height * 0.34),
            button.X + (button.Width * 0.76), button.Y + (button.Height * 0.5),
            button.X + (button.Width * 0.66), button.Y + (button.Height * 0.66),
            color, stroke);
        Emit(list, wave, button, current, cull);
    }

    // The track, each buffered range, the played part up to the position and a round thumb at the position.
    private static void EmitTimeline(Element element, Rect track, bool audio, DisplayList list, Matrix2D current, Rect? cull)
    {
        var radius = track.Height / 2;
        var radii = CornerRadii.Uniform(radius, radius, radius, radius);
        Emit(list, new FillRoundedRect(track, radii, audio ? AudioTrackColor : VideoTrackColor), track, current, cull);
        var duration = HtmlMediaElements.Duration(element);
        if (!double.IsFinite(duration) || duration <= 0)
        {
            return;
        }

        var buffered = HtmlMediaElements.Buffered(element);
        for (var i = 0; i < buffered.Length; i++)
        {
            var start = Math.Clamp(buffered.Start(i) / duration, 0, 1);
            var end = Math.Clamp(buffered.End(i) / duration, 0, 1);
            var part = new Rect(track.X + (start * track.Width), track.Y, (end - start) * track.Width, track.Height);
            if (part.Width > 0)
            {
                Emit(list, new FillRoundedRect(part, radii, audio ? AudioBufferedColor : VideoBufferedColor), part, current, cull);
            }
        }

        var fraction = Math.Clamp(HtmlMediaElements.CurrentTime(element) / duration, 0, 1);
        var played = track with { Width = fraction * track.Width };
        if (played.Width > 0)
        {
            Emit(list, new FillRoundedRect(played, radii, RangeAccentColor), played, current, cull);
        }

        const double thumb = 12;
        var thumbRect = new Rect(track.X + played.Width - (thumb / 2), track.Y + radius - (thumb / 2), thumb, thumb);
        Emit(list, new FillRoundedRect(thumbRect, CornerRadii.Uniform(thumb / 2, thumb / 2, thumb / 2, thumb / 2), RangeAccentColor),
            thumbRect, current, cull);
    }

    // Fills a polygon whose points are fractions of `box`.
    private static void FillPolygon(Rect box, (double X, double Y)[] points, CssColor color, DisplayList list, Matrix2D current, Rect? cull)
    {
        var contour = new (double X, double Y)[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            contour[i] = (box.X + (points[i].X * box.Width), box.Y + (points[i].Y * box.Height));
        }

        list.Add(new PushClipPath(new ClipShape.Polygon([contour], EvenOdd: false)));
        Emit(list, new FillRect(box, color, FillRectPixelAlignment.Preserve), box, current, cull);
        list.Add(PopClipPath.Instance);
    }

    // A straight stroke between two points given as fractions of `box`.
    private static void Line(Rect box, double x0, double y0, double x1, double y1, CssColor color, double width,
        DisplayList list, Matrix2D current, Rect? cull)
    {
        var (ax, ay) = (box.X + (x0 * box.Width), box.Y + (y0 * box.Height));
        var (bx, by) = (box.X + (x1 * box.Width), box.Y + (y1 * box.Height));
        Emit(list, new StrokeSegments(ax, ay, (ax + bx) / 2, (ay + by) / 2, bx, by, color, width), box, current, cull);
    }
}
