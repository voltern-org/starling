// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.10.1 <c>VideoTrackList</c>: the video tracks of a media element, in resource order.
/// At most one track is selected.</summary>
public sealed class VideoTrackList : EventTarget
{
    private readonly List<VideoTrack> _tracks = [];
    private readonly Action<VideoTrackList> _selectionChanged;

    /// <summary>Creates an empty list. <paramref name="selectionChanged"/> runs when a track of the list is
    /// selected, or when the selected track is unselected.</summary>
    internal VideoTrackList(Action<VideoTrackList> selectionChanged)
    {
        _selectionChanged = selectionChanged;
    }

    public int Length => _tracks.Count;

    /// <summary>The index of the selected track, or -1 when no track is selected.</summary>
    public int SelectedIndex => _tracks.FindIndex(static track => track.Selected);

    /// <summary>The track the element takes its frames from, or null when no track is selected.</summary>
    public VideoTrack? SelectedTrack => _tracks.Find(static track => track.Selected);

    /// <summary>The track at <paramref name="index"/>, or null past the end.</summary>
    public VideoTrack? Item(int index) => (uint)index < (uint)_tracks.Count ? _tracks[index] : null;

    /// <summary>The first track whose identifier is <paramref name="videoTrackId"/>, or null.</summary>
    public VideoTrack? GetTrackById(string videoTrackId) => _tracks.Find(track => track.VideoTrackId == videoTrackId);

    internal IReadOnlyList<VideoTrack> Tracks => _tracks;

    /// <summary>Appends <paramref name="track"/>. A selected track unselects the track already selected, which
    /// queues <c>change</c>.</summary>
    internal void Add(VideoTrack track)
    {
        var previous = track.Selected ? SelectedTrack : null;
        _tracks.Add(track);
        track.List = this;
        if (previous is not null)
        {
            previous.Unselect();
            SelectionChanged();
        }
    }

    internal bool Remove(VideoTrack track)
    {
        if (!_tracks.Remove(track))
        {
            return false;
        }

        track.List = null;
        return true;
    }

    /// <summary>Empties the list without events, as HTML "forget the media element's media-resource-specific tracks".</summary>
    internal void Clear()
    {
        foreach (var track in _tracks)
        {
            track.List = null;
        }

        _tracks.Clear();
    }

    internal void SelectionChanged() => _selectionChanged(this);
}
