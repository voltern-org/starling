// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>
/// Decodes RIFF WAVE audio with integer PCM of 8, 16, 24 or 32 bits, or IEEE float of 32 or 64 bits.
/// <c>WAVE_FORMAT_EXTENSIBLE</c> is read through its sub-format. Other encodings throw.
/// </summary>
public static class WavDecoder
{
    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    /// <summary>True when <paramref name="bytes"/> start with a RIFF WAVE header.</summary>
    public static bool IsWav(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WAVE"u8);

    // The rest of KSDATAFORMAT_SUBTYPE_PCM and KSDATAFORMAT_SUBTYPE_IEEE_FLOAT after the two-byte format tag:
    // xxxx0000-0000-0010-8000-00AA00389B71 as it is stored.
    private static ReadOnlySpan<byte> BaseGuidTail => [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>Decodes a whole WAVE file. A truncated data chunk yields the complete frames it holds.</summary>
    /// <param name="bytes">The file.</param>
    /// <param name="maxSamples">The most samples, counted across all channels, that the result may hold. The
    /// decoder checks it before it allocates.</param>
    /// <exception cref="MediaDecodeException">The bytes are not WAVE audio in a supported encoding, or they hold
    /// more than <paramref name="maxSamples"/> samples.</exception>
    public static DecodedAudio Decode(ReadOnlySpan<byte> bytes, long maxSamples)
    {
        if (!IsWav(bytes))
        {
            throw new MediaDecodeException("WAV: missing RIFF WAVE header.");
        }

        var fmt = ReadOnlySpan<byte>.Empty;
        var data = ReadOnlySpan<byte>.Empty;
        var haveFormat = false;
        var haveData = false;
        long offset = 12;
        while (!haveData && bytes.Length - offset >= 8)
        {
            var at = (int)offset;
            var id = bytes.Slice(at, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(at + 4)..]);
            var body = at + 8;
            // A truncated final chunk keeps the bytes that arrived, as browsers do for a cut-off file.
            var available = (int)Math.Min(size, bytes.Length - body);
            if (id.SequenceEqual("fmt "u8))
            {
                fmt = bytes.Slice(body, available);
                haveFormat = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                data = bytes.Slice(body, available);
                haveData = true;
            }

            // Chunks are padded to an even size. In 64 bits neither the padding nor the sum can overflow, and a
            // chunk that runs past the end ends the loop.
            offset = body + size + (size & 1);
        }

        if (!haveFormat || !haveData)
        {
            throw new MediaDecodeException("WAV: missing fmt or data chunk.");
        }

        return DecodePcm(fmt, data, maxSamples);
    }

    /// <summary>Decodes PCM or IEEE float samples that a WAVE <c>fmt</c> chunk, or the <c>WAVEFORMATEX</c> of
    /// another container, describes. Trailing bytes of an incomplete frame are dropped.</summary>
    /// <exception cref="MediaDecodeException">The format is not supported, or the data holds more than
    /// <paramref name="maxSamples"/> samples.</exception>
    internal static DecodedAudio DecodePcm(ReadOnlySpan<byte> fmt, ReadOnlySpan<byte> data, long maxSamples)
    {
        var (format, channels, sampleRate, bits) = ReadFormat(fmt);
        if (channels <= 0 || sampleRate <= 0)
        {
            throw new MediaDecodeException("WAV: invalid channel count or sample rate.");
        }

        var bytesPerSample = BytesPerSample(format, bits);
        var frames = data.Length / ((long)bytesPerSample * channels);
        var sampleCount = frames * channels;
        if (sampleCount > maxSamples || sampleCount > Array.MaxLength)
        {
            throw new MediaDecodeException($"WAV: {sampleCount} samples exceed the limit of {maxSamples}.");
        }

        var samples = new float[sampleCount];
        ReadSamples(data, format, bits, samples);
        return new DecodedAudio(sampleRate, channels, samples);
    }

    // Bytes per sample of a supported encoding.
    internal static int BytesPerSample(ushort format, int bits) => (format, bits) switch
    {
        (FormatPcm, 8) => 1,
        (FormatPcm, 16) => 2,
        (FormatPcm, 24) => 3,
        (FormatPcm, 32) => 4,
        (FormatFloat, 32) => 4,
        (FormatFloat, 64) => 8,
        _ => throw new MediaDecodeException($"WAV: unsupported encoding {format} with {bits} bits."),
    };

    // Converts samples.Length samples from the start of `data` to floats.
    internal static void ReadSamples(ReadOnlySpan<byte> data, ushort format, int bits, Span<float> samples)
    {
        var bytesPerSample = BytesPerSample(format, bits);
        for (var i = 0; i < samples.Length; i++)
        {
            var s = data.Slice(i * bytesPerSample, bytesPerSample);
            samples[i] = (format, bits) switch
            {
                (FormatPcm, 8) => (s[0] - 128) / 128f,
                (FormatPcm, 16) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                (FormatPcm, 24) => ((s[2] << 24 | s[1] << 16 | s[0] << 8) >> 8) / 8388608f,
                (FormatPcm, _) => (float)(BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648.0),
                (_, 32) => BinaryPrimitives.ReadSingleLittleEndian(s),
                _ => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
            };
        }
    }

    // The format tag, channel count, sample rate and container bits of a fmt chunk. WAVE_FORMAT_EXTENSIBLE gives
    // its sub-format's tag, which must be one of the base GUIDs.
    internal static (ushort Format, int Channels, int SampleRate, int Bits) ReadFormat(ReadOnlySpan<byte> fmt)
    {
        if (fmt.Length < 16)
        {
            throw new MediaDecodeException("WAV: short fmt chunk.");
        }

        var format = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
        if (format != FormatExtensible)
        {
            return (format, channels, sampleRate, bits);
        }

        // cbSize, valid bits, channel mask and the 16-byte sub-format GUID.
        if (fmt.Length < 40 || BinaryPrimitives.ReadUInt16LittleEndian(fmt[16..]) < 22)
        {
            throw new MediaDecodeException("WAV: short extensible fmt chunk.");
        }

        var subFormat = fmt.Slice(24, 16);
        if (!subFormat[2..].SequenceEqual(BaseGuidTail))
        {
            throw new MediaDecodeException("WAV: unsupported extensible sub-format.");
        }

        return (BinaryPrimitives.ReadUInt16LittleEndian(subFormat), channels, sampleRate, bits);
    }
}

/// <summary>Thrown when media bytes cannot be decoded.</summary>
public sealed class MediaDecodeException : Exception
{
    public MediaDecodeException()
    {
    }

    public MediaDecodeException(string message)
        : base(message)
    {
    }

    public MediaDecodeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
