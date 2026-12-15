// SPDX-License-Identifier: Apache-2.0
using NLayer;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>Decodes MPEG-1, MPEG-2 and MPEG-2.5 audio of Layers I, II and III with the managed NLayer decoder.</summary>
public static class Mp3Decoder
{
    /// <summary>
    /// WHATWG MIME Sniffing audio/mpeg signatures: an ID3v2 tag, or two consecutive Layer III frame headers.
    /// </summary>
    public static bool IsMp3(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("ID3"u8))
        {
            return true;
        }

        // The specification's frame size step swaps the 72 and 144 scales and compares against s - length, which
        // never matches. The ISO/IEC 11172-3 frame length gives the intended second header offset.
        return MpegAudioHeader.TryParse(bytes, out var first)
            && first.Layer == MpegLayer.LayerIII
            && first.BitRate > 0
            && MpegAudioHeader.TryParse(bytes[Math.Min(first.FrameLength, bytes.Length)..], out var second)
            && second.Layer == MpegLayer.LayerIII;
    }

    // Large enough that per-chunk overhead is small, small enough that the first chunk is a quick size estimate.
    private const int ChunkBytes = 64 * 1024;

    /// <summary>
    /// Decodes a whole file with <see cref="Mp3StreamDecoder"/>, so it skips the same tags and junk and trims the
    /// same encoder delay and padding as a stream.
    /// </summary>
    /// <param name="bytes">The file.</param>
    /// <param name="maxSamples">The most samples, counted across all channels, that the result may hold. A Xing or
    /// Info frame count over the budget fails before the samples are allocated.</param>
    /// <exception cref="MediaDecodeException">The bytes hold no MPEG audio frame, change sample rate or channel
    /// count, or decode to more than <paramref name="maxSamples"/> samples.</exception>
    public static DecodedAudio Decode(byte[] bytes, long maxSamples)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var decoder = new Mp3StreamDecoder(maxSamples);
        float[] samples = [];
        var count = 0;
        // The pass after the last chunk completes the stream.
        for (var offset = 0; offset - ChunkBytes < bytes.Length; offset += ChunkBytes)
        {
            var length = Math.Clamp(bytes.Length - offset, 0, ChunkBytes);
            var audio = length > 0 ? decoder.Append(bytes.AsSpan(offset, length)) : decoder.Complete();
            if (audio is null)
            {
                continue;
            }

            var chunk = audio.Samples.Span;
            if (count + chunk.Length > samples.Length)
            {
                // Size for the whole file at the first growth: the info header's length when there is one, else an
                // extrapolation from the bytes read so far. The decoder enforces the budget, so it caps the size.
                var consumed = offset + length;
                var estimate = decoder.TotalFrames * decoder.Channels
                    ?? (long)((count + chunk.Length) * (bytes.Length / (double)consumed) * 1.02);
                var capacity = Math.Max(count + chunk.Length, Math.Max(estimate, samples.Length * 2L));
                Array.Resize(ref samples, (int)Math.Min(capacity, Math.Min(maxSamples, Array.MaxLength)));
            }

            chunk.CopyTo(samples.AsSpan(count));
            count += chunk.Length;
        }

        if (decoder.Channels == 0)
        {
            throw new MediaDecodeException("MP3: no MPEG audio frame.");
        }

        if (count < samples.Length)
        {
            Array.Resize(ref samples, count);
        }

        return new DecodedAudio(decoder.SampleRate, decoder.Channels, samples);
    }

    // NLayer reports malformed input with several exception types, including index errors from table lookups.
    internal static bool IsDecodeFailure(Exception ex)
        => ex is InvalidDataException or EndOfStreamException or InvalidOperationException or ArgumentException
            or IndexOutOfRangeException or NullReferenceException or OverflowException;
}

/// <summary>
/// Decodes MPEG audio one frame at a time, for byte streams such as Media Source Extensions appends. Layer III
/// frames depend on earlier frames through the bit reservoir, so frames must arrive in stream order.
/// </summary>
public sealed class Mp3FrameDecoder
{
    // 1152 samples per channel, two channels.
    private const int MaxFrameSamples = 2304;

    private readonly MpegFrameDecoder _decoder = new();
    private readonly float[] _output = new float[MaxFrameSamples];

    /// <summary>Decodes one complete frame, header included.</summary>
    /// <returns>Interleaved samples in the range -1 to 1, two channels unless the header is mono. The array is
    /// empty for a Layer III frame whose bit reservoir data came before the last <see cref="Reset"/>.</returns>
    /// <exception cref="MediaDecodeException">The bytes do not start with a valid fixed-bitrate frame header, are
    /// shorter than the frame, or do not decode.</exception>
    public float[] DecodeFrame(ReadOnlySpan<byte> frame)
    {
        if (!MpegAudioHeader.TryParse(frame, out var header) || header.BitRate == 0)
        {
            throw new MediaDecodeException("MP3: invalid or free-format frame header.");
        }

        if (frame.Length < header.FrameLength)
        {
            throw new MediaDecodeException("MP3: the frame is shorter than its header states.");
        }

        try
        {
            var count = _decoder.DecodeFrame(new BufferedFrame(header, frame[..header.FrameLength].ToArray()), _output, 0);
            return _output.AsSpan(0, count).ToArray();
        }
        catch (Exception ex) when (Mp3Decoder.IsDecodeFailure(ex))
        {
            throw new MediaDecodeException($"MP3: {ex.Message}");
        }
    }

    /// <summary>Drops the bit reservoir and filter state, after a discontinuity in the stream.</summary>
    public void Reset() => _decoder.Reset();

    // One frame held in memory, read through NLayer's frame interface.
    private sealed class BufferedFrame(MpegAudioHeader header, byte[] data) : IMpegFrame
    {
        private int _readOffset;
        private ulong _bitBucket;
        private int _bitsRead;

        public int SampleRate => header.SampleRate;

        public int SampleRateIndex => header.SampleRateIndex;

        public int FrameLength => data.Length;

        public int BitRate => header.BitRate;

        public MpegVersion Version => header.Version;

        public MpegLayer Layer => header.Layer;

        public MpegChannelMode ChannelMode => header.ChannelMode;

        public int ChannelModeExtension => header.ChannelModeExtension;

        public int SampleCount => header.SampleCount;

        public int BitRateIndex => header.BitRateIndex;

        public bool IsCopyrighted => header.IsCopyrighted;

        public bool HasCrc => header.HasCrc;

        public bool IsCorrupted => false;

        public void Reset()
        {
            _readOffset = HasCrc ? 6 : 4;
            _bitBucket = 0;
            _bitsRead = 0;
        }

        public int ReadBits(int bitCount)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(bitCount, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bitCount, 32);
            while (_bitsRead < bitCount)
            {
                if (_readOffset >= data.Length)
                {
                    throw new EndOfStreamException("The frame ended inside its data.");
                }

                _bitBucket = (_bitBucket << 8) | data[_readOffset++];
                _bitsRead += 8;
            }

            var value = (int)((_bitBucket >> (_bitsRead - bitCount)) & ((1UL << bitCount) - 1));
            _bitsRead -= bitCount;
            return value;
        }
    }
}

/// <summary>An MPEG audio frame header, ISO/IEC 11172-3 2.4.2.3 and ISO/IEC 13818-3.</summary>
internal readonly record struct MpegAudioHeader(uint Bits)
{
    private static ReadOnlySpan<short> Mpeg1Layer1Kbps => [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];

    private static ReadOnlySpan<short> Mpeg1Layer2Kbps => [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];

    private static ReadOnlySpan<short> Mpeg1Layer3Kbps => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];

    private static ReadOnlySpan<short> Mpeg2Layer1Kbps => [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];

    private static ReadOnlySpan<short> Mpeg2Layer23Kbps => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    public static bool TryParse(ReadOnlySpan<byte> bytes, out MpegAudioHeader header)
    {
        header = default;
        if (bytes.Length < 4)
        {
            return false;
        }

        var bits = (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
        var candidate = new MpegAudioHeader(bits);
        if ((bits & 0xFFE00000) != 0xFFE00000
            || candidate.Version == MpegVersion.Unknown
            || candidate.Layer == MpegLayer.Unknown
            || candidate.BitRateIndex == 15
            || candidate.SampleRateIndex == 3)
        {
            return false;
        }

        header = candidate;
        return true;
    }

    public MpegVersion Version => ((Bits >> 19) & 3) switch
    {
        0 => MpegVersion.Version25,
        2 => MpegVersion.Version2,
        3 => MpegVersion.Version1,
        _ => MpegVersion.Unknown,
    };

    public MpegLayer Layer => ((Bits >> 17) & 3) switch
    {
        1 => MpegLayer.LayerIII,
        2 => MpegLayer.LayerII,
        3 => MpegLayer.LayerI,
        _ => MpegLayer.Unknown,
    };

    public bool HasCrc => (Bits & 0x10000) == 0;

    public int BitRateIndex => (int)(Bits >> 12) & 0xF;

    public int SampleRateIndex => (int)(Bits >> 10) & 3;

    public bool Padding => (Bits & 0x200) != 0;

    public MpegChannelMode ChannelMode => (MpegChannelMode)((Bits >> 6) & 3);

    public int ChannelModeExtension => (int)(Bits >> 4) & 3;

    public bool IsCopyrighted => (Bits & 0x8) != 0;

    /// <summary>Bits per second, or 0 for a free-format frame.</summary>
    public int BitRate
    {
        get
        {
            var table = (Version, Layer) switch
            {
                (MpegVersion.Version1, MpegLayer.LayerI) => Mpeg1Layer1Kbps,
                (MpegVersion.Version1, MpegLayer.LayerII) => Mpeg1Layer2Kbps,
                (MpegVersion.Version1, _) => Mpeg1Layer3Kbps,
                (_, MpegLayer.LayerI) => Mpeg2Layer1Kbps,
                _ => Mpeg2Layer23Kbps,
            };
            return table[BitRateIndex] * 1000;
        }
    }

    public int SampleRate
    {
        get
        {
            var rate = SampleRateIndex switch
            {
                0 => 44100,
                1 => 48000,
                _ => 32000,
            };
            return Version switch
            {
                MpegVersion.Version1 => rate,
                MpegVersion.Version2 => rate / 2,
                _ => rate / 4,
            };
        }
    }

    /// <summary>Samples per channel in one frame.</summary>
    public int SampleCount => Layer switch
    {
        MpegLayer.LayerI => 384,
        MpegLayer.LayerIII when Version != MpegVersion.Version1 => 576,
        _ => 1152,
    };

    /// <summary>The frame length in bytes, header included, or 0 for a free-format frame.</summary>
    public int FrameLength
    {
        get
        {
            var pad = Padding ? 1 : 0;
            return Layer == MpegLayer.LayerI
                ? (12 * BitRate / SampleRate + pad) * 4
                : SampleCount / 8 * BitRate / SampleRate + pad;
        }
    }
}
