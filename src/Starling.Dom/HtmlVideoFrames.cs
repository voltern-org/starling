// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;

namespace Starling.Dom;

/// <summary>A live source of video frames, such as the <c>MediaStream</c> a <c>&lt;video&gt;</c> element's
/// <c>srcObject</c> holds.</summary>
public interface IVideoFrameSource
{
    /// <summary>The newest frame, or null while there is none. The caller must not dispose the result.</summary>
    DecodedImage? CurrentFrame();
}

/// <summary>The video frame an element most recently presented (WICG <c>requestVideoFrameCallback</c>
/// <c>VideoFrameCallbackMetadata</c>).</summary>
/// <param name="PresentedFrames">How many frames the element has presented, counting this one.</param>
/// <param name="PresentationTimeMs">The frame clock time of the rendering step that first presented this frame.</param>
/// <param name="MediaTime">The frame's start time on the media timeline, in seconds. The position for a stream.</param>
/// <param name="Width">The frame width in media pixels.</param>
/// <param name="Height">The frame height in media pixels.</param>
public sealed record VideoFramePresentation(uint PresentedFrames, double PresentationTimeMs, double MediaTime, int Width, int Height);

/// <summary>
/// What a <c>&lt;video&gt;</c> element shows (WHATWG HTML §4.8.9), and a per-document version that advances when
/// it changes, so a host can tell when a frame is stale.
/// </summary>
public static class HtmlVideoFrames
{
    private static readonly ConditionalWeakTable<Document, DocumentFrames> Documents = [];
    private static readonly ConditionalWeakTable<Element, IVideoFrameSource> Streams = [];
    private static readonly ConditionalWeakTable<Element, Presentation> Presentations = [];

    /// <summary>
    /// Records, for each <c>&lt;video&gt;</c> element of the document, whether the frame it presents in the rendering
    /// step at <paramref name="nowMs"/> differs from the last one it presented: the frame at the current position, or
    /// the stream's newest frame. Each new frame counts once.
    /// </summary>
    public static void PresentFrames(Document document, double nowMs)
    {
        ArgumentNullException.ThrowIfNull(document);
        foreach (var video in document.ElementsByTagName("video"))
        {
            if (CanvasImageOf(video)?.Image is not DecodedImage frame)
            {
                continue;
            }

            var presentation = Presentations.GetValue(video, static _ => new Presentation());
            if (ReferenceEquals(presentation.Frame, frame))
            {
                continue;
            }

            var position = HtmlMediaElements.CurrentTime(video);
            var mediaTime = !Streams.TryGetValue(video, out _) && HtmlMediaElements.MediaOf(video)?.Video is { } track
                ? track.FrameIndexAt(position) * track.FrameDuration
                : position;
            presentation.Frame = frame;
            presentation.Last = new VideoFramePresentation((presentation.Last?.PresentedFrames ?? 0) + 1, nowMs, mediaTime,
                frame.IntrinsicWidth, frame.IntrinsicHeight);
        }
    }

    /// <summary>The frame <paramref name="video"/> most recently presented, or null before its first.</summary>
    public static VideoFramePresentation? LastPresentation(Element video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return Presentations.TryGetValue(video, out var presentation) ? presentation.Last : null;
    }

    // A bound source's frame shows instead of the poster and the resource's frames.
    internal static void BindStream(Element video, IVideoFrameSource? source)
    {
        ArgumentNullException.ThrowIfNull(video);
        Streams.Remove(video);
        if (source is not null)
        {
            Streams.Add(video, source);
        }

        NoteStreamFrame(video);
    }

    internal static void NoteStreamFrame(Element video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (video.OwnerDocument is { } document)
        {
            Documents.GetValue(document, static _ => new DocumentFrames()).Version++;
        }
    }

    /// <summary>
    /// The video frame the element shows, or null when it shows its poster or nothing. Without video data it shows
    /// nothing or the poster. Paused at the start with the show poster flag set, it shows the poster when it has one
    /// and the first frame otherwise. Otherwise it shows the frame at the current playback position.
    /// </summary>
    /// <param name="video">The element.</param>
    /// <param name="hasPoster">Whether the element's poster image is available.</param>
    public static DecodedImage? CurrentFrame(Element video, bool hasPoster)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (Streams.TryGetValue(video, out var stream))
        {
            return stream.CurrentFrame();
        }

        if (Shown(video) is not { } shown || (hasPoster && shown.Poster))
        {
            return null;
        }

        return HtmlMediaElements.MediaOf(video)?.Video?.FrameAt(HtmlMediaElements.CurrentTime(video));
    }

    /// <summary>
    /// The frame at the current playback position as a canvas image source (HTML §4.12.5.1.15), whatever the
    /// poster shows. Null while the element has no current data or no video track, so nothing draws.
    /// </summary>
    public static CanvasImage? CanvasImageOf(Element video)
    {
        ArgumentNullException.ThrowIfNull(video);

        // HTML canvas captureStream refuses a canvas that is not origin-clean, and capture devices are local, so
        // stream frames are origin-clean.
        if (Streams.TryGetValue(video, out var stream))
        {
            return stream.CurrentFrame() is { } live ? new CanvasImage(live, OriginClean: true) : null;
        }

        return Shown(video) is { } shown && shown.Track.FrameAt(HtmlMediaElements.CurrentTime(video)) is { } frame
            ? new CanvasImage(frame, shown.Track.CorsSameOrigin)
            : null;
    }

    /// <summary>Advances whenever a <c>&lt;video&gt;</c> element of the document changes between its poster and
    /// its frames, to another frame, or to other rendered cues.</summary>
    public static int ContentVersion(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var frames = Documents.GetValue(document, static _ => new DocumentFrames());
        foreach (var video in document.ElementsByTagName("video"))
        {
            var shown = Shown(video);
            if (frames.Shown.TryGetValue(video, out var last))
            {
                if (last.Value != shown)
                {
                    last.Value = shown;
                    frames.Version++;
                }
            }
            else if (shown is not null)
            {
                frames.Shown.Add(video, new StrongBox<ShownFrame?>(shown));
                frames.Version++;
            }

            var cues = CueHash(video);
            var lastCues = frames.Cues.GetValue(video, static _ => new StrongBox<int>(0));
            if (lastCues.Value != cues)
            {
                lastCues.Value = cues;
                frames.Version++;
            }
        }

        return frames.Version;
    }

    private static ShownFrame? Shown(Element video)
    {
        if (video.Namespace != Element.HtmlNamespace
            || HtmlMediaElements.ReadyState(video) < HtmlMediaElements.HaveCurrentData
            || HtmlMediaElements.MediaOf(video)?.Video is not { } track)
        {
            return null;
        }

        return new ShownFrame(track, HtmlMediaElements.ShowPoster(video),
            track.FrameIndexAt(HtmlMediaElements.CurrentTime(video)));
    }

    // The rendered cues and what changes their drawing. Zero without cues.
    private static int CueHash(Element video)
    {
        var cues = HtmlMediaElements.ShowingCues(video);
        if (cues.Count == 0)
        {
            return 0;
        }

        var hash = new HashCode();
        foreach (var cue in cues)
        {
            hash.Add(cue);
            hash.Add(cue.Text);
            // Auto hashes as NaN: a null double? and 0 hash alike.
            hash.Add(cue.Line ?? double.NaN);
            hash.Add(cue.SnapToLines);
            hash.Add(cue.Position ?? double.NaN);
            hash.Add(cue.Size);
            hash.Add(cue.Align);
        }

        return hash.ToHashCode();
    }

    private sealed record ShownFrame(Common.Media.DecodedVideo Track, bool Poster, int FrameIndex);

    private sealed class Presentation
    {
        public DecodedImage? Frame { get; set; }

        public VideoFramePresentation? Last { get; set; }
    }

    private sealed class DocumentFrames
    {
        public ConditionalWeakTable<Element, StrongBox<ShownFrame?>> Shown { get; } = [];

        public ConditionalWeakTable<Element, StrongBox<int>> Cues { get; } = [];

        public int Version { get; set; }
    }
}
