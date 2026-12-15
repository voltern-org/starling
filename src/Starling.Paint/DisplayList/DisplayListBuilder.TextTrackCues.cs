// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Text;
using Starling.Paint.Backend;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    // W3C WebVTT §7.4 default cue style: white text on rgba(0, 0, 0, 0.8), sans-serif at 5vh of the video.
    private static readonly CssColor CueTextColor = new(255, 255, 255, 255);
    private static readonly CssColor CueBackgroundColor = new(0, 0, 0, 204);
    private const double CueFontFraction = 0.05;

    // Cue boxes wrap at word breaks, which paint measures with the default fonts.
    private static readonly Lazy<ITextMeasurer> CueMeasurer = new(() => PaintBackendSelector.CreateMeasurer(FontResolver.Default, null));

    /// <summary>
    /// HTML §4.8.8: a <c>video</c> element renders the active cues of its showing subtitles and captions tracks
    /// over its frame, by the W3C WebVTT §7.2 rules for horizontal cues. Visible media controls take the bottom of
    /// the area, so cues stay above the bar.
    /// </summary>
    private static void EmitTextTrackCues(ImageBox box, double frameX, double frameY, DisplayList list, Matrix2D current, Rect? cull)
    {
        if (box.Element is not { LocalName: "video" } element)
        {
            return;
        }

        var cues = HtmlMediaElements.ShowingCues(element);
        if (cues.Count == 0)
        {
            return;
        }

        var area = new Rect(
            frameX + box.Border.Left + box.Padding.Left,
            frameY + box.Border.Top + box.Padding.Top,
            box.Frame.Width - box.Border.Left - box.Border.Right - box.Padding.Left - box.Padding.Right,
            box.Frame.Height - box.Border.Top - box.Border.Bottom - box.Padding.Top - box.Padding.Bottom);
        var fontSize = area.Height * CueFontFraction;
        if (area.Width <= 0 || fontSize <= 0)
        {
            return;
        }

        if (HtmlMediaControls.Shows(element) && MediaControlsLayout.For(area) is { } controls)
        {
            area = area with { Height = controls.Bar.Y - area.Y };
        }

        var measurer = CueMeasurer.Value;
        var font = FontSpec.Default;
        var lineHeight = measurer.NormalLineHeight(fontSize, font);
        var baseline = measurer.Baseline(fontSize, font);
        list.Add(new PushClip(area, CornerRadii.None));

        // Auto-positioned cues stack upwards from the bottom of the area, in cue order.
        var stackBottom = area.Y + area.Height;
        foreach (var cue in cues)
        {
            var (left, width) = CueBoxSpan(cue, area);
            var lines = WrapCueText(CueDisplayText(cue.Text), width, fontSize, font, measurer);
            if (lines.Count == 0)
            {
                continue;
            }

            var height = lines.Count * lineHeight;
            double top;
            if (cue.Line is not { } line)
            {
                top = stackBottom - height;
                stackBottom = top;
            }
            else if (cue.SnapToLines)
            {
                top = line >= 0
                    ? area.Y + (Math.Truncate(line) * lineHeight)
                    : area.Y + area.Height + ((Math.Truncate(line) + 1) * lineHeight) - height;
            }
            else
            {
                top = area.Y + (area.Height * line / 100) - (cue.LineAlign switch
                {
                    LineAlignSetting.Center => height / 2,
                    LineAlignSetting.End => height,
                    _ => 0,
                });
            }

            top = Math.Clamp(top, area.Y, Math.Max(area.Y, area.Y + area.Height - height));
            for (var i = 0; i < lines.Count; i++)
            {
                var (text, advance) = lines[i];
                var x = cue.Align switch
                {
                    AlignSetting.Start or AlignSetting.Left => left,
                    AlignSetting.End or AlignSetting.Right => left + width - advance,
                    _ => left + ((width - advance) / 2),
                };
                var lineTop = top + (i * lineHeight);
                var background = new Rect(x, lineTop, advance, lineHeight);
                Emit(list, new FillRect(background, CueBackgroundColor, FillRectPixelAlignment.Preserve), background, current, cull);
                Emit(list, new DrawText
                {
                    Text = text,
                    X = x,
                    BaselineY = lineTop + baseline,
                    FontSize = fontSize,
                    Color = CueTextColor,
                    Font = font,
                }, background, current, cull);
            }
        }

        list.Add(PopClip.Instance);
    }

    // WebVTT §7.2 steps for the computed position, position alignment and size of a horizontal cue, in the
    // area's coordinates: the left edge and width of the cue box.
    private static (double Left, double Width) CueBoxSpan(VttCue cue, Rect area)
    {
        var position = cue.Position ?? cue.Align switch
        {
            AlignSetting.Start or AlignSetting.Left => 0,
            AlignSetting.End or AlignSetting.Right => 100,
            _ => 50,
        };
        var alignment = cue.PositionAlign switch
        {
            PositionAlignSetting.LineLeft => PositionAlignSetting.LineLeft,
            PositionAlignSetting.LineRight => PositionAlignSetting.LineRight,
            PositionAlignSetting.Center => PositionAlignSetting.Center,
            _ => cue.Align switch
            {
                AlignSetting.Start or AlignSetting.Left => PositionAlignSetting.LineLeft,
                AlignSetting.End or AlignSetting.Right => PositionAlignSetting.LineRight,
                _ => PositionAlignSetting.Center,
            },
        };
        var maximum = alignment switch
        {
            PositionAlignSetting.LineLeft => 100 - position,
            PositionAlignSetting.LineRight => position,
            _ => Math.Min(position, 100 - position) * 2,
        };
        var size = Math.Min(cue.Size, maximum);
        var left = alignment switch
        {
            PositionAlignSetting.LineLeft => position,
            PositionAlignSetting.LineRight => position - size,
            _ => position - (size / 2),
        };
        return (area.X + (area.Width * left / 100), area.Width * size / 100);
    }

    // WebVTT §6.4 cue text parsing: the text runs without tags or ruby text, with character references decoded.
    private static string CueDisplayText(string text) => WebVttCueText.PlainText(WebVttCueText.Parse(text));

    // Greedy breaks at spaces within the box width. A word wider than the box takes a line of its own, and the
    // cue area clips it.
    private static List<(string Text, double Advance)> WrapCueText(string text, double width, double fontSize, FontSpec font, ITextMeasurer measurer)
    {
        var lines = new List<(string, double)>();
        foreach (var paragraph in text.Split('\n'))
        {
            var current = "";
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (current.Length > 0 && measurer.MeasureWidth(candidate, fontSize, font) > width)
                {
                    lines.Add((current, measurer.MeasureWidth(current, fontSize, font)));
                    current = word;
                }
                else
                {
                    current = candidate;
                }
            }

            if (current.Length > 0)
            {
                lines.Add((current, measurer.MeasureWidth(current, fontSize, font)));
            }
        }

        return lines;
    }
}
