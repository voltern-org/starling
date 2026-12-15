// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;

namespace Starling.Dom.Media;

internal sealed record SourceBufferVideo(DecodedVideo Track, int Width, int Height);

public sealed partial class SourceBuffer
{
    private readonly record struct Picture(double Start, double End, DecodedImage Image);

    private SourceBufferContainer? _container;
    private readonly List<Picture> _videoFrames = [];
    private long _pixels;
    private bool BufferFull => _bufferedSamples > MaxBufferedSamples || _pixels > 64L * 1024 * 1024;

    internal SourceBufferVideo? Video { get; private set; }

    private bool AppendContainer(MediaSource source, SourceBufferContainer container)
    {
        var offset = 0;
        try
        {
            while (offset < _input.Length)
            {
                var rest = _input.AsSpan(offset);
                var length = container.Read(rest, out var init, out var timestamp);
                if (length == 0)
                {
                    _appendState = init || container.Initialization.Length == 0
                        ? AppendState.ParsingInitSegment : AppendState.ParsingMediaSegment;
                    break;
                }

                if (init)
                {
                    if ((Video is not null || ElementTrack is not null)
                        && (container.HasVideo != (Video is not null) || container.HasAudio != (ElementTrack is not null)))
                    {
                        throw new InvalidDataException();
                    }

                    _pendingChangeType = false;
                    if (container.HasAudio && ElementTrack is null)
                    {
                        source.AudioTrackReceived(this);
                    }

                    if (container.HasVideo)
                    {
                        // HTML creates the selected track at HAVE_METADATA, before the first picture arrives.
                        Video = new(Video?.Track ?? new DecodedVideo(1, 1, true, static _ => null), container.Width, container.Height);
                    }

                    source.FirstFrameReceived(this, container.Duration);
                }
                else if (timestamp is { } time)
                {
                    var decode = source.DecodeContainer ?? throw new InvalidDataException();
                    var (audio, video) = decode([.. container.Initialization, .. rest[..length]]);
                    if ((audio is not null) != container.HasAudio || (video is not null) != container.HasVideo)
                    {
                        throw new InvalidDataException();
                    }

                    if (Mode == AppendMode.Sequence)
                    {
                        _groupEnd = _groupStart ?? _groupEnd;
                        _groupStart = null;
                        _timestampOffset = _groupEnd - time;
                    }

                    var start = time + _timestampOffset;
                    if (audio is not null)
                    {
                        AppendAudio(start, audio);
                    }

                    if (video is not null)
                    {
                        AppendVideo(start, video);
                    }

                    source.FramesAppended(_groupEnd);
                }

                offset += length;
                _appendState = AppendState.WaitingForSegment;
            }
        }
        catch (InvalidDataException)
        {
            AppendError(source);
            return false;
        }

        if (offset > 0)
        {
            _input = _input[offset..];
        }

        return true;
    }

    private void AppendAudio(double start, DecodedAudio audio)
    {
        // The decoder returns contiguous PCM. Bound the granularity of removal and eviction to 20 ms.
        var first = (int)Math.Clamp(Math.Ceiling((_appendWindowStart - start) * audio.SampleRate), 0, audio.FrameCount);
        var last = (int)Math.Clamp(Math.Floor((_appendWindowEnd - start) * audio.SampleRate), 0, audio.FrameCount);
        if (first >= last)
        {
            return;
        }

        var end = start + ((double)last / audio.SampleRate);
        RemoveOverlapped(start + ((double)first / audio.SampleRate), end);
        var block = Math.Max(1, audio.SampleRate / 50);
        for (var i = first; i < last; i += block)
        {
            var samples = audio.Samples.Span.Slice(i * audio.Channels, Math.Min(last - i, block) * audio.Channels);
            Insert(new AudioSpan(start + ((double)i / audio.SampleRate), new DecodedAudio(audio.SampleRate, audio.Channels, samples.ToArray())));
        }

        _groupEnd = Math.Max(_groupEnd, end);
    }

    private void AppendVideo(double start, DecodedVideo video)
    {
        var pictures = new List<Picture>();
        for (var i = 0; i < video.FrameCount; i++)
        {
            var time = start + video.FrameStart(i);
            var end = start + (i + 1 < video.FrameCount ? video.FrameStart(i + 1) : video.Duration);
            if (time < _appendWindowStart || end > _appendWindowEnd || end <= time)
            {
                continue;
            }

            var image = video.FrameAt(video.FrameStart(i)) ?? throw new InvalidDataException();
            pictures.Add(new Picture(time, end, image));
        }

        if (pictures.Count == 0)
        {
            return;
        }

        var from = pictures[0].Start;
        var until = pictures[^1].End;
        var index = _videoFrames.FindIndex(f => f.End > from + Adjacency);
        if (index < 0)
        {
            _videoFrames.AddRange(pictures);
        }
        else
        {
            _videoFrames.RemoveAll(f => f.End > from + Adjacency && f.Start < until - Adjacency);
            _videoFrames.InsertRange(index, pictures);
        }

        _groupEnd = Math.Max(_groupEnd, until);
        PublishVideo();
    }

    private void PublishVideo()
    {
        _pixels = 0;
        var pictures = _videoFrames.ToArray();
        if (pictures.Length == 0)
        {
            Video = Video! with { Track = new DecodedVideo(1, 1, true, static _ => null) };
            return;
        }

        var starts = new double[pictures.Length];
        for (var i = 0; i < pictures.Length; i++)
        {
            var picture = pictures[i];
            starts[i] = picture.Start;
            _pixels += (long)picture.Image.IntrinsicWidth * picture.Image.IntrinsicHeight;
        }

        var track = new DecodedVideo(starts, pictures[^1].End, true, i => pictures[i].Image);
        Video = new(track, pictures[^1].Image.IntrinsicWidth, pictures[^1].Image.IntrinsicHeight);
    }

    private void AddRange(List<(double Start, double End)> ranges, double start, double end)
    {
        // MSE §5.5.8 permits small inter-frame gaps. Opus pre-skip and WebM timestamp
        // rounding can leave a few milliseconds between independently decoded clusters.
        var tolerance = _container is null ? Adjacency : 0.010;
        if (ranges.Count > 0 && start <= ranges[^1].End + tolerance)
        {
            ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
        }
        else
        {
            ranges.Add((start, end));
        }
    }

    // MSE §5.1 buffered: intersect the track ranges, extending their final ends after endOfStream.
    private List<(double Start, double End)> VideoRanges(List<(double Start, double End)> audio)
    {
        var video = new List<(double Start, double End)>();
        foreach (var picture in _videoFrames)
        {
            AddRange(video, picture.Start, picture.End);
        }

        if (ElementTrack is null)
        {
            return video;
        }

        if (_source?.ReadyState == ReadyState.Ended && audio.Count > 0 && video.Count > 0)
        {
            var end = Math.Max(audio[^1].End, video[^1].End);
            audio[^1] = (audio[^1].Start, end);
            video[^1] = (video[^1].Start, end);
        }

        var result = new List<(double Start, double End)>();
        var a = 0;
        var v = 0;
        while (a < audio.Count && v < video.Count)
        {
            var start = Math.Max(audio[a].Start, video[v].Start);
            var end = Math.Min(audio[a].End, video[v].End);
            if (start < end)
            {
                result.Add((start, end));
            }

            if (audio[a].End < video[v].End)
            {
                a++;
            }
            else
            {
                v++;
            }
        }

        return result;
    }
}
