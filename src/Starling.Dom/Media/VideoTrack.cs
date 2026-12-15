// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.10.1 <c>VideoTrack</c>: one video track of a media resource.</summary>
public sealed class VideoTrack
{
    private bool _selected;

    internal VideoTrack(string videoTrackId, string kind, string label)
    {
        VideoTrackId = videoTrackId;
        Kind = kind;
        Label = label;
    }

    /// <summary>The track's identifier, or empty when the resource gives it none.</summary>
    public string VideoTrackId { get; }

    /// <summary>The track's category, such as <c>"main"</c>, or empty when it has none.</summary>
    public string Kind { get; }

    public string Label { get; }

    /// <summary>The track's BCP 47 language tag, or empty when the resource gives it none.</summary>
    public string Language => "";

    /// <summary>Selecting a track unselects the other tracks of its list. The list queues <c>change</c> when a
    /// track becomes selected, or when its selected track is unselected and no other takes its place. A track
    /// that left its list only stores the value.</summary>
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
            {
                return;
            }

            _selected = value;
            if (List is not { } list)
            {
                return;
            }

            if (value)
            {
                foreach (var other in list.Tracks)
                {
                    if (!ReferenceEquals(other, this))
                    {
                        other.Unselect();
                    }
                }
            }

            list.SelectionChanged();
        }
    }

    /// <summary>Media Source Extensions §9.2 <c>VideoTrack.sourceBuffer</c>: null, because source buffers create
    /// no video tracks.</summary>
    public SourceBuffer? SourceBuffer => null;

    internal void Unselect() => _selected = false;

    internal VideoTrackList? List { get; set; }
}
