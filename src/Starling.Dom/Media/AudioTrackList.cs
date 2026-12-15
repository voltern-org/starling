// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.10.1 <c>AudioTrackList</c>: the audio tracks of a media element, in resource order.</summary>
public sealed class AudioTrackList : EventTarget
{
    private readonly List<AudioTrack> _tracks = [];
    private readonly Action<AudioTrackList> _enabledChanged;

    /// <summary>Creates an empty list. <paramref name="enabledChanged"/> runs when a track of the list is
    /// enabled or disabled.</summary>
    internal AudioTrackList(Action<AudioTrackList> enabledChanged)
    {
        _enabledChanged = enabledChanged;
    }

    public int Length => _tracks.Count;

    /// <summary>The track at <paramref name="index"/>, or null past the end.</summary>
    public AudioTrack? Item(int index) => (uint)index < (uint)_tracks.Count ? _tracks[index] : null;

    /// <summary>The first track whose identifier is <paramref name="audioTrackId"/>, or null.</summary>
    public AudioTrack? GetTrackById(string audioTrackId)
    {
        foreach (var track in _tracks)
        {
            if (track.AudioTrackId == audioTrackId)
            {
                return track;
            }
        }

        return null;
    }

    internal bool AnyEnabled
    {
        get
        {
            foreach (var track in _tracks)
            {
                if (track.Enabled)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal bool Contains(AudioTrack track) => _tracks.Contains(track);

    internal void Add(AudioTrack track)
    {
        _tracks.Add(track);
        track.Lists.Add(this);
    }

    internal bool Remove(AudioTrack track)
    {
        if (!_tracks.Remove(track))
        {
            return false;
        }

        track.Lists.Remove(this);
        return true;
    }

    /// <summary>Empties the list without events, as HTML "forget the media element's media-resource-specific tracks".</summary>
    internal void Clear()
    {
        foreach (var track in _tracks)
        {
            track.Lists.Remove(this);
        }

        _tracks.Clear();
    }

    internal IReadOnlyList<AudioTrack> Tracks => _tracks;

    internal void EnabledChanged() => _enabledChanged(this);
}
