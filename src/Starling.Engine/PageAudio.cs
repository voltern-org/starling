// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Dom;
using Starling.Dom.Media;

namespace Starling.Engine;

/// <summary>
/// The audio of a session's media elements, mixed for the host's audio device. The host pulls samples from its
/// audio callback with <see cref="Read"/>; Starling plays no audio itself.
/// </summary>
/// <remarks>
/// Each frame publishes the audible elements and their positions. Between frames, each element's audio continues
/// from where the last read stopped, so a host that reads at its device rate hears continuous audio. When that
/// cursor is more than <see cref="ResyncSeconds"/> from the element's published position, as after a seek or a
/// loop, the cursor jumps to the position. A playback rate other than 1 changes the pitch.
/// </remarks>
public sealed class PageAudio
{
    /// <summary>The largest difference between an element's read cursor and its frame position that reading keeps.
    /// </summary>
    public const double ResyncSeconds = 0.25;

    private readonly Func<Document?> _document;
    private readonly Lock _lock = new();
    private readonly Dictionary<Element, Cursor> _cursors = new(ReferenceEqualityComparer.Instance);
    private readonly List<Element> _stale = [];

    internal PageAudio(Func<Document?> document)
    {
        _document = document;
    }

    /// <summary>
    /// Fills <paramref name="destination"/> with the next interleaved 32-bit float frames of the mix, in the range
    /// -1 to 1. Writes silence where no element plays. Safe to call from an audio thread; calls are serialized.
    /// </summary>
    /// <param name="destination">Interleaved frames. The length must be a multiple of <paramref name="channels"/>.</param>
    /// <param name="sampleRate">The device's frames per second. Must be positive.</param>
    /// <param name="channels">The device's channels. Mono and stereo mix as the Web Audio API speaker layouts do;
    /// other counts map channel to channel. Must be positive.</param>
    public void Read(Span<float> destination, int sampleRate, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        if (destination.Length % channels != 0)
        {
            throw new ArgumentException("The length is not a multiple of the channel count.", nameof(destination));
        }

        destination.Clear();
        var voices = _document() is { } document ? HtmlMediaElements.AudioVoices(document) : [];
        lock (_lock)
        {
            foreach (var voice in voices)
            {
                ref var cursor = ref CollectionsMarshal.GetValueRefOrAddDefault(_cursors, voice.Element, out var existed);
                if (!existed || (!ReferenceEquals(cursor.Voice, voice) && Math.Abs(cursor.Seconds - voice.Position) > ResyncSeconds))
                {
                    cursor.Seconds = voice.Position;
                }

                cursor.Voice = voice;
                cursor.Seconds = Mix(destination, sampleRate, channels, voice, cursor.Seconds);
            }

            Forget(voices);
        }

        foreach (ref var sample in destination)
        {
            sample = Math.Clamp(sample, -1f, 1f);
        }
    }

    // Adds the voice from media time `seconds` and returns the media time after the last frame.
    private static double Mix(Span<float> destination, int sampleRate, int channels, AudioVoice voice, double seconds)
    {
        var step = voice.Rate / sampleRate;
        var volume = (float)voice.Volume;
        var frames = destination.Length / channels;
        var spanIndex = 0;
        for (var frame = 0; frame < frames; frame++, seconds += step)
        {
            while (spanIndex < voice.Spans.Count && voice.Spans[spanIndex].End <= seconds)
            {
                spanIndex++;
            }

            if (spanIndex == voice.Spans.Count)
            {
                return seconds + (step * (frames - frame));
            }

            var span = voice.Spans[spanIndex];
            if (seconds < span.Start)
            {
                continue;
            }

            AddFrame(destination.Slice(frame * channels, channels), span, (seconds - span.Start) * span.Audio.SampleRate, volume);
        }

        return seconds;
    }

    // Adds the source frame at fractional index `position`, interpolated linearly, mixed to the output channels.
    private static void AddFrame(Span<float> output, AudioSpan span, double position, float volume)
    {
        var audio = span.Audio;
        var sourceChannels = audio.Channels;
        var samples = audio.Samples.Span;
        var first = (long)position;
        var next = Math.Min(first + 1, audio.FrameCount - 1);
        var weight = (float)(position - first);
        var a = samples.Slice((int)(first * sourceChannels), sourceChannels);
        var b = samples.Slice((int)(next * sourceChannels), sourceChannels);
        if (sourceChannels == 2 && output.Length == 1)
        {
            output[0] += volume * 0.5f * (Lerp(a[0], b[0], weight) + Lerp(a[1], b[1], weight));
            return;
        }

        for (var channel = 0; channel < output.Length; channel++)
        {
            var source = sourceChannels == 1 ? 0 : channel;
            if (source < sourceChannels)
            {
                output[channel] += volume * Lerp(a[source], b[source], weight);
            }
        }
    }

    private static float Lerp(float a, float b, float weight) => a + ((b - a) * weight);

    // Drops the cursors of elements that stopped playing, so playing again starts at the frame position.
    private void Forget(IReadOnlyList<AudioVoice> voices)
    {
        foreach (var element in _cursors.Keys)
        {
            if (!Contains(voices, element))
            {
                _stale.Add(element);
            }
        }

        foreach (var element in _stale)
        {
            _cursors.Remove(element);
        }

        _stale.Clear();
    }

    private static bool Contains(IReadOnlyList<AudioVoice> voices, Element element)
    {
        foreach (var voice in voices)
        {
            if (ReferenceEquals(voice.Element, element))
            {
                return true;
            }
        }

        return false;
    }

    private struct Cursor
    {
        public AudioVoice? Voice;
        public double Seconds;
    }
}
