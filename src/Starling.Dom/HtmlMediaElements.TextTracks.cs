// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Dom.Media;

namespace Starling.Dom;

// HTML §4.8.11.11 timed text tracks: each media element's list of text tracks, and the "time marches on" steps
// that keep cue active flags in step with the current playback position.
public static partial class HtmlMediaElements
{
    private static readonly ConditionalWeakTable<Element, TextTrackList> TextTrackLists = [];

    /// <summary>HTML <c>media.textTracks</c>: the same list on every read.</summary>
    public static TextTrackList TextTracks(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return TextTrackLists.GetValue(element, static _ => new TextTrackList());
    }

    /// <summary>HTML <c>addTextTrack()</c>: adds a hidden, loaded track with no cues and queues
    /// <c>addtrack</c>.</summary>
    public static TextTrack AddTextTrack(Element element, TextTrackKind kind, string label, string language)
    {
        ArgumentNullException.ThrowIfNull(element);
        var track = new TextTrack(kind, label, language, TextTrackMode.Hidden) { MediaElement = element };
        var list = TextTracks(element);
        list.Add(track);
        QueueTrackTask(element, StateOf(element), () => list.DispatchEvent(new TrackEvent("addtrack", default, track) { IsTrusted = true }));
        return track;
    }

    /// <summary>The cues a <c>video</c> element renders (HTML §4.8.8): the active cues of its showing
    /// <c>subtitles</c> and <c>captions</c> tracks, in text track cue order. Empty for other elements.</summary>
    public static IReadOnlyList<VttCue> ShowingCues(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.LocalName != "video" || !IsMedia(element) || !TextTrackLists.TryGetValue(element, out var list))
        {
            return [];
        }

        List<VttCue>? cues = null;
        foreach (var track in list.Tracks)
        {
            if (track.Mode != TextTrackMode.Showing || track.Kind is not (TextTrackKind.Subtitles or TextTrackKind.Captions))
            {
                continue;
            }

            foreach (var cue in track.CuesInOrder)
            {
                if (cue.Active && cue is VttCue vtt)
                {
                    (cues ??= []).Add(vtt);
                }
            }
        }

        return cues ?? (IReadOnlyList<VttCue>)[];
    }

    // HTML "whenever a text track ... has its text track mode change value".
    internal static void TextTrackModeChanged(Element element)
    {
        var state = StateOf(element);
        if (!state.PendingTextTrackChange && TextTrackLists.TryGetValue(element, out var list))
        {
            state.PendingTextTrackChange = true;
            QueueTrackTask(element, state, () =>
            {
                state.PendingTextTrackChange = false;
                list.DispatchEvent(new Event("change") { IsTrusted = true });
            });
        }

        RunTimeMarchesOn(element, state);
    }

    // HTML "list of newly introduced cues": an added cue joins it, then "time marches on" runs.
    internal static void CueAdded(Element element, TextTrackCue cue)
    {
        var state = StateOf(element);
        state.NewlyIntroducedCues.Add(cue);
        RunTimeMarchesOn(element, state);
    }

    // A cue left its track, or a cue's start or end time changed.
    internal static void CuesChanged(Element element) => RunTimeMarchesOn(element, StateOf(element));

    private static void RunTimeMarchesOn(Element element, MediaState state)
    {
        if (!state.ShowPoster && HostOf(element) is { } host)
        {
            TimeMarchesOn(element, state, host, monotonic: false);
        }
    }

    // HTML "if the show poster flag is true, set the element's show poster flag to false and run the time
    // marches on steps".
    private static void ShowPosterOff(Element element, MediaState state, DocumentMedia host)
    {
        if (state.ShowPoster)
        {
            state.ShowPoster = false;
            TimeMarchesOn(element, state, host, monotonic: false);
        }
    }

    // HTML: the active flag is unset when the ready state returns to HAVE_NOTHING. No exit event fires.
    private static void DeactivateCues(Element element, MediaState state)
    {
        state.LastCueTime = null;
        state.NewlyIntroducedCues.Clear();
        if (!TextTrackLists.TryGetValue(element, out var list))
        {
            return;
        }

        foreach (var track in list.Tracks)
        {
            foreach (var cue in track.CuesInOrder)
            {
                cue.Active = false;
            }
        }
    }

    /// <summary>HTML §4.8.11.8 "time marches on". <paramref name="monotonic"/> is true when the position changed
    /// only through normal forward playback since the last run. The caller fires <c>timeupdate</c> (step 6).</summary>
    private static void TimeMarchesOn(Element element, MediaState state, DocumentMedia host, bool monotonic)
    {
        var now = state.Position;
        var lastTime = state.LastCueTime;
        state.LastCueTime = now;
        if (!TextTrackLists.TryGetValue(element, out var list))
        {
            return;
        }

        // Steps 1 to 5. Cues are listed in text track cue order: by track, then by order within the track.
        var current = new List<TextTrackCue>();
        var other = new List<TextTrackCue>();
        var missed = new List<TextTrackCue>();
        foreach (var track in list.Tracks)
        {
            if (track.Mode == TextTrackMode.Disabled)
            {
                continue;
            }

            foreach (var cue in track.CuesInOrder)
            {
                if (cue.StartTime <= now && cue.EndTime > now)
                {
                    current.Add(cue);
                    continue;
                }

                other.Add(cue);
                if (monotonic && lastTime is { } last && cue.StartTime >= last && cue.EndTime <= now
                    && !state.NewlyIntroducedCues.Contains(cue))
                {
                    missed.Add(cue);
                }
            }
        }

        state.NewlyIntroducedCues.Clear();

        // Step 7: a cue with pause-on-exit that normal playback leaves pauses the element.
        if (monotonic)
        {
            foreach (var cue in other)
            {
                if (cue.PauseOnExit && (cue.Active || missed.Contains(cue)))
                {
                    InternalPause(element, state, host);
                    break;
                }
            }
        }

        // Step 8: nothing changed.
        if (missed.Count == 0 && current.TrueForAll(static c => c.Active) && !other.Exists(static c => c.Active))
        {
            return;
        }

        // Steps 9 to 12.
        var events = new List<CueEvent>();
        foreach (var cue in missed)
        {
            events.Add(new CueEvent(cue, "enter", cue.StartTime, events.Count));
        }

        foreach (var cue in other)
        {
            if (cue.Active || missed.Contains(cue))
            {
                events.Add(new CueEvent(cue, "exit", Math.Max(cue.EndTime, cue.StartTime), events.Count));
            }
        }

        foreach (var cue in current)
        {
            if (!cue.Active)
            {
                events.Add(new CueEvent(cue, "enter", cue.StartTime, events.Count));
            }
        }

        // Step 13: by time, then text track cue order, then enter before exit.
        events.Sort((x, y) =>
        {
            var order = x.Time.CompareTo(y.Time);
            if (order != 0)
            {
                return order;
            }

            order = CompareCueOrder(list, x.Cue, y.Cue);
            if (order != 0)
            {
                return order;
            }

            order = (x.Type == "exit").CompareTo(y.Type == "exit");
            return order != 0 ? order : x.Sequence.CompareTo(y.Sequence);
        });

        // Step 14.
        foreach (var cueEvent in events)
        {
            var cue = cueEvent.Cue;
            var type = cueEvent.Type;
            QueueTrackTask(element, state, () => cue.DispatchEvent(new Event(type) { IsTrusted = true }));
        }

        // Steps 15 and 16: one cuechange per affected track, in list order.
        foreach (var track in list.Tracks)
        {
            if (events.Exists(e => e.Cue.Track == track))
            {
                QueueTrackTask(element, state, () =>
                {
                    track.DispatchEvent(new Event("cuechange") { IsTrusted = true });
                    track.TrackElement?.DispatchEvent(new Event("cuechange") { IsTrusted = true });
                });
            }
        }

        // Step 17.
        foreach (var cue in current)
        {
            cue.Active = true;
        }

        foreach (var cue in other)
        {
            cue.Active = false;
        }
    }

    private static int CompareCueOrder(TextTrackList list, TextTrackCue x, TextTrackCue y)
    {
        if (x.Track != y.Track)
        {
            var tracks = list.Tracks;
            return IndexOf(tracks, x.Track).CompareTo(IndexOf(tracks, y.Track));
        }

        return TextTrackCue.CompareInTrack(x, y);

        static int IndexOf(IReadOnlyList<TextTrack> tracks, TextTrack? track)
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i] == track)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private sealed record CueEvent(TextTrackCue Cue, string Type, double Time, int Sequence);
}
