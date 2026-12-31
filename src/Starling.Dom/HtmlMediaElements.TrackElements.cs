// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Media;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Dom;

/// <summary>A WebVTT file that a <c>track</c> element asks its host to fetch. The host passes the response body,
/// or null for a network error, to <see cref="HtmlMediaElements.FinishTrack"/>.</summary>
public sealed record TrackFetch(Element Track, StarlingUrl Url, ImageCorsMode Cors, int Generation);

// HTML §4.8.11.11.3 sourcing out-of-band text tracks: the text track of each track element, automatic track
// selection, and the track processing model.
public static partial class HtmlMediaElements
{
    public const ushort TrackNone = 0;
    public const ushort TrackLoading = 1;
    public const ushort TrackLoaded = 2;
    public const ushort TrackError = 3;

    private static readonly ConditionalWeakTable<Element, TrackElementState> TrackStates = [];

    private sealed class TrackElementState(TextTrack track)
    {
        public TextTrack Track { get; } = track;

        public ushort ReadyState { get; set; } = TrackNone;

        // Advances when the track URL changes or the element leaves its media element. Fetches of older runs do
        // nothing.
        public int Generation { get; set; }

        // The URL of the last run of the processing model, which waits until the URL changes.
        public string? LoadedSrc { get; set; }
    }

    /// <summary>HTML <c>track.track</c>: the element's text track, disabled until selected.</summary>
    public static TextTrack TrackOf(Element trackElement)
    {
        ArgumentNullException.ThrowIfNull(trackElement);
        return TrackStateOf(trackElement).Track;
    }

    /// <summary>HTML <c>track.readyState</c>: one of <see cref="TrackNone"/>, <see cref="TrackLoading"/>,
    /// <see cref="TrackLoaded"/> or <see cref="TrackError"/>.</summary>
    public static ushort TrackReadyState(Element trackElement)
    {
        ArgumentNullException.ThrowIfNull(trackElement);
        return TrackStateOf(trackElement).ReadyState;
    }

    /// <summary>Takes the next WebVTT fetch that a <c>track</c> element of <paramref name="document"/> asked
    /// for.</summary>
    public static bool TakeTrackFetch(Document document, out TrackFetch? fetch)
    {
        ArgumentNullException.ThrowIfNull(document);
        fetch = null;
        return Hosts.TryGetValue(document, out var host) && host.TrackFetches.TryDequeue(out fetch);
    }

    /// <summary>Ends a WebVTT fetch with the response <paramref name="body"/>, or null for a network error or a
    /// response the page cannot read. A file without the WebVTT signature fails to load.</summary>
    public static void FinishTrack(TrackFetch fetch, byte[]? body)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var element = fetch.Track;
        if (!TrackStates.TryGetValue(element, out var state) || state.Generation != fetch.Generation
            || element.ParentNode is not Element media || HostOf(media) is not { } host)
        {
            return;
        }

        if (body is null || WebVttParser.Parse(body) is not { } cues)
        {
            host.Tasks.Enqueue(new MediaTask(element, "error", () => state.ReadyState = TrackError));
            host.Signal?.Invoke();
            return;
        }

        foreach (var cue in cues)
        {
            state.Track.AddCue(cue);
        }

        host.Tasks.Enqueue(new MediaTask(element, "load", () => state.ReadyState = TrackLoaded));
        host.Signal?.Invoke();
    }

    private static bool IsTrackElement(Element element)
        => element.Namespace == Element.HtmlNamespace && element.LocalName == "track";

    private static TrackElementState TrackStateOf(Element element) => TrackStates.GetValue(element, static e =>
    {
        var track = new TextTrack(TrackKind(e), e.GetAttribute("label") ?? "", e.GetAttribute("srclang") ?? "", TextTrackMode.Disabled)
        {
            TrackElement = e,
            TextTrackId = e.GetAttributeNS(null, "id") ?? "",
        };
        return new TrackElementState(track);
    });

    // The kind attribute: missing is subtitles, an invalid value is metadata.
    private static TextTrackKind TrackKind(Element element) => element.GetAttribute("kind") switch
    {
        null => TextTrackKind.Subtitles,
        var kind when kind.Equals("subtitles", StringComparison.OrdinalIgnoreCase) => TextTrackKind.Subtitles,
        var kind when kind.Equals("captions", StringComparison.OrdinalIgnoreCase) => TextTrackKind.Captions,
        var kind when kind.Equals("descriptions", StringComparison.OrdinalIgnoreCase) => TextTrackKind.Descriptions,
        var kind when kind.Equals("chapters", StringComparison.OrdinalIgnoreCase) => TextTrackKind.Chapters,
        _ => TextTrackKind.Metadata,
    };

    // "When a track element's parent element changes and the new parent is a media element".
    private static void TrackInserted(Element media, Element trackElement)
    {
        // Without a host the element has no media element tasks. Attach adds the track later.
        if (HostOf(media) is null)
        {
            return;
        }

        var track = TrackStateOf(trackElement).Track;
        var list = TextTracks(media);
        if (list.Tracks.Contains(track))
        {
            return;
        }

        // Track element tracks come first, in tree order.
        var index = 0;
        for (var sibling = trackElement.PreviousSibling; sibling is not null; sibling = sibling.PreviousSibling)
        {
            if (sibling is Element other && IsTrackElement(other) && list.Tracks.Contains(TrackStateOf(other).Track))
            {
                index++;
            }
        }

        list.Insert(index, track);
        track.MediaElement = media;
        var state = StateOf(media);
        QueueTrackTask(media, state, () => list.DispatchEvent(new TrackEvent("addtrack", default, track) { IsTrusted = true }));
        if (!state.DidAutomaticTrackSelection)
        {
            QueueTrackTask(media, state, () => HonorTrackPreferences(media, state));
        }

        StartTrackProcessing(trackElement);
        foreach (var cue in track.CuesInOrder)
        {
            state.NewlyIntroducedCues.Add(cue);
        }

        RunTimeMarchesOn(media, state);
    }

    // "When a track element's parent element changes and the old parent was a media element".
    private static void TrackRemoved(Element media, Element trackElement)
    {
        var trackState = TrackStateOf(trackElement);
        var track = trackState.Track;
        if (!TextTrackLists.TryGetValue(media, out var list) || !list.Remove(track))
        {
            return;
        }

        trackState.Generation++;
        if (trackState.ReadyState == TrackLoading)
        {
            trackState.ReadyState = TrackNone;
        }

        track.MediaElement = null;
        foreach (var cue in track.CuesInOrder)
        {
            cue.Active = false;
        }

        var state = StateOf(media);
        QueueTrackTask(media, state, () => list.DispatchEvent(new TrackEvent("removetrack", default, track) { IsTrusted = true }));
        RunTimeMarchesOn(media, state);
    }

    // The track attribute change steps.
    private static void TrackAttributeChanged(Element trackElement, string name)
    {
        var state = TrackStateOf(trackElement);
        var track = state.Track;
        switch (name)
        {
            case "kind":
                track.Kind = TrackKind(trackElement);
                return;
            case "label":
                track.Label = trackElement.GetAttribute("label") ?? "";
                return;
            case "srclang":
                track.Language = trackElement.GetAttribute("srclang") ?? "";
                return;
            case "id":
                track.TextTrackId = trackElement.GetAttributeNS(null, "id") ?? "";
                return;
            case "src":
                state.Generation++;
                track.ClearCues();
                StartTrackProcessing(trackElement);
                return;
        }
    }

    internal static void TrackModeChanged(Element trackElement) => StartTrackProcessing(trackElement);

    // HTML "honor user preferences for automatic text track selection". Without user preferences, a track
    // element with the default attribute is selected.
    private static void HonorTrackPreferences(Element media, MediaState state)
    {
        if (state.DidAutomaticTrackSelection || !TextTrackLists.TryGetValue(media, out var list))
        {
            return;
        }

        state.DidAutomaticTrackSelection = true;
        SelectDefaultTrack(list, TextTrackKind.Subtitles, TextTrackKind.Captions);
        SelectDefaultTrack(list, TextTrackKind.Descriptions, TextTrackKind.Descriptions);
        foreach (var track in list.Tracks.ToArray())
        {
            if (track.Kind is TextTrackKind.Chapters or TextTrackKind.Metadata && track.Mode == TextTrackMode.Disabled
                && track.TrackElement?.HasAttribute("default") == true)
            {
                track.Mode = TextTrackMode.Hidden;
            }
        }
    }

    // HTML "perform automatic text track selection" for the given kinds.
    private static void SelectDefaultTrack(TextTrackList list, TextTrackKind first, TextTrackKind second)
    {
        TextTrack? candidate = null;
        foreach (var track in list.Tracks)
        {
            if (track.Kind != first && track.Kind != second)
            {
                continue;
            }

            if (track.Mode == TextTrackMode.Showing)
            {
                return;
            }

            if (candidate is null && track.Mode == TextTrackMode.Disabled && track.TrackElement?.HasAttribute("default") == true)
            {
                candidate = track;
            }
        }

        if (candidate is not null)
        {
            candidate.Mode = TextTrackMode.Showing;
        }
    }

    // HTML "start the track processing model", up to the fetch. A run waits until the track URL changes.
    private static void StartTrackProcessing(Element trackElement)
    {
        var state = TrackStateOf(trackElement);
        if (state.Track.Mode == TextTrackMode.Disabled || trackElement.ParentNode is not Element media || !IsMedia(media)
            || HostOf(media) is not { } host)
        {
            return;
        }

        var src = trackElement.GetAttribute("src") ?? "";
        if (state.LoadedSrc == src && state.ReadyState != TrackNone)
        {
            return;
        }

        state.LoadedSrc = src;
        state.ReadyState = TrackLoading;
        var url = src.Length == 0 ? null : trackElement.OwnerDocument?.ResolveUrl(src.Trim());
        if (url is null)
        {
            var generation = state.Generation;
            host.Tasks.Enqueue(new MediaTask(trackElement, "error", () =>
            {
                if (state.Generation == generation)
                {
                    state.ReadyState = TrackError;
                }
            }));
            host.Signal?.Invoke();
            return;
        }

        host.TrackFetches.Enqueue(new TrackFetch(trackElement, url, HtmlImageElements.CorsMode(media), state.Generation));
        host.Signal?.Invoke();
    }
}
