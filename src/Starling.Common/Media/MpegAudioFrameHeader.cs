// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Media;

/// <summary>Decodes one MPEG audio frame after another and keeps the state that later frames need, such as the
/// Layer III bit reservoir. A discontinuity needs a new decoder.</summary>
/// <param name="frame">One complete frame, header included.</param>
/// <returns>The frame's samples, interleaved by the header's channel count, from -1 to 1.</returns>
/// <exception cref="System.IO.InvalidDataException">The frame holds data the decoder cannot decode.</exception>
public delegate float[] MpegAudioFrameDecoder(ReadOnlySpan<byte> frame);

/// <summary>The MPEG audio version that a frame header names.</summary>
public enum MpegAudioVersion
{
    Unknown = 0,
    Mpeg1,
    Mpeg2,
    Mpeg25,
}

/// <summary>An MPEG-1, MPEG-2 or MPEG-2.5 Layer I, II or III frame header (ISO/IEC 11172-3 §2.4.1.3,
/// ISO/IEC 13818-3). Free-format frames have no length in their header and do not parse.</summary>
/// <param name="Version">The MPEG version.</param>
/// <param name="Layer">1, 2 or 3.</param>
/// <param name="SampleRate">Samples per second.</param>
/// <param name="Channels">1 or 2.</param>
/// <param name="FrameLength">Bytes in the frame, header included.</param>
/// <param name="SamplesPerFrame">Samples per channel that the frame decodes to.</param>
public readonly record struct MpegAudioFrameHeader(
    MpegAudioVersion Version, int Layer, int SampleRate, int Channels, int FrameLength, int SamplesPerFrame)
{
    /// <summary>Bytes in a frame header.</summary>
    public const int Size = 4;

    private static readonly int[] Mpeg1Layer1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
    private static readonly int[] Mpeg1Layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
    private static readonly int[] Mpeg1Layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Layer1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
    private static readonly int[] Mpeg2Layer23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    /// <summary>The frame's length in seconds.</summary>
    public double Duration => (double)SamplesPerFrame / SampleRate;

    /// <summary>True when <paramref name="bytes"/> could begin with a frame header: it starts with the 11-bit
    /// frame sync, or holds only part of it.</summary>
    public static bool MayStartFrame(ReadOnlySpan<byte> bytes) =>
        bytes.IsEmpty || (bytes[0] == 0xFF && (bytes.Length == 1 || (bytes[1] & 0xE0) == 0xE0));

    /// <summary>Parses the frame header at the start of <paramref name="bytes"/>.</summary>
    /// <returns>False when the bytes are shorter than a header or do not hold a valid one.</returns>
    public static bool TryParse(ReadOnlySpan<byte> bytes, out MpegAudioFrameHeader header)
    {
        header = default;
        if (bytes.Length < Size || bytes[0] != 0xFF || (bytes[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        var version = ((bytes[1] >> 3) & 3) switch
        {
            0 => MpegAudioVersion.Mpeg25,
            2 => MpegAudioVersion.Mpeg2,
            3 => MpegAudioVersion.Mpeg1,
            _ => MpegAudioVersion.Unknown,
        };
        int layer = 4 - ((bytes[1] >> 1) & 3);
        int bitrateIndex = bytes[2] >> 4;
        int rateIndex = (bytes[2] >> 2) & 3;
        if (version == MpegAudioVersion.Unknown || layer == 4 || bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return false;
        }

        int padding = (bytes[2] >> 1) & 1;
        int channels = (bytes[3] >> 6) == 3 ? 1 : 2;
        int[] bitrates = (version, layer) switch
        {
            (MpegAudioVersion.Mpeg1, 1) => Mpeg1Layer1,
            (MpegAudioVersion.Mpeg1, 2) => Mpeg1Layer2,
            (MpegAudioVersion.Mpeg1, _) => Mpeg1Layer3,
            (_, 1) => Mpeg2Layer1,
            _ => Mpeg2Layer23,
        };
        int bitrate = bitrates[bitrateIndex] * 1000;
        int sampleRate = (rateIndex switch { 0 => 44100, 1 => 48000, _ => 32000 }) >> (version switch
        {
            MpegAudioVersion.Mpeg1 => 0,
            MpegAudioVersion.Mpeg2 => 1,
            _ => 2,
        });

        int samplesPerFrame;
        int length;
        if (layer == 1)
        {
            samplesPerFrame = 384;
            length = ((12 * bitrate / sampleRate) + padding) * 4;
        }
        else if (layer == 3 && version != MpegAudioVersion.Mpeg1)
        {
            samplesPerFrame = 576;
            length = (72 * bitrate / sampleRate) + padding;
        }
        else
        {
            samplesPerFrame = 1152;
            length = (144 * bitrate / sampleRate) + padding;
        }

        header = new MpegAudioFrameHeader(version, layer, sampleRate, channels, length, samplesPerFrame);
        return true;
    }
}
