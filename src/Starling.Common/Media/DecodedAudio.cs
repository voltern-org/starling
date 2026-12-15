// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Media;

/// <summary>Decoded audio: interleaved 32-bit float samples in the range -1 to 1.</summary>
public sealed class DecodedAudio
{
    /// <summary>Wraps decoded samples without copying them.</summary>
    /// <param name="sampleRate">Frames per second. Must be positive.</param>
    /// <param name="channels">Samples per frame. Must be positive.</param>
    /// <param name="samples">Interleaved samples. The length must be a multiple of <paramref name="channels"/>.
    /// Ownership transfers to the new instance.</param>
    public DecodedAudio(int sampleRate, int channels, float[] samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length % channels != 0)
        {
            throw new ArgumentException("The sample count is not a multiple of the channel count.", nameof(samples));
        }

        SampleRate = sampleRate;
        Channels = channels;
        Samples = samples;
    }

    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>Interleaved samples: frame 0 channel 0, frame 0 channel 1, and so on.</summary>
    public ReadOnlyMemory<float> Samples { get; }

    public long FrameCount => Samples.Length / Channels;

    /// <summary>The length in seconds.</summary>
    public double Duration => (double)FrameCount / SampleRate;
}
