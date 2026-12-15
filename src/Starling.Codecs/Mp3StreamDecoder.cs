// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using NLayer;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>
/// Decodes an MPEG audio stream that arrives in chunks of any size, such as a progressive network load. It skips
/// ID3v2 tags and bytes between frames, drops the Xing, Info or VBRI frame, and removes the encoder delay and padding
/// that a LAME tag states. The output of all calls, in order, matches <see cref="Mp3Decoder.Decode"/> for a stream
/// that decodes cleanly. After an exception the decoder is unusable.
/// </summary>
/// <param name="maxSamples">The most samples, counted across all channels, that the stream may decode to.</param>
public sealed class Mp3StreamDecoder(long maxSamples)
{
    private readonly Mp3FrameDecoder _decoder = new();
    private byte[] _pending = new byte[4096];
    private int _start;
    private int _end;

    // Bytes of an ID3v2 tag still to skip, which may run past the bytes received so far.
    private long _skip;

    // The header of the first frame. Later frames must match its version, layer, sample rate and channel count.
    private MpegAudioHeader? _format;
    private bool _synced;
    private int _delayFrames;
    private int _paddingFrames;

    // The last samples decoded, held back until more arrive because they may be encoder padding.
    private float[] _held = [];
    private long _decodedSamples;

    /// <summary>The sample rate in hertz, or 0 before the first frame.</summary>
    public int SampleRate { get; private set; }

    /// <summary>The channel count, or 0 before the first frame.</summary>
    public int Channels { get; private set; }

    /// <summary>The frames per channel that the whole stream decodes to, from a Xing, Info or VBRI header, or null
    /// when the stream has no such header.</summary>
    public long? TotalFrames { get; private set; }

    /// <summary>Adds the next bytes of the stream and decodes each frame that is now complete.</summary>
    /// <returns>The samples now ready, or null when none are.</returns>
    /// <exception cref="MediaDecodeException">The stream exceeds the sample budget, or its sample rate or channel
    /// count changes.</exception>
    public DecodedAudio? Append(ReadOnlySpan<byte> bytes)
    {
        var skipped = (int)Math.Min(_skip, bytes.Length);
        _skip -= skipped;
        Buffer(bytes[skipped..]);
        return Emit(DecodeFrames(final: false), final: false);
    }

    /// <summary>Ends the stream: decodes the frames that remain and drops the encoder padding.</summary>
    /// <returns>The last samples, or null when none remain.</returns>
    /// <exception cref="MediaDecodeException">The stream exceeds the sample budget, or its sample rate or channel
    /// count changes.</exception>
    public DecodedAudio? Complete() => Emit(DecodeFrames(final: true), final: true);

    private void Buffer(ReadOnlySpan<byte> bytes)
    {
        var length = _end - _start;
        if (length + bytes.Length > _pending.Length)
        {
            var grown = new byte[Math.Max(_pending.Length * 2, length + bytes.Length)];
            _pending.AsSpan(_start, length).CopyTo(grown);
            _pending = grown;
        }
        else if (_end + bytes.Length > _pending.Length)
        {
            _pending.AsSpan(_start, length).CopyTo(_pending);
        }
        else
        {
            bytes.CopyTo(_pending.AsSpan(_end));
            _end += bytes.Length;
            return;
        }

        _start = 0;
        _end = length;
        bytes.CopyTo(_pending.AsSpan(_end));
        _end += bytes.Length;
    }

    private List<float> DecodeFrames(bool final)
    {
        var decoded = new List<float>();
        while (_end - _start >= 4 && _skip == 0)
        {
            var bytes = _pending.AsSpan(_start, _end - _start);
            if (bytes.StartsWith("ID3"u8))
            {
                if (bytes.Length < 10)
                {
                    break;
                }

                if (TagSize(bytes) is { } size)
                {
                    var skipped = (int)Math.Min(size, bytes.Length);
                    _start += skipped;
                    _skip = size - skipped;
                    _synced = false;
                    continue;
                }
            }

            if (!MpegAudioHeader.TryParse(bytes, out var header) || header.BitRate == 0
                || (_synced && !SameStream(_format!.Value, header)))
            {
                _synced = false;
                _start++;
                continue;
            }

            var length = header.FrameLength;
            if (!_synced && !final)
            {
                // Out of sync, a frame counts only when another frame of the same stream follows it.
                if (bytes.Length < length + 4)
                {
                    break;
                }

                if (!MpegAudioHeader.TryParse(bytes[length..], out var next) || !SameStream(header, next))
                {
                    _start++;
                    continue;
                }

                if (_format is { } format && !SameStream(format, header))
                {
                    throw new MediaDecodeException("MP3: the sample rate or channel count changes within the stream.");
                }
            }
            else if (bytes.Length < length)
            {
                break;
            }
            else if (!_synced && (_format is not { } format || !SameStream(format, header)))
            {
                // The final bytes of a stream that lost sync: a lone header is not enough.
                _start++;
                continue;
            }

            Decode(bytes[..length], header, decoded);
            _start += length;
            _synced = true;
        }

        return decoded;
    }

    private void Decode(ReadOnlySpan<byte> frame, MpegAudioHeader header, List<float> decoded)
    {
        if (_format is null)
        {
            _format = header;
            SampleRate = header.SampleRate;
            Channels = header.ChannelMode == MpegChannelMode.Mono ? 1 : 2;
            if (ReadInfoFrame(frame, header))
            {
                return;
            }
        }

        float[] samples;
        try
        {
            samples = _decoder.DecodeFrame(frame);
        }
        catch (MediaDecodeException)
        {
            _decoder.Reset();
            samples = [];
        }

        // Silence keeps later frames at their times when a frame does not decode.
        var span = samples.Length == 0 ? new float[header.SampleCount * Channels] : samples.AsSpan();
        var drop = (int)Math.Min(span.Length, (long)_delayFrames * Channels);
        _delayFrames -= drop / Channels;
        span = span[drop..];
        _decodedSamples += span.Length;
        if (_decodedSamples - ((long)_paddingFrames * Channels) > maxSamples)
        {
            throw new MediaDecodeException("MP3: the decoded audio exceeds the sample budget.");
        }

        decoded.AddRange(span);
    }

    // Reads a Xing, Info or VBRI header in the first frame. Returns false when the frame holds audio.
    private bool ReadInfoFrame(ReadOnlySpan<byte> frame, MpegAudioHeader header)
    {
        var mono = header.ChannelMode == MpegChannelMode.Mono;
        var xing = 4 + (header.Version == MpegVersion.Version1 ? (mono ? 17 : 32) : (mono ? 9 : 17));
        long? frames = null;
        if (frame.Length >= xing + 8 && (frame[xing..].StartsWith("Xing"u8) || frame[xing..].StartsWith("Info"u8)))
        {
            var flags = BinaryPrimitives.ReadUInt32BigEndian(frame[(xing + 4)..]);
            var at = xing + 8;
            if ((flags & 1) != 0 && frame.Length >= at + 4)
            {
                frames = BinaryPrimitives.ReadUInt32BigEndian(frame[at..]);
            }

            at += ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
            // The LAME tag follows. ffmpeg writes its own encoder name in the same layout.
            if (frame.Length >= at + 24
                && (frame[at..].StartsWith("LAME"u8) || frame[at..].StartsWith("Lavc"u8) || frame[at..].StartsWith("Lavf"u8))
                && (frame[at + 9] & 0xF0) <= 0x10)
            {
                _delayFrames = (frame[at + 21] << 4) | (frame[at + 22] >> 4);
                _paddingFrames = ((frame[at + 22] & 0x0F) << 8) | frame[at + 23];
            }
        }
        else if (frame.Length >= 54 && frame[36..].StartsWith("VBRI"u8))
        {
            frames = BinaryPrimitives.ReadUInt32BigEndian(frame[50..]);
        }
        else
        {
            return false;
        }

        if (frames is { } count)
        {
            TotalFrames = Math.Max(0, (count * header.SampleCount) - _delayFrames - _paddingFrames);
            if (TotalFrames * Channels > maxSamples)
            {
                throw new MediaDecodeException("MP3: the decoded audio exceeds the sample budget.");
            }
        }

        return true;
    }

    // Returns the decoded samples except the last padding frames, which stay held until the next call.
    private DecodedAudio? Emit(List<float> decoded, bool final)
    {
        if (Channels == 0)
        {
            return null;
        }

        var all = new float[_held.Length + decoded.Count];
        _held.CopyTo(all, 0);
        decoded.CopyTo(all, _held.Length);
        var padding = (int)Math.Min(all.Length, (long)_paddingFrames * Channels);
        var ready = all.Length - padding;
        _held = final ? [] : all[ready..];
        return ready == 0 ? null : new DecodedAudio(SampleRate, Channels, all[..ready]);
    }

    private static bool SameStream(MpegAudioHeader a, MpegAudioHeader b)
        => a.Version == b.Version && a.Layer == b.Layer && a.SampleRateIndex == b.SampleRateIndex
            && (a.ChannelMode == MpegChannelMode.Mono) == (b.ChannelMode == MpegChannelMode.Mono);

    // The length of an ID3v2 tag with its header and footer, or null when the bytes are not a valid tag header.
    private static long? TagSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes[3] == 0xFF || bytes[4] == 0xFF || (bytes[6] | bytes[7] | bytes[8] | bytes[9]) >= 0x80)
        {
            return null;
        }

        var size = (bytes[6] << 21) | (bytes[7] << 14) | (bytes[8] << 7) | bytes[9];
        return 10L + size + ((bytes[5] & 0x10) != 0 ? 10 : 0);
    }
}
