// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>
/// Decodes RIFF WAVE audio as its bytes arrive, in the encodings <see cref="WavDecoder"/> reads. The concatenated
/// output equals <see cref="WavDecoder.Decode"/> of the whole file.
/// </summary>
/// <param name="maxSamples">The most samples, counted across all channels, that the whole stream may hold. The
/// decoder checks it before it allocates.</param>
public sealed class WavStreamDecoder(long maxSamples)
{
    // Chunks before the data chunk, such as LIST metadata, that the decoder holds while it looks for the data.
    private const int MaxHeaderBytes = 1 << 20;

    // The header while it arrives, then the bytes of an incomplete frame.
    private byte[] _pending = new byte[64];
    private int _pendingLength;
    private bool _inData;
    private ushort _format;
    private int _bits;
    private int _frameBytes;
    private long _dataRemaining;
    private long _samples;

    /// <summary>Frames per second, or 0 before the data chunk starts.</summary>
    public int SampleRate { get; private set; }

    /// <summary>Samples per frame, or 0 before the data chunk starts.</summary>
    public int Channels { get; private set; }

    /// <summary>The frames the data chunk declares, or null before it starts or when its size is unknown, as for a
    /// live stream that writes 0 or 0xFFFFFFFF.</summary>
    public long? TotalFrames { get; private set; }

    /// <summary>The file offset of the first data byte, or 0 before the data chunk starts. Frame <c>n</c> starts at
    /// <c>DataOffset + n * FrameBytes</c>.</summary>
    public long DataOffset { get; private set; }

    /// <summary>The bytes of one frame, or 0 before the data chunk starts.</summary>
    public int FrameBytes => _frameBytes;

    /// <summary>A decoder for the bytes from frame <paramref name="frame"/> on, as an HTTP range response delivers
    /// them. It decodes to at most <paramref name="maxSamples"/> samples.</summary>
    /// <exception cref="InvalidOperationException">The data chunk has not started.</exception>
    public WavStreamDecoder Resume(long frame, long maxSamples)
    {
        if (!_inData)
        {
            throw new InvalidOperationException("The data chunk has not started.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        return new WavStreamDecoder(maxSamples)
        {
            _pending = new byte[_frameBytes],
            _inData = true,
            _format = _format,
            _bits = _bits,
            _frameBytes = _frameBytes,
            _dataRemaining = TotalFrames is { } total ? Math.Max(0, (total - frame) * _frameBytes) : long.MaxValue,
            SampleRate = SampleRate,
            Channels = Channels,
            TotalFrames = TotalFrames,
            DataOffset = DataOffset,
        };
    }

    /// <summary>Decodes the complete frames that <paramref name="bytes"/> finish.</summary>
    /// <returns>The new frames, or null when none are complete.</returns>
    /// <exception cref="MediaDecodeException">The bytes are not WAVE audio in a supported encoding, or the stream
    /// exceeds the sample limit.</exception>
    public DecodedAudio? Append(ReadOnlySpan<byte> bytes)
    {
        if (_inData)
        {
            return Decode(bytes);
        }

        Hold(bytes);
        if (!TryReadHeader(out var dataStart))
        {
            if (_pendingLength > MaxHeaderBytes)
            {
                throw new MediaDecodeException("WAV: no data chunk in the first MiB.");
            }

            return null;
        }

        var data = _pending.AsSpan(dataStart, _pendingLength - dataStart).ToArray();
        _pendingLength = 0;
        _inData = true;
        return Decode(data);
    }

    /// <summary>Ends the stream. An incomplete last frame is dropped, as <see cref="WavDecoder"/> drops it.</summary>
    /// <returns>Always null: the decoder holds no complete frames back.</returns>
    /// <exception cref="MediaDecodeException">The stream ended before its data chunk.</exception>
    public DecodedAudio? Complete()
    {
        if (!_inData)
        {
            throw new MediaDecodeException("WAV: missing fmt or data chunk.");
        }

        _pendingLength = 0;
        return null;
    }

    private void Hold(ReadOnlySpan<byte> bytes)
    {
        if (_pendingLength + bytes.Length > _pending.Length)
        {
            Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _pendingLength + bytes.Length));
        }

        bytes.CopyTo(_pending.AsSpan(_pendingLength));
        _pendingLength += bytes.Length;
    }

    // Walks the chunks that have arrived. True once the data chunk's header is in, with the offset of its body.
    private bool TryReadHeader(out int dataStart)
    {
        dataStart = 0;
        var bytes = _pending.AsSpan(0, _pendingLength);
        if (bytes.Length < 12)
        {
            return false;
        }

        if (!WavDecoder.IsWav(bytes))
        {
            throw new MediaDecodeException("WAV: missing RIFF WAVE header.");
        }

        var haveFormat = false;
        long offset = 12;
        while (bytes.Length - offset >= 8)
        {
            var at = (int)offset;
            var id = bytes.Slice(at, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(at + 4)..]);
            var body = at + 8;
            if (id.SequenceEqual("data"u8))
            {
                if (!haveFormat)
                {
                    throw new MediaDecodeException("WAV: missing fmt or data chunk.");
                }

                dataStart = body;
                DataOffset = body;
                var known = size is not (0 or uint.MaxValue);
                _dataRemaining = known ? size : long.MaxValue;
                TotalFrames = known ? size / _frameBytes : null;
                return true;
            }

            if (bytes.Length - body < size)
            {
                return false;
            }

            if (id.SequenceEqual("fmt "u8))
            {
                var (format, channels, sampleRate, bits) = WavDecoder.ReadFormat(bytes.Slice(body, (int)size));
                if (channels <= 0 || sampleRate <= 0)
                {
                    throw new MediaDecodeException("WAV: invalid channel count or sample rate.");
                }

                (_format, _bits, Channels, SampleRate) = (format, bits, channels, sampleRate);
                _frameBytes = WavDecoder.BytesPerSample(format, bits) * channels;
                haveFormat = true;
            }

            offset = body + size + (size & 1);
        }

        return false;
    }

    private DecodedAudio? Decode(ReadOnlySpan<byte> bytes)
    {
        // Bytes after the data chunk belong to trailing chunks.
        if (bytes.Length > _dataRemaining)
        {
            bytes = bytes[..(int)_dataRemaining];
        }

        _dataRemaining -= bytes.Length;
        if (_pending.Length < _frameBytes)
        {
            Array.Resize(ref _pending, _frameBytes);
        }

        var frames = (_pendingLength + bytes.Length) / _frameBytes;
        if (frames == 0)
        {
            bytes.CopyTo(_pending.AsSpan(_pendingLength));
            _pendingLength += bytes.Length;
            return null;
        }

        var sampleCount = (long)frames * Channels;
        if (sampleCount > maxSamples - _samples)
        {
            throw new MediaDecodeException($"WAV: more than {maxSamples} samples.");
        }

        _samples += sampleCount;
        var samples = new float[sampleCount];
        var output = samples.AsSpan();
        if (_pendingLength > 0)
        {
            var rest = _frameBytes - _pendingLength;
            bytes[..rest].CopyTo(_pending.AsSpan(_pendingLength));
            WavDecoder.ReadSamples(_pending.AsSpan(0, _frameBytes), _format, _bits, output[..Channels]);
            output = output[Channels..];
            bytes = bytes[rest..];
        }

        var whole = output.Length / Channels * _frameBytes;
        WavDecoder.ReadSamples(bytes[..whole], _format, _bits, output);
        var tail = bytes[whole..];
        tail.CopyTo(_pending);
        _pendingLength = tail.Length;
        return new DecodedAudio(SampleRate, Channels, samples);
    }
}
