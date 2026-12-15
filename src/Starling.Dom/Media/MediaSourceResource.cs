// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Media;

/// <summary>The media resource of a media element attached to a <see cref="MediaSource"/>. Media Source
/// Extensions §10 defines its buffered and seekable ranges; the stream is complete once it has ended.</summary>
internal sealed class MediaSourceResource(MediaSource source) : MediaResource
{
    // §5.5.7: the first initialization segment moves the element to HAVE_METADATA.
    public override bool HasMetadata => source.ActiveSourceBuffers.Length > 0;

    public override double Duration => source.Duration;

    public override bool IsComplete => source.ReadyState == ReadyState.Ended;

    public override IReadOnlyList<(double Start, double End)> BufferedRanges => source.ElementBuffered();

    public override IReadOnlyList<(double Start, double End)> SeekableRanges => source.ElementSeekable();

    public override IReadOnlyList<AudioSpan> AudioSpans => source.AudioSpans();

    public override void Detach() => source.Detach();
}
