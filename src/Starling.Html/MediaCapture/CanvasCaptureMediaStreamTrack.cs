// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;

namespace Starling.Html.MediaCapture;

/// <summary>Media Capture from DOM Elements §4.1
/// <c>CanvasCaptureMediaStreamTrack</c>: a video track of a canvas's paints.</summary>
public sealed class CanvasCaptureMediaStreamTrack : MediaStreamTrack
{
    private static readonly ConditionalWeakTable<Document, List<CanvasCaptureMediaStreamTrack>> Captures = [];

    private readonly PixelScope _pixels;
    private readonly Document? _captureDocument;
    private readonly double? _frameRequestRate;
    private bool _frameCaptureRequested = true;
    private double? _nextTimerMs;
    private ImageVersion? _capturedVersion;

    private CanvasCaptureMediaStreamTrack(Element canvas, double? frameRequestRate, PixelScope pixels)
        : base("video", pixels)
    {
        Canvas = canvas;
        // Adoption can change OwnerDocument before the track stops.
        _captureDocument = canvas.OwnerDocument;
        _frameRequestRate = frameRequestRate;
        _pixels = pixels;
    }

    /// <summary>The canvas element the track captures.</summary>
    public Element Canvas { get; }

    /// <summary>The most frames per second, or null for a frame at every paint
    /// after a change.</summary>
    public double? FrameRequestRate => _frameRequestRate;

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

        return new MediaStream([Start(canvas, frameRequestRate, pixels)]);
    }

    /// <summary>
    /// Runs the §4 steps for each time the canvas is painted, for every live
    /// capture of a canvas of <paramref name="document"/>. The host calls it
    /// once per rendering update, after the animation frame callbacks, at
    /// event loop time <paramref name="nowMs"/>.
    /// </summary>
    public static void CaptureFrames(Document document, double nowMs)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!Captures.TryGetValue(document, out var tracks) || tracks.Count == 0)
        {
            return;
        }

        foreach (var track in tracks.ToArray())
        {
            track.Paint(nowMs);
        }
    }

    /// <summary>True when the document has a live canvas capture, so the host
    /// must keep running rendering updates.</summary>
    public static bool IsCapturing(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Captures.TryGetValue(document, out var tracks) && tracks.Count > 0;
    }

    /// <summary>§4.1 <c>requestFrame()</c>: capture a frame at the next paint.</summary>
    public void RequestFrame() => _frameCaptureRequested = true;

    private protected override MediaStreamTrack CloneFromSource() => Start(Canvas, _frameRequestRate, _pixels);

    private protected override void SourceStopped()
    {
        if (_captureDocument is { } document && Captures.TryGetValue(document, out var tracks))
        {
            tracks.Remove(this);
        }
    }

    private static CanvasCaptureMediaStreamTrack Start(Element canvas, double? frameRequestRate, PixelScope pixels)
    {
        var track = new CanvasCaptureMediaStreamTrack(canvas, frameRequestRate, pixels);
        if (track._captureDocument is { } document)
        {
            Captures.GetValue(document, static _ => []).Add(track);
        }

        return track;
    }

    private void Paint(double nowMs)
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
