// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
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
    private readonly PixelScope _pixels;
    private PixelLease<DecodedImage>? _frame;
    private double _frameTimestampMs;

    private protected MediaStreamTrack(string kind, PixelScope pixels)
    {
        Kind = kind;
        _pixels = pixels;
        Id = Guid.NewGuid().ToString();
    }

    /// <summary><c>"audio"</c> or <c>"video"</c>.</summary>
    public string Kind { get; }

    /// <summary>A UUID that identifies the track.</summary>
    public string Id { get; }

    /// <summary>The source's label. Empty for a source without a device.</summary>
    public string Label => "";

    /// <summary>§4.3.1.1: a disabled video track carries black frames.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>§4.3.1.1: true while the source gives the track no media.</summary>
    public bool Muted { get; private set; }

    public MediaStreamTrackState ReadyState { get; private set; }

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

        ReadyState = MediaStreamTrackState.Ended;
        _frame?.Release();
        _frame = null;
        SourceStopped();
        SourceEnded?.Invoke();
    }

    /// <summary>Runs once when the track ends.</summary>
    internal event Action? SourceEnded;

    /// <summary>§4.3.1 <c>clone()</c>: a new track of the same source with
    /// a new id and this track's <see cref="Enabled"/>, <see cref="Muted"/>
    /// and <see cref="ReadyState"/>.</summary>
    public MediaStreamTrack Clone()
    {
        var clone = CloneFromSource();
        clone.Enabled = Enabled;
        clone.Muted = Muted;
        if (ReadyState == MediaStreamTrackState.Ended)
        {
            clone.Stop();
        }
        else if (_frame?.Pixels is { } image)
        {
            clone.SetFrame(image, _frameTimestampMs);
        }

        return clone;
    }

    /// <summary>A new live track of this track's source.</summary>
    private protected abstract MediaStreamTrack CloneFromSource();

    /// <summary>Detaches the track from its source after <see cref="Stop"/>.</summary>
    private protected abstract void SourceStopped();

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
