// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;

namespace Starling.Html.MediaCapture;

/// <summary>Media Capture from DOM Elements §4.1
/// <c>CanvasCaptureMediaStreamTrack</c>: a video track of a canvas's paints.</summary>
public sealed class CanvasCaptureMediaStreamTrack : MediaStreamTrack
{
    private readonly PixelScope _pixels;
    private readonly double? _frameRequestRate;
    private bool _frameCaptureRequested = true;
    private double? _nextTimerMs;
    private ImageVersion? _capturedVersion;

    private CanvasCaptureMediaStreamTrack(Element canvas, double? frameRequestRate, PixelScope pixels)
        : base("video", "", canvas.OwnerDocument, pixels)
    {
        Canvas = canvas;
        _frameRequestRate = frameRequestRate;
        _pixels = pixels;
    }

    /// <summary>The canvas element the track captures.</summary>
    public Element Canvas { get; }

    /// <summary>The most frames per second, or null for a frame at every paint
    /// after a change.</summary>
    public double? FrameRequestRate => _frameRequestRate;

    /// <summary>The size of the canvas bitmap, and the frame rate when
    /// <c>captureStream</c> named one.</summary>
    public override MediaTrackSettings Settings
    {
        get
        {
            var (width, height) = CanvasRenderingContext2D.BitmapSizeOf(Canvas);
            return new MediaTrackSettings { Kind = "video", Width = width, Height = height, FrameRate = _frameRequestRate };
        }
    }

    /// <summary>
    /// §4 <c>captureStream()</c>: a stream with one live track of
    /// <paramref name="canvas"/>. <paramref name="frameRequestRate"/> is the
    /// most frames per second, or null for a frame at every paint after a
    /// change. Throws <c>NotSupportedError</c> for a negative rate and
    /// <c>SecurityError</c> for a canvas that is not origin-clean.
    /// </summary>
    public static MediaStream Capture(Element canvas, double? frameRequestRate, PixelScope pixels)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(pixels);
        if (frameRequestRate < 0)
        {
            throw DomException.Create("NotSupportedError", "captureStream: frameRequestRate is negative.");
        }

        if (!IsOriginClean(canvas))
        {
            throw DomException.Create("SecurityError", "captureStream: the canvas holds content from another origin.");
        }

        return new MediaStream([new CanvasCaptureMediaStreamTrack(canvas, frameRequestRate, pixels)]);
    }

    /// <summary>§4.1 <c>requestFrame()</c>: capture a frame at the next paint.</summary>
    public void RequestFrame() => _frameCaptureRequested = true;

    private protected override MediaStreamTrack CloneFromSource(bool live) => new CanvasCaptureMediaStreamTrack(Canvas, _frameRequestRate, _pixels);

    private protected override void SourceStopped()
    {
    }

    // §4: the steps for each time the canvas is painted.
    private protected override void Paint(double nowMs)
    {
        // A periodic timer of 1/frameRequestRate seconds sets the request.
        if (_frameRequestRate is > 0 and var rate)
        {
            var interval = 1000 / rate;
            _nextTimerMs ??= nowMs + interval;
            if (nowMs >= _nextTimerMs)
            {
                _frameCaptureRequested = true;
                _nextTimerMs = Math.Max(_nextTimerMs.Value + interval, nowMs);
            }
        }

        // A canvas that stops being origin-clean mutes the track and gives
        // no new frames while it stays so.
        SetMuted(!IsOriginClean(Canvas));
        // An unmute handler can draw on the canvas or stop this track.
        if (ReadyState == MediaStreamTrackState.Live && !Muted && _frameCaptureRequested && IsOriginClean(Canvas)
            && CanvasElements.Snapshot(Canvas) is { } image && image.Version != _capturedVersion)
        {
            _capturedVersion = image.Version;
            AddFrame(image, nowMs);
        }

        if (_frameRequestRate is not null)
        {
            _frameCaptureRequested = false;
        }
    }

    // Contexts other than the 2D context, such as WebGL, keep their own flag
    // outside this module and count as origin-clean here.
    private static bool IsOriginClean(Element canvas) =>
        CanvasElements.ContextOf(canvas) is not CanvasContext2D { OriginClean: false };
}
