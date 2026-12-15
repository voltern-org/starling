// SPDX-License-Identifier: Apache-2.0
using Starling.Layout;

namespace Starling.Paint.DisplayList;

/// <summary>A part of the media controls bar.</summary>
public enum MediaControlPart
{
    /// <summary>No part: outside the bar, or a gap between its parts.</summary>
    None,

    /// <summary>The play and pause button.</summary>
    Play,

    /// <summary>The timeline, which seeks.</summary>
    Timeline,

    /// <summary>The mute button.</summary>
    Mute,
}

/// <summary>
/// The geometry of the media controls bar along the bottom of a media element's content box, in the coordinates of
/// that box. Paint draws the bar from it and pointer input finds the pressed part with it, so both agree.
/// </summary>
/// <param name="Bar">The whole bar.</param>
/// <param name="Play">The play and pause button.</param>
/// <param name="Track">The timeline track. A press anywhere in <paramref name="Timeline"/> seeks along it.</param>
/// <param name="Timeline">The timeline's press area: the track's width and the bar's height.</param>
/// <param name="Mute">The mute button.</param>
public sealed record MediaControlsLayout(Rect Bar, Rect Play, Rect Track, Rect Timeline, Rect Mute)
{
    /// <summary>The bar's height in CSS px, unless the content box is lower.</summary>
    public const double BarHeight = 40;

    /// <summary>The font size of the elapsed time and duration readout, in CSS px.</summary>
    public const double ReadoutFontSize = 12;

    private const double ButtonSize = 32;
    private const double Gap = 8;
    private const double TrackHeight = 4;
    private const double ReadoutWidth = 96;

    // The readout shows only when the track keeps at least this width beside it.
    private const double MinTrackWidth = 80;

    /// <summary>The elapsed time and duration readout between the timeline and the mute button, or null when the
    /// bar is too narrow for it.</summary>
    public Rect? Readout { get; init; }

    /// <summary>The bar for a content box, or null when the box is too small to hold one.</summary>
    public static MediaControlsLayout? For(Rect content)
    {
        var height = Math.Min(BarHeight, content.Height);
        var button = Math.Min(ButtonSize, height);
        if (content.Width < (2 * button) + (4 * Gap) || button <= 0)
        {
            return null;
        }

        var bar = new Rect(content.X, content.Y + content.Height - height, content.Width, height);
        var centerY = bar.Y + (height / 2);
        var play = new Rect(bar.X + (Gap / 2), centerY - (button / 2), button, button);
        var mute = new Rect(bar.X + bar.Width - (Gap / 2) - button, play.Y, button, button);
        var trackX = play.X + button + Gap;
        var trackEnd = mute.X - Gap;
        Rect? readout = null;
        if (trackEnd - trackX - ReadoutWidth - Gap >= MinTrackWidth)
        {
            readout = new Rect(trackEnd - ReadoutWidth, bar.Y, ReadoutWidth, height);
            trackEnd -= ReadoutWidth + Gap;
        }

        var trackWidth = trackEnd - trackX;
        var track = new Rect(trackX, centerY - (TrackHeight / 2), trackWidth, TrackHeight);
        return new MediaControlsLayout(bar, play, track, new Rect(trackX, bar.Y, trackWidth, height), mute) { Readout = readout };
    }

    /// <summary>The part at a point, and for <see cref="MediaControlPart.Timeline"/> the fraction of the track
    /// from its start, from 0 to 1.</summary>
    public (MediaControlPart Part, double Fraction) PartAt(double x, double y)
    {
        if (Contains(Play, x, y))
        {
            return (MediaControlPart.Play, 0);
        }

        if (Contains(Mute, x, y))
        {
            return (MediaControlPart.Mute, 0);
        }

        if (Contains(Timeline, x, y))
        {
            return (MediaControlPart.Timeline, FractionAt(x));
        }

        return (MediaControlPart.None, 0);
    }

    /// <summary>The fraction of the track from its start at <paramref name="x"/>, from 0 to 1.</summary>
    public double FractionAt(double x) => Math.Clamp((x - Track.X) / Track.Width, 0, 1);

    /// <summary>True when the point is on the bar.</summary>
    public bool IsOnBar(double x, double y) => Contains(Bar, x, y);

    private static bool Contains(Rect rect, double x, double y)
        => x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height;
}
