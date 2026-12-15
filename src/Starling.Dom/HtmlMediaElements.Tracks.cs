// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Dom.Events;
using Starling.Dom.Media;

namespace Starling.Dom;

// HTML §4.8.11.10 media resources with multiple media tracks: the audio and video track lists of each media element.
public static partial class HtmlMediaElements
{
    private static readonly ConditionalWeakTable<Element, AudioTrackList> AudioTrackLists = [];
    private static readonly ConditionalWeakTable<Element, VideoTrackList> VideoTrackLists = [];

    /// <summary>HTML <c>media.audioTracks</c>: the same list on every read.</summary>
    public static AudioTrackList AudioTracks(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return AudioTrackLists.GetValue(element, static e => new AudioTrackList(_ => AudioTrackToggled(e)));
    }

    /// <summary>HTML <c>media.videoTracks</c>: the same list on every read. The selected track is the one the
    /// element presents.</summary>
    public static VideoTrackList VideoTracks(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return VideoTrackLists.GetValue(element, static e => new VideoTrackList(_ => VideoTrackToggled(e)));
    }

    // "If the media resource is found to have an audio track" or "a video track": the resource has one track of
    // each kind, which is enabled or selected when no other track is.
    private static void AddResourceTracks(Element element, MediaState state, MediaResource media)
    {
        if (media is MediaStreamResource stream)
        {
            SyncStreamAudioTracks(element, state, stream.Provider);
            SyncStreamVideoTracks(element, state, stream.Provider);
            return;
        }

        if (media.HasAudioTrack)
        {
            AddAudioTrack(element, new AudioTrack("", "main", "") { Enabled = !AudioTracks(element).AnyEnabled });
        }

        if (media.Video is not null)
        {
            AddVideoTrack(element, new VideoTrack("", "main", "") { Selected = VideoTracks(element).SelectedIndex < 0 });
        }
    }

    private static void AddVideoTrack(Element element, VideoTrack track)
    {
        var list = VideoTracks(element);
        list.Add(track);
        QueueTrackTask(element, StateOf(element), () => list.DispatchEvent(new TrackEvent("addtrack", default, track) { IsTrusted = true }));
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

    // Media Capture §6: a VideoTrack takes the id and label of its MediaStreamTrack. A new track is selected when
    // no track is, as HTML selects a resource's first video track.
    private static void SyncStreamVideoTracks(Element element, MediaState state, IMediaStreamProvider provider)
    {
        var list = VideoTracks(element);
        var index = 0;
        while (list.Item(index) is { } existing)
        {
            if (index < provider.VideoTrackCount && provider.VideoTrackAt(index).TrackId == existing.VideoTrackId)
            {
                index++;
                continue;
            }

            list.Remove(existing);
            QueueTrackTask(element, state, () => list.DispatchEvent(new TrackEvent("removetrack", default, existing) { IsTrusted = true }));
            if (existing.Selected)
            {
                QueueTrackTask(element, state, () => list.DispatchEvent(new Event("change") { IsTrusted = true }));
            }
        }

        for (; index < provider.VideoTrackCount; index++)
        {
            var (id, label, _) = provider.VideoTrackAt(index);
            AddVideoTrack(element, new VideoTrack(id, "main", label) { Selected = list.SelectedIndex < 0 });
        }
    }

    // "Forget the media element's media-resource-specific tracks": no events fire.
    private static void ForgetTracks(Element element)
    {
        if (AudioTrackLists.TryGetValue(element, out var list))
        {
            list.Clear();
        }

        if (VideoTrackLists.TryGetValue(element, out var videos))
        {
            videos.Clear();
        }
    }

    /// <summary>The newest frame of the stream track that <paramref name="element"/>'s selected video track
    /// stands for, or null when no track is selected or that track has no frame.</summary>
    internal static DecodedImage? SelectedStreamFrame(Element element, IMediaStreamProvider provider)
    {
        if (!VideoTrackLists.TryGetValue(element, out var list) || list.SelectedTrack is not { } selected)
        {
            return null;
        }

        for (var i = 0; i < provider.VideoTrackCount; i++)
        {
            var (id, _, frame) = provider.VideoTrackAt(i);
            if (id == selected.VideoTrackId)
            {
                return frame;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="element"/> has a selected video track, so it presents frames.</summary>
    internal static bool HasSelectedVideoTrack(Element element)
        => VideoTrackLists.TryGetValue(element, out var list) && list.SelectedIndex >= 0;

    // The frame changes at once. HTML queues change before any resize, which a stream's new natural size fires.
    private static void VideoTrackToggled(Element element)
    {
        if (!VideoTrackLists.TryGetValue(element, out var list))
        {
            return;
        }

        HtmlVideoFrames.NoteStreamFrame(element);
        QueueTrackTask(element, StateOf(element), () => list.DispatchEvent(new Event("change") { IsTrusted = true }));
        if (StateIfAny(element) is { Media: MediaStreamResource })
        {
            NoteStreamChanged(element);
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
