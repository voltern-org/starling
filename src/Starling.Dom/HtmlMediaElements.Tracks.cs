// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Dom.Media;

namespace Starling.Dom;

// HTML §4.8.11.10 media resources with multiple media tracks: the audio track list of each media element.
public static partial class HtmlMediaElements
{
    private static readonly ConditionalWeakTable<Element, AudioTrackList> AudioTrackLists = [];

    /// <summary>HTML <c>media.audioTracks</c>: the same list on every read.</summary>
    public static AudioTrackList AudioTracks(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return AudioTrackLists.GetValue(element, static e => new AudioTrackList(_ => AudioTrackToggled(e)));
    }

    // "If the media resource is found to have an audio track": the resource has one track, which is enabled
    // when no other track is.
    private static void AddResourceTracks(Element element, MediaState state, MediaResource media)
    {
        if (media is MediaStreamResource stream)
        {
            SyncStreamAudioTracks(element, state, stream.Provider);
            return;
        }

        if (!media.HasAudioTrack)
        {
            return;
        }

        AddAudioTrack(element, new AudioTrack("", "main", "") { Enabled = !AudioTracks(element).AnyEnabled });
    }

    internal static void AddAudioTrack(Element element, AudioTrack track)
    {
        var list = AudioTracks(element);
        list.Add(track);
        QueueTrackTask(element, StateOf(element), () => list.DispatchEvent(new TrackEvent("addtrack", default, track) { IsTrusted = true }));
    }

    internal static void RemoveAudioTrack(Element element, AudioTrack track)
    {
        if (!AudioTrackLists.TryGetValue(element, out var list) || !list.Remove(track))
        {
            return;
        }

        var state = StateOf(element);
        QueueTrackTask(element, state, () => list.DispatchEvent(new TrackEvent("removetrack", default, track) { IsTrusted = true }));
        if (track.Enabled)
        {
            QueueTrackTask(element, state, () => list.DispatchEvent(new Event("change") { IsTrusted = true }));
        }

        if (HostOf(element) is { } host)
        {
            PublishVoices(host);
        }
    }

    // MediaStream appends new tracks and preserves the relative order of the remaining tracks.
    private static void SyncStreamAudioTracks(Element element, MediaState state, IMediaStreamProvider provider)
    {
        var list = AudioTracks(element);
        var index = 0;
        while (list.Item(index) is { } existing)
        {
            if (index < provider.AudioTrackCount && provider.AudioTrackAt(index).TrackId == existing.AudioTrackId)
            {
                index++;
                continue;
            }

            list.Remove(existing);
            QueueTrackTask(element, state, () => list.DispatchEvent(new TrackEvent("removetrack", default, existing) { IsTrusted = true }));
        }

        for (; index < provider.AudioTrackCount; index++)
        {
            var (id, label, _) = provider.AudioTrackAt(index);
            AddAudioTrack(element, new AudioTrack(id, "main", label) { Enabled = true });
        }
    }

    // "Forget the media element's media-resource-specific tracks": no events fire.
    private static void ForgetTracks(Element element)
    {
        if (AudioTrackLists.TryGetValue(element, out var list))
        {
            list.Clear();
        }
    }

    // Output follows the enabled tracks at once. The change event is a media element task.
    private static void AudioTrackToggled(Element element)
    {
        if (HostOf(element) is not { } host || !AudioTrackLists.TryGetValue(element, out var list))
        {
            return;
        }

        PublishVoices(host);
        QueueTrackTask(element, StateOf(element), () => list.DispatchEvent(new Event("change") { IsTrusted = true }));
    }

    // A media element task. The load algorithm keeps queued steps, so a step of an earlier load does nothing.
    private static void QueueTrackTask(Element element, MediaState state, Action fire)
    {
        if (HostOf(element) is not { } host)
        {
            return;
        }

        var generation = state.Generation;
        host.Tasks.Enqueue(new MediaTask(element, null, () =>
        {
            if (state.Generation == generation)
            {
                fire();
            }
        }));
        host.Signal?.Invoke();
    }

    // HTML: a media element whose resource has audio tracks plays only the enabled ones.
    private static bool PlaysAudio(Element element)
        => !AudioTrackLists.TryGetValue(element, out var list) || list.Length == 0 || list.AnyEnabled;
}
