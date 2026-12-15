// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom.Media;

namespace Starling.Engine;

/// <summary>
/// A Motion JPEG video resource whose frames arrive with its fetch. The page thread raises the frame count as the
/// reader parses more of the file. The buffered range runs from 0 to the end of the last complete frame.
/// </summary>
internal sealed class StreamingVideo : MediaResource
{
    private readonly Action _cancelFetch;
    private readonly int _declaredFrames;
    private bool _complete;

    /// <summary>Starts the resource with the frames read so far, at least one.</summary>
    /// <param name="reader">The reader that the fetch feeds.</param>
    /// <param name="frameCount">The frames the reader had when the fetch queued them.</param>
    /// <param name="first">The decoded first frame, which gives the natural size.</param>
    /// <param name="corsSameOrigin">False for an opaque response.</param>
    /// <param name="decodeFrame">Decodes one frame's data, or gives null when it does not decode.</param>
    /// <param name="cancelFetch">Cancels the fetch when the element drops this resource.</param>
    public StreamingVideo(MotionJpegReader reader, int frameCount, DecodedImage first, bool corsSameOrigin,
        Func<ReadOnlyMemory<byte>, DecodedImage?> decodeFrame, Action cancelFetch)
    {
        _declaredFrames = reader.DeclaredFrameCount;
        _cancelFetch = cancelFetch;
        Video = new DecodedVideo(frameCount, reader.FrameDuration, corsSameOrigin, index => decodeFrame(reader.Frame(index)));
        VideoWidth = first.IntrinsicWidth;
        VideoHeight = first.IntrinsicHeight;
    }

    public override bool HasMetadata => true;

    public override bool CorsSameOrigin => Video!.CorsSameOrigin;

    // The declared length holds until the fetch ends, then the frames that arrived decide.
    public override double Duration => _complete ? Video!.Duration
        : _declaredFrames > 0 ? Math.Max(_declaredFrames, Video!.FrameCount) * Video.FrameDuration
        : double.PositiveInfinity;

    public override bool IsComplete => _complete;

    public override IReadOnlyList<(double Start, double End)> BufferedRanges => [(0, Video!.Duration)];

    // Without a finite duration, a seek may land only in the frames that arrived.
    public override IReadOnlyList<(double Start, double End)> SeekableRanges
        => double.IsFinite(Duration) ? base.SeekableRanges : BufferedRanges;

    public override IReadOnlyList<AudioSpan> AudioSpans => [];

    public override bool HasAudioTrack => false;

    /// <summary>Raises the frame count to <paramref name="frameCount"/> frames that the reader holds.</summary>
    public void Update(int frameCount) => Video!.Extend(frameCount);

    /// <summary>The fetch ended with all its data.</summary>
    public void Complete() => _complete = true;

    public override void Detach() => _cancelFetch();
}
