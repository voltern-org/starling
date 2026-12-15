// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;
using Starling.Dom.Media;

namespace Starling.Engine;

/// <summary>
/// A media resource that grows as its fetches arrive, possibly in several disjoint parts after seeks. The page
/// thread appends decoded audio; audio threads read the spans, which each append replaces.
/// </summary>
internal sealed class StreamingMedia : MediaResource
{
    private readonly long? _declaredFrames;
    private readonly Action _cancelFetch;
    private readonly Action<long> _requestFrame;
    private AudioSpan[] _spans = [];
    private (double Start, double End)[] _ranges = [];
    // The buffered ranges in frames, ordered and merged where they touch.
    private readonly List<(long Start, long End)> _frameRanges = [];
    private long _frames;
    private bool _complete;
    private volatile bool _opaque;

    /// <summary>Starts the resource with the format of the stream's first audio.</summary>
    /// <param name="sampleRate">Frames per second of every append.</param>
    /// <param name="channels">Channels of every append.</param>
    /// <param name="declaredFrames">The frames the container declares, or null when it does not.</param>
    /// <param name="cancelFetch">Cancels the fetch when the element drops this resource.</param>
    /// <param name="requestFrame">Asks the fetch for data from a frame that is not buffered.</param>
    public StreamingMedia(int sampleRate, int channels, long? declaredFrames, Action cancelFetch, Action<long> requestFrame)
    {
        SampleRate = sampleRate;
        Channels = channels;
        _declaredFrames = declaredFrames;
        _cancelFetch = cancelFetch;
        _requestFrame = requestFrame;
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public override bool HasMetadata => true;

    public override bool HasAudioTrack => true;

    // An unknown length is an unbounded stream until the fetch ends.
    public override double Duration => _complete ? Seconds(_frames)
        : _declaredFrames is { } declared ? Seconds(Math.Max(declared, _frames)) : double.PositiveInfinity;

    public override bool IsComplete => _complete;

    public override bool CorsSameOrigin => !_opaque;

    public override IReadOnlyList<(double Start, double End)> BufferedRanges => _ranges;

    // Without a finite duration, a seek may land only in the data that arrived.
    public override IReadOnlyList<(double Start, double End)> SeekableRanges
        => double.IsFinite(Duration) ? base.SeekableRanges : BufferedRanges;

    public override IReadOnlyList<AudioSpan> AudioSpans => Volatile.Read(ref _spans);

    /// <summary>Adds audio that starts at frame <paramref name="startFrame"/> and overlaps no audio before it.
    /// <paramref name="opaque"/> is true when it came from an opaque response, which taints the resource for good.
    /// </summary>
    /// <exception cref="InvalidOperationException">The format differs from the stream's.</exception>
    public void Append(long startFrame, DecodedAudio audio, bool opaque)
    {
        if (opaque)
        {
            _opaque = true;
        }

        if (audio.SampleRate != SampleRate || audio.Channels != Channels)
        {
            throw new InvalidOperationException("The audio format changed within the stream.");
        }

        var span = new AudioSpan(Seconds(startFrame), audio);
        var spans = _spans;
        var at = spans.Length;
        while (at > 0 && spans[at - 1].Start > span.Start)
        {
            at--;
        }

        Volatile.Write(ref _spans, [.. spans.AsSpan(0, at), span, .. spans.AsSpan(at)]);
        var end = startFrame + audio.FrameCount;
        _frames = Math.Max(_frames, end);
        AddRange(startFrame, end);
        _ranges = [.. _frameRanges.Select(r => (Seconds(r.Start), Seconds(r.End)))];
    }

    /// <summary>The fetch ended with all its data: the duration becomes the length of the data.</summary>
    public void Complete() => _complete = true;

    public override void RequestData(double position) => _requestFrame((long)(position * SampleRate));

    public override void Detach() => _cancelFetch();

    private void AddRange(long start, long end)
    {
        var at = 0;
        while (at < _frameRanges.Count && _frameRanges[at].End < start)
        {
            at++;
        }

        // Absorb every range that touches or overlaps the new one.
        while (at < _frameRanges.Count && _frameRanges[at].Start <= end)
        {
            start = Math.Min(start, _frameRanges[at].Start);
            end = Math.Max(end, _frameRanges[at].End);
            _frameRanges.RemoveAt(at);
        }

        _frameRanges.Insert(at, (start, end));
    }

    private double Seconds(long frames) => (double)frames / SampleRate;
}
