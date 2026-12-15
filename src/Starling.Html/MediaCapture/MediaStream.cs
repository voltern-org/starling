// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Html.MediaCapture;

public sealed class MediaStreamTrackEvent(string type, MediaStreamTrack track, EventInit init) : Event(type, init)
{
    public MediaStreamTrack Track { get; } = track ?? throw new ArgumentNullException(nameof(track));
}

/// <summary>Media Capture and Streams §4.2 <c>MediaStream</c>: a set of
/// tracks in the order they were added.</summary>
public sealed class MediaStream : EventTarget
{
    private readonly List<MediaStreamTrack> _tracks = [];

    /// <summary>§4.2.1 constructor steps: a stream of
    /// <paramref name="tracks"/>, each once.</summary>
    public MediaStream(IEnumerable<MediaStreamTrack> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        Id = Guid.NewGuid().ToString();
        foreach (var track in tracks)
        {
            AddTrack(track);
        }
    }

    /// <summary>A UUID that identifies the stream.</summary>
    public string Id { get; }

    /// <summary>The tracks, in the order they were added.</summary>
    public IReadOnlyList<MediaStreamTrack> Tracks => _tracks;

    /// <summary>§4.2.4: true while any track is live.</summary>
    public bool Active => _tracks.Exists(static track => track.ReadyState == MediaStreamTrackState.Live);

    public MediaStreamTrack? GetTrackById(string trackId) => _tracks.Find(track => track.Id == trackId);

    /// <summary>§4.2.5 <c>addTrack()</c>: adds a track the stream does not
    /// hold, without an <c>addtrack</c> event.</summary>
    public void AddTrack(MediaStreamTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (!_tracks.Contains(track))
        {
            _tracks.Add(track);
            TracksChanged?.Invoke();
        }
    }

    /// <summary>§4.2.5 <c>removeTrack()</c>: removes the track, without a
    /// <c>removetrack</c> event.</summary>
    public void RemoveTrack(MediaStreamTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (_tracks.Remove(track))
        {
            TracksChanged?.Invoke();
        }
    }

    /// <summary>Runs after <see cref="AddTrack"/> or <see cref="RemoveTrack"/>
    /// changes the tracks.</summary>
    internal event Action? TracksChanged;

    /// <summary>§4.2.5 <c>clone()</c>: a new stream of clones of every track.</summary>
    public MediaStream Clone() => new(_tracks.Select(static track => track.Clone()).ToArray());
}
