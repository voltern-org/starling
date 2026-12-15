// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Media;
using Starling.Dom.Media;

namespace Starling.Dom;

public static partial class HtmlMediaElements
{
    private static readonly ConditionalWeakTable<Document, List<MediaElementAudioCapture>> Captures = [];

    /// <summary>
    /// Starts pushing the decoded audio that <paramref name="element"/> plays into <paramref name="target"/>, for the
    /// audio track of <c>captureStream()</c> (W3C Media Capture from DOM Elements). Page thread.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="element"/> is not an <c>audio</c> or <c>video</c>
    /// element.</exception>
    public static MediaElementAudioCapture CaptureAudio(Element element, AudioCaptureSource target)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(target);
        if (!IsMedia(element))
        {
            throw new ArgumentException("Only audio and video elements capture audio.", nameof(element));
        }

        var document = element.OwnerDocument ?? throw new ArgumentException("The element has no document.", nameof(element));
        var captures = Captures.GetValue(document, static _ => []);
        MediaElementAudioCapture? capture = null;
        capture = new MediaElementAudioCapture(element, target, () => captures.Remove(capture!));
        captures.Add(capture);
        return capture;
    }

    // Advance: the element played media time `from` to `to` in this frame.
    private static void CapturePlayed(List<MediaElementAudioCapture>? captures, Element element, double from, double to)
    {
        if (captures is null)
        {
            return;
        }

        foreach (var capture in captures)
        {
            if (ReferenceEquals(capture.Element, element))
            {
                capture.Played = (from, to);
            }
        }
    }

    // Advance: pushes each capture's frames up to `nowMs`. Audio plays only when the element played forward in this
    // frame, the resource is CORS-same-origin and an audio track is enabled.
    private static void PumpCaptures(List<MediaElementAudioCapture>? captures, double nowMs)
    {
        if (captures is null)
        {
            return;
        }

        foreach (var capture in captures)
        {
            var played = capture.Played;
            capture.Played = null;
            IReadOnlyList<AudioSpan>? spans = null;
            if (played is { } interval && interval.To > interval.From && States.TryGetValue(capture.Element, out var state)
                && state.Media is { CorsSameOrigin: true } media && PlaysAudio(capture.Element))
            {
                spans = media.AudioSpans;
            }

            capture.Push(nowMs, spans, played ?? default);
        }
    }
}
