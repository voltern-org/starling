// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.10.1 <c>AudioTrack</c>: one audio track of a media resource.</summary>
public sealed class AudioTrack
{
    private bool _enabled;

    internal AudioTrack(string audioTrackId, string kind, string label)
    {
        AudioTrackId = audioTrackId;
        Kind = kind;
        Label = label;
    }

    /// <summary>The track's identifier, or empty when the resource gives it none.</summary>
    public string AudioTrackId { get; }

    /// <summary>The track's category, such as <c>"main"</c>, or empty when it has none.</summary>
    public string Kind { get; }

    public string Label { get; }

    /// <summary>The track's BCP 47 language tag, or empty when the resource gives it none.</summary>
    public string Language => "";

    /// <summary>Setting a track queues <c>change</c> at each list that holds it when the value changes.
    /// A track that left its lists only stores the value.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            _enabled = value;
            foreach (var list in Lists.ToArray())
            {
                list.EnabledChanged();
            }
        }
    }

    /// <summary>Media Source Extensions §9.1 <c>AudioTrack.sourceBuffer</c>: the buffer that created the track,
    /// or null for a track of another resource or one its buffer no longer holds.</summary>
    public SourceBuffer? SourceBuffer { get; internal set; }

    // A Media Source Extensions track is in its buffer's list and its element's list at once.
    internal List<AudioTrackList> Lists { get; } = [];
}
