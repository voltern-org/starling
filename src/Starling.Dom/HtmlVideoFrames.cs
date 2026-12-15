// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;

namespace Starling.Dom;

/// <summary>
/// What a <c>&lt;video&gt;</c> element shows (WHATWG HTML §4.8.9), and a per-document version that advances when
/// it changes, so a host can tell when a frame is stale.
/// </summary>
public static class HtmlVideoFrames
{
    private static readonly ConditionalWeakTable<Document, DocumentFrames> Documents = [];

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
        return Shown(video) is { } shown && shown.Track.FrameAt(HtmlMediaElements.CurrentTime(video)) is { } frame
            ? new CanvasImage(frame, shown.Track.CorsSameOrigin)
            : null;
    }

    /// <summary>Advances whenever a <c>&lt;video&gt;</c> element of the document changes between its poster and
    /// its frames, or to another frame.</summary>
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

    private sealed record ShownFrame(Common.Media.DecodedVideo Track, bool Poster, int FrameIndex);

    private sealed class DocumentFrames
    {
        public ConditionalWeakTable<Element, StrongBox<ShownFrame?>> Shown { get; } = [];

        public int Version { get; set; }
    }
}
