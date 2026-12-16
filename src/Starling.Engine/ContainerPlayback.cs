// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Mediana;
using Mediana.Core.Timing;
using Mediana.Execution;
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom.Media;

namespace Starling.Engine;

// The decoder owns the moving window. Only immutable snapshots cross to the page and audio threads.
internal sealed class ContainerPlayback(bool corsSameOrigin, bool hasAudio, Action signal, Action cancel) : MediaResource
{
    private sealed record Window(double Start, double End, double Duration, bool Complete, DecodedVideo? Video,
        AudioSpan[] Audio, bool Full);

    private readonly Channel<double> _positions = Channel.CreateBounded<double>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
    });
    private Window? _pending;
    private Window? _current;
    private double _position;

    public override bool CorsSameOrigin => corsSameOrigin;
    public override bool HasMetadata => _current is not null;
    public override bool HasAudioTrack => hasAudio;
    public override double Duration => _current?.Duration ?? double.NaN;
    public override bool IsComplete => _current?.Complete == true;
    public override IReadOnlyList<(double Start, double End)> BufferedRanges => _current is { } window ? [(window.Start, window.End)] : [];
    public override IReadOnlyList<AudioSpan> AudioSpans => _current?.Audio ?? [];
    public override DecodedVideo? Video => _current?.Video;
    public override int VideoWidth => Video?.FrameAt(0)?.IntrinsicWidth ?? 0;
    public override int VideoHeight => Video?.FrameAt(0)?.IntrinsicHeight ?? 0;
    public override void Detach() => cancel();
    internal override bool BufferFull => _current?.Full == true;
    internal bool HasQueued => Volatile.Read(ref _pending) is not null;

    internal bool Drain(double position)
    {
        if (position != _position)
        {
            RequestData(position);
        }

        if (Interlocked.Exchange(ref _pending, null) is not { } window)
        {
            return false;
        }

        _current = window;
        return true;
    }

    public override void RequestData(double position)
    {
        _position = position;
        _positions.Writer.TryWrite(position);
    }

    internal async Task RunAsync(PlaybackSession player, CancellationToken ct)
    {
        const int highWater = 96 << 20;
        var pictures = new List<(double Time, DecodedImage Image)>();
        var audio = new List<AudioSpan>();
        var bytes = 0L;
        var position = 0d;
        var start = 0d;
        var published = false;
        var lastPublish = 0d;

        double Time(MediaTimestamp timestamp)
        {
            var origin = player.Origin!.Value;
            return Math.Max(0, (double)timestamp.Value * timestamp.TimeBase.Numerator / timestamp.TimeBase.Denominator
                - ((double)origin.Value * origin.TimeBase.Numerator / origin.TimeBase.Denominator));
        }

        ValueTask Present(DecodedMediaFrame frame, CancellationToken token)
        {
            if (frame.Video is { } picture)
            {
                var image = ContainerMediaDecoder.ConvertPicture(picture, token);
                bytes += image.Pixels.Length;
                pictures.Add((Time(picture.Timestamp!.Value), image));
            }

            if (frame.Audio is { } block)
            {
                var samples = MemoryMarshal.Cast<byte, float>(block.GetPlane(0).Span).ToArray();
                bytes += samples.Length * sizeof(float);
                audio.Add(new AudioSpan(Time(block.Timestamp!.Value), new DecodedAudio(block.Format.SampleRate, block.Format.Channels.Count, samples)));
            }

            if (bytes > 256 << 20)
            {
                throw new MediaDecodeException("The playback window exceeds the media budget.");
            }

            return ValueTask.CompletedTask;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_positions.Reader.TryRead(out var requested))
            {
                position = requested;
                if (position < start || position > player.Position.TotalSeconds)
                {
                    // Decode the picture covering a seek to the exact end, too.
                    start = Math.Max(0, position - 0.05);
                    await player.SeekAsync(TimeSpan.FromSeconds(start), ct).ConfigureAwait(false);
                    pictures.Clear();
                    audio.Clear();
                    bytes = 0;
                    published = false;
                }

                if (bytes >= highWater || position - start > 1)
                {
                    start = Math.Max(start, position - (bytes >= highWater ? 0 : 0.5));
                    while (pictures.Count > 1 && pictures[1].Time <= start)
                    {
                        bytes -= pictures[0].Image.Pixels.Length;
                        pictures.RemoveAt(0);
                    }

                    while (audio.Count > 0 && audio[0].End <= start)
                    {
                        bytes -= audio[0].Audio.Samples.Length * sizeof(float);
                        audio.RemoveAt(0);
                    }
                }
            }

            var end = player.Position.TotalSeconds;
            if (end > 86400 || (!published && end - start > 30))
            {
                throw new MediaDecodeException("The media timeline exceeds the playback limit.");
            }

            var full = end - position >= 5 || (bytes >= highWater && end > position);
            if (player.HasEnded || full || !published || end - lastPublish >= 0.1)
            {
                var ready = pictures.Count != 0 || (player.VideoStream is null && audio.Count != 0);
                if (ready && end > start && (!published || end != lastPublish))
                {
                    var images = pictures.ToArray();
                    var video = images.Length == 0 ? null : new DecodedVideo(Array.ConvertAll(images, static p => p.Time),
                        end, corsSameOrigin, i => images[i].Image);
                    var duration = player.Duration?.TotalSeconds ?? double.PositiveInfinity;
                    Volatile.Write(ref _pending, new Window(start, end, duration, player.HasEnded, video, [.. audio], full));
                    published = true;
                    lastPublish = end;
                    signal();
                }

                if (player.HasEnded && !published)
                {
                    throw new MediaDecodeException("Empty media.");
                }

                if (player.HasEnded && start == 0)
                {
                    return;
                }

                if (player.HasEnded || (published && full))
                {
                    await _positions.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                    continue;
                }
            }

            await player.AdvanceAsync(TimeSpan.FromMilliseconds(25), Present, ct).ConfigureAwait(false);
        }
    }
}
