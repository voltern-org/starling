// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;

namespace Starling.Dom.Media;

/// <summary>The media resource of a media element attached to a <see cref="MediaSource"/>. Media Source
/// Extensions §10 defines its buffered and seekable ranges; the stream is complete once it has ended.</summary>
internal sealed class MediaSourceResource(MediaSource source) : MediaResource
{
    // §5.5.7: the first initialization segment moves the element to HAVE_METADATA.
    public override bool HasMetadata => source.View.HasMetadata;

    public override double Duration => source.View.Duration;

    public override bool IsComplete => source.View.IsComplete;

    public override IReadOnlyList<(double Start, double End)> BufferedRanges => source.View.Buffered;

    public override IReadOnlyList<(double Start, double End)> SeekableRanges => source.View.Seekable;

    public override IReadOnlyList<AudioSpan> AudioSpans => source.View.AudioSpans;

    public override DecodedVideo? Video => source.View.Video?.Track;

    public override int VideoWidth => source.View.Video?.Width ?? 0;

    public override int VideoHeight => source.View.Video?.Height ?? 0;

    // Media Source Extensions data comes from script, which could already read it.
    public override bool CorsSameOrigin => true;

    // §5.5.7: the source buffer creates the element's audio track.
    public override bool HasAudioTrack => false;

    public override void Detach() => source.DetachFromElement();
}
