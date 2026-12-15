// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Dom.Events;

namespace Starling.Html.MediaCapture;

/// <summary>Media Capture and Streams §4.3 <c>MediaStreamTrackState</c>.</summary>
public enum MediaStreamTrackState
{
    Live,
    Ended,
}

/// <summary>One frame of a video track.</summary>
/// <param name="Image">Straight RGBA pixels. Immutable and shared: do not dispose.</param>
/// <param name="TimestampMs">The event loop time of the paint that captured the frame.</param>
public sealed record VideoTrackFrame(DecodedImage Image, double TimestampMs);

/// <summary>Media Capture and Streams §4.3 <c>MediaStreamTrack</c>: one
/// track of media from a source.</summary>
public abstract class MediaStreamTrack : EventTarget
{
    private static readonly ConditionalWeakTable<Document, List<MediaStreamTrack>> LiveTracks = [];

    private readonly PixelScope _pixels;
    private readonly Document? _document;
    private PixelLease<DecodedImage>? _frame;
    private double _frameTimestampMs;

    /// <summary>A live track whose frames <see cref="PaintFrames"/> adds for
    /// <paramref name="document"/>. A track without a document gets no frames.</summary>
    private protected MediaStreamTrack(string kind, string label, Document? document, PixelScope pixels)
    {
        Kind = kind;
        Label = label;
        _document = document;
        _pixels = pixels;
        Id = Guid.NewGuid().ToString();
        if (document is not null)
        {
            LiveTracks.GetValue(document, static _ => []).Add(this);
        }
    }

    /// <summary><c>"audio"</c> or <c>"video"</c>.</summary>
    public string Kind { get; }

    /// <summary>A UUID that identifies the track.</summary>
    public string Id { get; }

    /// <summary>The source's label. Empty for a source without a device.</summary>
    public string Label { get; }

    /// <summary>§4.3.1.1: a disabled track carries black frames or silence.</summary>
    public virtual bool Enabled { get; set; } = true;

    /// <summary>§4.3.1.1: true while the source gives the track no media.</summary>
    public bool Muted { get; private set; }

    public MediaStreamTrackState ReadyState { get; private set; }

    /// <summary>§4.3.8 the current settings of the track's source.</summary>
    public abstract MediaTrackSettings Settings { get; }

    /// <summary>§4.3.8 <c>getConstraints()</c>: the constraints last applied.</summary>
    public MediaTrackConstraints Constraints { get; private set; } = MediaTrackConstraints.None;

    /// <summary>
    /// §4.3.1 <c>applyConstraints()</c> by the ApplyConstraints algorithm.
    /// The source has one settings dictionary, so the settings stay and the
    /// constraints replace the current ones when it satisfies them. Returns
    /// null then, and for an ended track, which keeps its constraints.
    /// Otherwise returns the failed constraint, possibly empty, and keeps the
    /// current constraints.
    /// </summary>
    public string? ApplyConstraints(MediaTrackConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (ReadyState == MediaStreamTrackState.Ended)
        {
            return null;
        }

        if (MediaConstraintSelection.Select([Settings], constraints) is MediaSettingsSelection.Overconstrained failed)
        {
            return failed.Constraint;
        }

        Constraints = constraints;
        return null;
    }

    /// <summary>The newest frame, or null before the first frame, after the
    /// track ends, and once the realm that owns its pixels is gone.</summary>
    public VideoTrackFrame? Frame => _frame?.Pixels is { } image ? new VideoTrackFrame(image, _frameTimestampMs) : null;

    /// <summary>Runs on the page's script thread after each new frame. A
    /// handler that keeps the pixels past its return must hold the image,
    /// which no later frame changes.</summary>
    public event Action<MediaStreamTrack, VideoTrackFrame>? FrameAdded;

    /// <summary>§4.3.1 <c>stop()</c>: ends the track without an <c>ended</c>
    /// event and stops its frames. Does nothing to an ended track.</summary>
    public void Stop()
    {
        if (ReadyState == MediaStreamTrackState.Ended)
        {
            return;
        }

        End();
        SourceStopped();
        SourceEnded?.Invoke();
    }

    /// <summary>§4.3.1.2 "track ended by the User Agent": the source can no
    /// longer give media. Ends the track and fires a trusted <c>ended</c>
    /// event. Does nothing to an ended track.</summary>
    private protected void EndBySource()
    {
        if (ReadyState == MediaStreamTrackState.Ended)
        {
            return;
        }

        End();
        SourceStopped();
        SourceEnded?.Invoke();
        DispatchEvent(new Event("ended") { IsTrusted = true });
    }

    /// <summary>The live tracks of <paramref name="document"/>, in the order
    /// they started, so a host can find the tracks whose media it consumes.</summary>
    public static IReadOnlyList<MediaStreamTrack> TracksOf(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return LiveTracks.TryGetValue(document, out var tracks) ? tracks.ToArray() : [];
    }

    /// <summary>
    /// HTML "unloading document cleanup steps" for media capture: stops every
    /// live track of <paramref name="document"/> without an <c>ended</c>
    /// event, so each source loses the tracks as users.
    /// </summary>
    public static void EndAll(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!LiveTracks.TryGetValue(document, out var tracks))
        {
            return;
        }

        foreach (var track in tracks.ToArray())
        {
            track.Stop();
        }
    }

    /// <summary>
    /// The paint of each live track of <paramref name="document"/>: each
    /// track adds a frame when its source has a new one. The host calls it
    /// once per rendering update, after the animation frame callbacks, at
    /// event loop time <paramref name="nowMs"/>.
    /// </summary>
    public static void PaintFrames(Document document, double nowMs)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!LiveTracks.TryGetValue(document, out var tracks) || tracks.Count == 0)
        {
            return;
        }

        foreach (var track in tracks.ToArray())
        {
            track.Paint(nowMs);
        }
    }

    /// <summary>True while a live capture needs rendering updates.</summary>
    public static bool IsCapturing(Document document) => LiveTracks.TryGetValue(document, out var tracks) && tracks.Count > 0;

    /// <summary>Runs once when the track ends.</summary>
    internal event Action? SourceEnded;

    /// <summary>§4.3.1 <c>clone()</c>: a new track of the same source with
    /// a new id and this track's <see cref="Enabled"/>, <see cref="Muted"/>
    /// and <see cref="ReadyState"/>.</summary>
    public MediaStreamTrack Clone()
    {
        var live = ReadyState == MediaStreamTrackState.Live;
        var clone = CloneFromSource(live);
        clone.Enabled = Enabled;
        clone.Constraints = Constraints;
        clone.Muted = Muted;
        if (!live)
        {
            clone.End();
        }
        else if (_frame?.Pixels is { } image)
        {
            clone.SetFrame(image, _frameTimestampMs);
        }

        return clone;
    }

    /// <summary>§9.3: a track that <c>getUserMedia</c> opens starts with the
    /// constraints of its kind.</summary>
    internal void StartWith(MediaTrackConstraints constraints) => Constraints = constraints;

    /// <summary>A new track of this track's source. A track that is not
    /// <paramref name="live"/> ends at once and never uses the source.</summary>
    private protected abstract MediaStreamTrack CloneFromSource(bool live);

    /// <summary>Detaches the track from its source after <see cref="Stop"/>.</summary>
    private protected abstract void SourceStopped();

    /// <summary>Adds a frame when the source has a new one to give.</summary>
    private protected abstract void Paint(double nowMs);

    private void End()
    {
        ReadyState = MediaStreamTrackState.Ended;
        _frame?.Release();
        _frame = null;
        if (_document is not null && LiveTracks.TryGetValue(_document, out var tracks))
        {
            tracks.Remove(this);
        }
    }

    /// <summary>Adds a frame of the source's pixels, or black pixels of the
    /// same size while the track is disabled. Drops the frame when the
    /// page's pixel budget has no room for it.</summary>
    private protected void AddFrame(DecodedImage image, double timestampMs)
    {
        if (!Enabled)
        {
            image = DecodedImage.FromBuffer(image.Width, image.Height, BlackPixels(image.Width, image.Height));
        }

        if (!SetFrame(image, timestampMs))
        {
            return;
        }

        FrameAdded?.Invoke(this, new VideoTrackFrame(image, timestampMs));
    }

    /// <summary>§4.3.1.1 "set a track's muted state": fires <c>mute</c> or
    /// <c>unmute</c> when the state changes.</summary>
    private protected void SetMuted(bool muted)
    {
        if (Muted == muted || ReadyState == MediaStreamTrackState.Ended)
        {
            return;
        }

        Muted = muted;
        DispatchEvent(new Event(muted ? "mute" : "unmute") { IsTrusted = true });
    }

    private bool SetFrame(DecodedImage image, double timestampMs)
    {
        var lease = _pixels.TryLease(image, (long)image.Width * image.Height * 4);
        if (lease is null)
        {
            return false;
        }

        _frame?.Release();
        _frame = lease;
        _frameTimestampMs = timestampMs;
        return true;
    }

    private static byte[] BlackPixels(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var alpha = 3; alpha < pixels.Length; alpha += 4)
        {
            pixels[alpha] = 255;
        }

        return pixels;
    }
}
