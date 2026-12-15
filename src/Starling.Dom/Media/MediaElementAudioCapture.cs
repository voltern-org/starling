// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;

namespace Starling.Dom.Media;

/// <summary>
/// One capture of a media element's decoded audio, from <see cref="HtmlMediaElements.CaptureAudio"/>. Each page frame
/// pushes the frame clock time since the last frame into <see cref="Target"/>: the media interval the element played
/// in that frame, resampled to the frame's duration and mapped to the target's channels. <c>muted</c> and
/// <c>volume</c> do not apply. The frames are silent while the element does not play forward, and while its resource
/// is not CORS-same-origin. Page thread.
/// </summary>
public sealed class MediaElementAudioCapture : IDisposable
{
    private readonly Action _remove;
    private float[] _buffer = [];
    private double? _originMs;
    private long _pushed;
    private bool _disposed;

    internal MediaElementAudioCapture(Element element, AudioCaptureSource target, Action remove)
    {
        Element = element;
        Target = target;
        _remove = remove;
    }

    public Element Element { get; }

    public AudioCaptureSource Target { get; }

    // The media interval the element played in the current frame, or null when it did not move.
    internal (double From, double To)? Played { get; set; }

    /// <summary>Stops pushing audio. Calling it again does nothing.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _remove();
    }

    // Pushes the frames from the last frame time to `nowMs`: the audio of `played` from `spans`, or silence when
    // `spans` is null.
    internal void Push(double nowMs, IReadOnlyList<AudioSpan>? spans, (double From, double To) played)
    {
        if (_originMs is not { } origin)
        {
            _originMs = nowMs;
            return;
        }

        var rate = Target.SampleRate;
        var due = (long)Math.Floor((nowMs - origin) * rate / 1000);
        var frames = due - _pushed;
        if (frames <= 0)
        {
            return;
        }

        if (frames > Target.CapacityFrames)
        {
            // A long clock gap: the ring keeps only the newest frames, so only those are rendered, and the wall origin
            // restarts here.
            played.From += (played.To - played.From) * (1 - ((double)Target.CapacityFrames / frames));
            frames = Target.CapacityFrames;
            _originMs = nowMs;
            _pushed = 0;
        }
        else
        {
            _pushed = due;
        }

        var channels = Target.Channels;
        var length = (int)frames * channels;
        if (_buffer.Length < length)
        {
            _buffer = new float[length];
        }

        var output = _buffer.AsSpan(0, length);
        output.Clear();
        if (spans is { Count: > 0 })
        {
            Render(output, channels, spans, played.From, (played.To - played.From) / frames);
        }

        Target.PushSamples(output);
    }

    // Writes the audio from media time `seconds`, advancing `step` seconds per output frame.
    private static void Render(Span<float> output, int channels, IReadOnlyList<AudioSpan> spans, double seconds, double step)
    {
        var frames = output.Length / channels;
        var index = 0;
        for (var frame = 0; frame < frames; frame++, seconds += step)
        {
            while (index < spans.Count && spans[index].End <= seconds)
            {
                index++;
            }

            if (index == spans.Count)
            {
                return;
            }

            var span = spans[index];
            if (seconds < span.Start)
            {
                continue;
            }

            WriteFrame(output.Slice(frame * channels, channels), span.Audio, (seconds - span.Start) * span.Audio.SampleRate);
        }
    }

    // Writes the source frame at fractional index `position`, interpolated linearly, mixed to the output channels.
    private static void WriteFrame(Span<float> output, DecodedAudio audio, double position)
    {
        var sourceChannels = audio.Channels;
        var samples = audio.Samples.Span;
        var first = Math.Min((long)position, audio.FrameCount - 1);
        var next = Math.Min(first + 1, audio.FrameCount - 1);
        var weight = (float)(position - first);
        var a = samples.Slice((int)(first * sourceChannels), sourceChannels);
        var b = samples.Slice((int)(next * sourceChannels), sourceChannels);
        if (sourceChannels > 1 && output.Length == 1)
        {
            var sum = 0f;
            for (var channel = 0; channel < sourceChannels; channel++)
            {
                sum += a[channel] + ((b[channel] - a[channel]) * weight);
            }

            output[0] = sum / sourceChannels;
            return;
        }

        for (var channel = 0; channel < output.Length; channel++)
        {
            var source = sourceChannels == 1 ? 0 : channel;
            if (source < sourceChannels)
            {
                output[channel] = a[source] + ((b[source] - a[source]) * weight);
            }
        }
    }
}
