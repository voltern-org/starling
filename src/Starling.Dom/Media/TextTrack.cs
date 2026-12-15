// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML <c>TextTrackKind</c>.</summary>
public enum TextTrackKind
{
    Unknown = 0,
    Subtitles,
    Captions,
    Descriptions,
    Chapters,
    Metadata,
}

/// <summary>HTML <c>TextTrackMode</c>.</summary>
public enum TextTrackMode
{
    Unknown = 0,
    Disabled,
    Hidden,
    Showing,
}

/// <summary>HTML §4.8.11.11.5 <c>TextTrack</c>: a timed text track and its list of cues.</summary>
public sealed class TextTrack : EventTarget
{
    private static long s_nextCueOrder;

    private readonly List<TextTrackCue> _cues = [];
    private readonly TextTrackCueList _cueList;
    private readonly TextTrackCueList _activeCueList;
    private TextTrackMode _mode;

    internal TextTrack(TextTrackKind kind, string label, string language, TextTrackMode mode)
    {
        Kind = kind;
        Label = label;
        Language = language;
        _mode = mode;
        _cueList = new TextTrackCueList(_cues, activeOnly: false);
        _activeCueList = new TextTrackCueList(_cues, activeOnly: true);
    }

    /// <summary>A <c>track</c> element's attributes change these.</summary>
    public TextTrackKind Kind { get; internal set; }

    public string Label { get; internal set; }

    /// <summary>The track's BCP 47 language tag, or empty.</summary>
    public string Language { get; internal set; }

    /// <summary>The <c>id</c> of the track's <c>track</c> element, or empty.</summary>
    public string TextTrackId { get; internal set; } = "";

    /// <summary>Empty: Starling exposes no in-band metadata tracks.</summary>
    public string InBandMetadataTrackDispatchType => "";

    /// <summary>A change queues <c>change</c> at the media element's track list. Disabling the track clears the
    /// active flag of its cues, since no cue of a disabled track is active.</summary>
    public TextTrackMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
            {
                return;
            }

            _mode = value;
            if (value == TextTrackMode.Disabled)
            {
                foreach (var cue in _cues)
                {
                    cue.Active = false;
                }
            }

            if (MediaElement is { } element)
            {
                HtmlMediaElements.TextTrackModeChanged(element);
            }

            if (TrackElement is { } trackElement)
            {
                HtmlMediaElements.TrackModeChanged(trackElement);
            }
        }
    }

    /// <summary>All cues, or null while the track is disabled. The same list on every read.</summary>
    public TextTrackCueList? CueList => _mode == TextTrackMode.Disabled ? null : _cueList;

    /// <summary>The active cues, or null while the track is disabled. The same list on every read.</summary>
    public TextTrackCueList? ActiveCues => _mode == TextTrackMode.Disabled ? null : _activeCueList;

    /// <summary>Moves <paramref name="cue"/> from any other track to this one.</summary>
    public void AddCue(TextTrackCue cue)
    {
        ArgumentNullException.ThrowIfNull(cue);
        cue.Track?.Detach(cue);
        cue.Track = this;
        cue.AddedOrder = Interlocked.Increment(ref s_nextCueOrder);
        Insert(cue);
        if (MediaElement is { } element)
        {
            HtmlMediaElements.CueAdded(element, cue);
        }
    }

    /// <summary>Throws <c>NotFoundError</c> when the cue is not in this track.</summary>
    public void RemoveCue(TextTrackCue cue)
    {
        ArgumentNullException.ThrowIfNull(cue);
        if (cue.Track != this)
        {
            throw DomException.Create("NotFoundError", "Failed to execute 'removeCue' on 'TextTrack': The specified cue is not listed in the TextTrack's list of cues.");
        }

        Detach(cue);
    }

    /// <summary>Media Source Extensions §9.3 <c>TextTrack.sourceBuffer</c>: always null, since no
    /// <see cref="Media.SourceBuffer"/> creates text tracks.</summary>
    public SourceBuffer? SourceBuffer => null;

    /// <summary>The media element whose list of text tracks holds the track, or null.</summary>
    internal Element? MediaElement { get; set; }

    /// <summary>The <c>track</c> element the track corresponds to, or null for a script track.</summary>
    internal Element? TrackElement { get; init; }

    internal IReadOnlyList<TextTrackCue> CuesInOrder => _cues;

    /// <summary>HTML "empty track's text track list of cues", as when a <c>track</c> element's <c>src</c>
    /// changes.</summary>
    internal void ClearCues()
    {
        foreach (var cue in _cues.ToArray())
        {
            Detach(cue);
        }
    }

    // A cue that leaves its track is no longer active. No exit event fires for it.
    private void Detach(TextTrackCue cue)
    {
        _cues.Remove(cue);
        cue.Track = null;
        cue.Active = false;
        if (MediaElement is { } element)
        {
            HtmlMediaElements.CuesChanged(element);
        }
    }

    internal void CueTimesChanged()
    {
        _cues.Sort(TextTrackCue.CompareInTrack);
        if (MediaElement is { } element)
        {
            HtmlMediaElements.CuesChanged(element);
        }
    }

    private void Insert(TextTrackCue cue)
    {
        var index = _cues.Count;
        while (index > 0 && TextTrackCue.CompareInTrack(_cues[index - 1], cue) > 0)
        {
            index--;
        }

        _cues.Insert(index, cue);
    }
}

/// <summary>HTML §4.8.11.11.5 <c>TextTrackList</c>: the text tracks of a media element.</summary>
public sealed class TextTrackList : EventTarget
{
    private readonly List<TextTrack> _tracks = [];

    internal TextTrackList()
    {
    }

    public int Length => _tracks.Count;

    /// <summary>The track at <paramref name="index"/>, or null past the end.</summary>
    public TextTrack? Item(int index) => (uint)index < (uint)_tracks.Count ? _tracks[index] : null;

    /// <summary>The first track whose identifier is <paramref name="textTrackId"/>, or null.</summary>
    public TextTrack? GetTrackById(string textTrackId)
    {
        foreach (var track in _tracks)
        {
            if (track.TextTrackId == textTrackId)
            {
                return track;
            }
        }

        return null;
    }

    internal IReadOnlyList<TextTrack> Tracks => _tracks;

    internal void Add(TextTrack track) => _tracks.Add(track);

    internal void Insert(int index, TextTrack track) => _tracks.Insert(index, track);

    internal bool Remove(TextTrack track) => _tracks.Remove(track);
}
