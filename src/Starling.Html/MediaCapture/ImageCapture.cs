// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;

namespace Starling.Html.MediaCapture;

/// <summary>MediaStream Image Capture §3 <c>ImageCapture</c>: still frames of
/// a video track.</summary>
public sealed class ImageCapture
{
    /// <summary>§3.2 constructor: throws <c>NotSupportedError</c> for a track
    /// that is not video.</summary>
    public ImageCapture(MediaStreamTrack videoTrack)
    {
        ArgumentNullException.ThrowIfNull(videoTrack);
        if (videoTrack.Kind != "video")
        {
            throw DomException.Create("NotSupportedError", "ImageCapture: the track is not a video track.");
        }

        Track = videoTrack;
    }

    public MediaStreamTrack Track { get; }

    /// <summary>
    /// §3.2 <c>grabFrame()</c>: gives <paramref name="resolve"/> a bitmap of
    /// the track's newest frame, at once when it has one, otherwise at its next
    /// frame. Throws <c>InvalidStateError</c> for an ended track. Gives
    /// <paramref name="reject"/> <c>UnknownError</c> when the track ends first or
    /// the page has no room for the bitmap.
    /// </summary>
    public void GrabFrame(PixelScope pixels, Action<ImageBitmap> resolve, Action<DomException> reject)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(reject);
        if (Track.ReadyState != MediaStreamTrackState.Live)
        {
            throw DomException.Create("InvalidStateError", "grabFrame: the track has ended.");
        }

        if (Track.Frame is { } frame)
        {
            Deliver(frame.Image);
            return;
        }

        void OnFrame(MediaStreamTrack track, VideoTrackFrame added)
        {
            Unsubscribe();
            Deliver(added.Image);
        }

        void OnEnded()
        {
            Unsubscribe();
            reject(DomException.Create("UnknownError", "grabFrame: the track ended before its next frame."));
        }

        void Unsubscribe()
        {
            Track.FrameAdded -= OnFrame;
            Track.SourceEnded -= OnEnded;
        }

        Track.FrameAdded += OnFrame;
        Track.SourceEnded += OnEnded;

        void Deliver(DecodedImage image)
        {
            // Track frames are captured only while their source is origin-clean.
            if (pixels.TryLease(image, ImageBitmap.BytesOf(image)) is { } lease)
            {
                resolve(ImageBitmap.Wrap(lease, originClean: true));
            }
            else
            {
                reject(DomException.Create("UnknownError", "grabFrame: the page has no room for the frame."));
            }
        }
    }
}
